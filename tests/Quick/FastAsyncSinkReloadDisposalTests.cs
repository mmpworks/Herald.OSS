#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Events;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Quick;
using Xunit;
using static MMP.Herald.OSS.Tests.Quick.FastAsyncSinkTestRig;

namespace MMP.Herald.OSS.Tests.Quick;

/// <summary>
/// Pins what dispose does with the async queues a hot reload leaves behind.
/// A reload replaces or removes the queue and drains the old one in the
/// background; the sinks behind the old queue stay open until dispose.
///
/// <para>
/// A hot-reload pipeline is not kernel-eligible, so <c>StructuredLogger</c>
/// goes around the queue there. <c>HotPathLogger</c> is the caller that fills it.
/// </para>
/// </summary>
public sealed class FastAsyncSinkReloadDisposalTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisposeAsync_drains_a_queue_that_a_reload_retired(bool newConfigHasAsyncSink)
    {
        var sink = new GatedSink();
        var result = NewBuilder(sink).WithHotReload().WithFastAsyncSink().BuildAndCommit();
        var hotPath = result.CreateHotPathLogger();
        FillBehindClosedGate(sink, EventCount, i => hotPath.Information(LogCategory.App, $"line {i}"));

        result.HotReloadBootstrap!.Reload(ReloadConfig(newConfigHasAsyncSink));

        await AssertDisposeWaitsForTheSink(result, sink);
    }

    // Two reloads leave two retired queues. Releasing one must leave dispose
    // waiting for the other, whichever it is.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisposeAsync_waits_for_each_of_two_retired_queues(bool releaseFirstRetiredFirst)
    {
        var first = new GatedSink();
        var second = new GatedSink();
        var third = new GatedSink();
        third.OpenGate();
        var sinks = new Queue<GatedSink>([first, second, third]);
        var result = NewBuilder(sinks.Dequeue).WithHotReload().WithFastAsyncSink().BuildAndCommit();
        LogThroughNewHotPath(result, first);
        result.HotReloadBootstrap!.Reload(ReloadConfig(asyncSink: true, capacity: 128));
        LogThroughNewHotPath(result, second);
        result.HotReloadBootstrap!.Reload(ReloadConfig(asyncSink: true, capacity: 256));
        var (released, held) = releaseFirstRetiredFirst ? (first, second) : (second, first);

        var dispose = result.DisposeAsync().AsTask();
        released.OpenGate();
        var returnedEarly = await Task.WhenAny(dispose, Task.Delay(PendingWindow)) == dispose;
        held.OpenGate();
        await dispose.CompletesWithin(SchedulingBudget, "both gates are open");

        returnedEarly.Should().BeFalse("the other retired queue was still held");
        first.Delivered.Should().Equal(Lines(EventCount));
        second.Delivered.Should().Equal(Lines(EventCount));
    }

    // The slot forgets a retired queue once it is empty, and keeps its losses.
    [Fact]
    public async Task An_event_dropped_before_two_reloads_is_still_reported()
    {
        var sink = new GatedSink();
        var result = NewBuilder(sink).WithHotReload().WithFastAsyncSink(1).BuildAndCommit();
        var hotPath = result.CreateHotPathLogger();
        FillBehindClosedGate(sink, 3, i => hotPath.Information(LogCategory.App, $"line {i}"));
        sink.OpenGate();
        var original = result.Logger.FastPathAsyncSinkOrNull!;

        result.HotReloadBootstrap!.Reload(ReloadConfig(asyncSink: true, capacity: 128));
        SpinWait.SpinUntil(() => original.IsDrained, SchedulingBudget).Should().BeTrue();
        result.HotReloadBootstrap!.Reload(ReloadConfig(asyncSink: true, capacity: 256));
        await result.DisposeAsync();

        ShutdownFailures(result).Should().Equal(
            "Async sink shutdown: 2 queued, 2 delivered, 0 failed, 1 dropped by a full queue, 0 dropped during the drain, 0 abandoned at the time-out");
    }

    // One stuck queue closes the direct route, also when the installed queue
    // drained. The two can share a sink, and a caller must not block on it.
    [Fact]
    public async Task A_stuck_retired_queue_also_drops_events_for_a_healthy_sink()
    {
        var retired = new GatedSink();
        var current = new GatedSink();
        current.OpenGate();
        var sinks = new Queue<GatedSink>([retired, current]);
        var result = NewBuilder(sinks.Dequeue).WithHotReload().WithFastAsyncSink().BuildAndCommit();
        LogThroughNewHotPath(result, retired);
        result.HotReloadBootstrap!.Reload(ReloadConfig(asyncSink: true));

        try
        {
            await result.DisposeAsync().AsTask().CompletesWithin(SchedulingBudget, "a stuck sink must not hang shutdown");
            result.CreateHotPathLogger().Information(LogCategory.App, "late");

            current.Delivered.Should().BeEmpty();
            ShutdownFailures(result).Skip(1).Should().Equal(LateDropLine);
        }
        finally { retired.OpenGate(); }
    }

    [Fact]
    public async Task Several_stuck_queues_share_one_time_out()
    {
        var retired = new GatedSink();
        var current = new GatedSink();
        var sinks = new Queue<GatedSink>([retired, current]);
        var result = NewBuilder(sinks.Dequeue).WithHotReload().WithFastAsyncSink().BuildAndCommit();
        LogThroughNewHotPath(result, retired);
        result.HotReloadBootstrap!.Reload(ReloadConfig(asyncSink: true, capacity: 128));
        LogThroughNewHotPath(result, current);

        try
        {
            var clock = Stopwatch.StartNew();
            await result.DisposeAsync().AsTask().CompletesWithin(SchedulingBudget, "stuck sinks must not hang shutdown");
            clock.Elapsed.Should().BeLessThan(
                2 * FastPathAsyncSink.DefaultDrainTimeout - TimeSpan.FromSeconds(1), "one after another takes two limits");
        }
        finally
        {
            retired.OpenGate();
            current.OpenGate();
        }
    }

    // Dispose has already collected the queues it drains. A queue installed
    // now would have no one to drain it, so the reload applies without one and
    // the caller's thread writes to the new sink.
    [Fact]
    public async Task A_reload_during_dispose_applies_without_an_async_queue()
    {
        var oldSink = new GatedSink();
        var newSink = new GatedSink();
        newSink.OpenGate();
        var sinks = new Queue<GatedSink>([oldSink, newSink]);
        var result = NewBuilder(sinks.Dequeue).WithHotReload().WithFastAsyncSink().BuildAndCommit();
        LogThroughNewHotPath(result, oldSink);

        var dispose = result.DisposeAsync().AsTask();
        result.HotReloadBootstrap!.Reload(ReloadConfig(asyncSink: true, capacity: 128));
        var callerThread = Environment.CurrentManagedThreadId;
        var hotPath = result.CreateHotPathLogger();
        foreach (var line in Lines(EventCount)) hotPath.Information(LogCategory.App, line);
        var deliveredToNewSink = newSink.Delivered;
        oldSink.OpenGate();
        await dispose.CompletesWithin(SchedulingBudget, "both sinks accept events");

        deliveredToNewSink.Should().Equal(Lines(EventCount), "the call returned after the sink had the event");
        newSink.ThreadThatDelivered("line 1").Should().Be(callerThread);
        oldSink.Delivered.Should().Equal(Lines(EventCount));
        hotPath.Information(LogCategory.App, "after dispose");
        newSink.ThreadThatDelivered("after dispose").Should().Be(Environment.CurrentManagedThreadId);
    }

    private static string ReloadConfig(bool asyncSink, int capacity = 128)
    {
        var builder = NewBuilder(new GatedSink()).WithHotReload();
        if (asyncSink) builder.WithFastAsyncSink(capacity);
        return builder.ExportConfig();
    }

    private static void LogThroughNewHotPath(QuickLogResult result, GatedSink sink)
    {
        var hotPath = result.CreateHotPathLogger();
        FillBehindClosedGate(sink, EventCount, i => hotPath.Information(LogCategory.App, $"line {i}"));
    }

    private static async Task AssertDisposeWaitsForTheSink(QuickLogResult result, GatedSink sink)
    {
        var dispose = result.DisposeAsync().AsTask();
        var returnedEarly = await Task.WhenAny(dispose, Task.Delay(PendingWindow)) == dispose;
        sink.OpenGate();
        await dispose.CompletesWithin(SchedulingBudget, "the gate is open");

        returnedEarly.Should().BeFalse("events were still queued behind the closed gate");
        sink.Delivered.Should().Equal(Lines(EventCount));
        sink.DeliveredWhenDisposed.Should().Be(EventCount, "the sink closes after the drain");
    }
}
