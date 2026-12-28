#nullable enable

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Diagnostics;
using MMP.Herald.Events;
using MMP.Herald.Serilog;
using Xunit;
using static MMP.Herald.OSS.Tests.Quick.FastAsyncSinkTestRig;

namespace MMP.Herald.OSS.Tests.Quick;

/// <summary>
/// Pins dispose of a <c>WithFastAsyncSink</c> pipeline under conditions a host
/// meets at shutdown: busy producers, two callers, a throwing sink, a full or
/// an empty queue, and a thread whose context never runs continuations.
/// </summary>
public sealed class FastAsyncSinkDisposalEdgeTests
{
    [Fact]
    public async Task Dispose_ends_and_loses_no_earlier_event_while_another_thread_logs()
    {
        const int earlier = 100;
        var sink = new GatedSink();
        sink.OpenGate();
        var result = NewBuilder(sink).WithFastAsyncSink(100_000).BuildAndCommit();
        foreach (var line in Lines(earlier)) result.Logger.Information(LogCategory.App, line);

        using var stop = new CancellationTokenSource(SchedulingBudget);
        var busy = new ManualResetEventSlim(false);
        var producer = RunOnOwnThread(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                result.Logger.Information(LogCategory.App, "busy");
                busy.Set();
                Thread.SpinWait(200);
            }
        });
        busy.Wait(SchedulingBudget).Should().BeTrue();

        var dispose = result.DisposeAsync().AsTask();
        await dispose.CompletesWithin(SchedulingBudget, "a busy producer must not keep the drain alive");
        stop.Cancel();
        await producer;

        sink.Delivered.Where(line => line != "busy").Should().Equal(Lines(earlier));
    }

    [Fact]
    public async Task Two_threads_that_dispose_at_once_both_see_every_event_delivered()
    {
        var sink = new GatedSink();
        var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
        LogBehindClosedGate(result, sink);
        using var barrier = new Barrier(2);
        var seen = new int[2];
        Task DisposeFrom(int caller) => RunOnOwnThread(() =>
        {
            barrier.SignalAndWait(SchedulingBudget);
            result.DisposeAsync().AsTask().GetAwaiter().GetResult();
            seen[caller] = sink.Delivered.Count;
        });

        Task[] callers = [DisposeFrom(0), DisposeFrom(1)];
        await Task.Delay(PendingWindow);
        var returnedEarly = callers.Any(c => c.IsCompleted);
        sink.OpenGate();
        await Task.WhenAll(callers).CompletesWithin(SchedulingBudget, "the gate is open");

        returnedEarly.Should().BeFalse();
        seen.Should().Equal(EventCount, EventCount);
        sink.DeliveredWhenDisposed.Should().Be(EventCount);
    }

    [Fact]
    public async Task A_sink_that_throws_during_the_drain_loses_only_that_event()
    {
        var sink = new GatedSink { ThrowOn = "line 3" };
        var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
        LogBehindClosedGate(result, sink);

        var dispose = result.DisposeAsync().AsTask();
        sink.OpenGate();
        await dispose.CompletesWithin(SchedulingBudget, "the gate is open");

        sink.Delivered.Should().Equal(Lines(EventCount).Where(line => line != "line 3"));
        sink.DeliveredWhenDisposed.Should().Be(EventCount - 1);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(1)]
    public async Task A_full_queue_is_delivered_and_the_events_it_refused_are_reported(int capacity)
    {
        var sink = new GatedSink();
        var result = NewBuilder(sink).WithFastAsyncSink(capacity).BuildAndCommit();
        // One event is in the sink, `capacity` are queued, and the last finds no room.
        LogBehindClosedGate(result, sink, count: capacity + 2);

        var dispose = result.DisposeAsync().AsTask();
        sink.OpenGate();
        await dispose.CompletesWithin(SchedulingBudget, "the gate is open");

        sink.Delivered.Should().Equal(Lines(capacity + 1));
        result.Logger.FastPathAsyncSinkOrNull!.DroppedCount.Should().Be(1);
        ShutdownFailures(result).Should().Equal(
            $"Async sink shutdown: {capacity + 1} queued, {capacity + 1} delivered, 0 failed, 1 dropped by a full queue, 0 dropped during the drain, 0 abandoned at the time-out");
    }

    [Fact]
    public async Task An_unused_queue_reports_neither_a_notice_nor_a_failure()
    {
        var notices = new ConcurrentQueue<RuntimeNotice>();
        HeraldRuntimeMessages.OnNotice += notices.Enqueue;
        try
        {
            var sink = new GatedSink();
            var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();

            await result.DisposeAsync().AsTask().CompletesWithin(
                SchedulingBudget, "there is nothing to drain");

            sink.DeliveredWhenDisposed.Should().Be(0);
            ShutdownFailures(result).Should().BeEmpty();
            // Parallel tests publish here too, and none of them drains an unused queue.
            notices.Should().NotContain(n => n.Message.StartsWith("Async sink shutdown: 0 queued", StringComparison.Ordinal));
        }
        finally { HeraldRuntimeMessages.OnNotice -= notices.Enqueue; }
    }

    [Fact]
    public async Task Await_using_drains_before_the_block_ends()
    {
        var sink = new GatedSink();
        Task opener;
        await using (var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit())
        {
            LogBehindClosedGate(result, sink);
            opener = RunOnOwnThread(() => { Thread.Sleep(PendingWindow); sink.OpenGate(); });
        }

        sink.Delivered.Should().Equal(Lines(EventCount));
        sink.DeliveredWhenDisposed.Should().Be(EventCount);
        await opener;
    }

    // A UI thread or a classic request thread blocks in Dispose. A continuation
    // posted back to it would never run.
    [Fact]
    public async Task Synchronous_dispose_ends_under_a_context_that_never_runs_continuations()
    {
        var sink = new GatedSink();
        var adapter = SerilogLoggerAdapter.FromBuild(NewBuilder(sink).WithFastAsyncSink().Build());
        FillBehindClosedGate(sink, EventCount, i => adapter.Information("line {N}", i));

        var dispose = RunOnOwnThread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new ContextThatNeverRuns());
            adapter.Dispose();
        });
        await Task.Delay(PendingWindow);
        sink.OpenGate();
        await dispose.CompletesWithin(SchedulingBudget, "no continuation may wait for the blocked thread");

        sink.DeliveredWhenDisposed.Should().Be(EventCount);
    }

    private sealed class ContextThatNeverRuns : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) { }
    }
}
