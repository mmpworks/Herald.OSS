#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Events;
using MMP.Herald.Failures;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Quick;
using MMP.Herald.Serilog;
using Xunit;
using static MMP.Herald.OSS.Tests.Quick.FastAsyncSinkTestRig;

namespace MMP.Herald.OSS.Tests.Quick;

/// <summary>
/// Pins the shutdown contract of <c>WithFastAsyncSink</c>: disposing the
/// pipeline drains the async queue into the sinks, and only then disposes
/// the sinks.
///
/// <para>
/// The sink holds the consumer on a gate the test owns, so the queue is
/// known to be full when dispose starts. A dispose that does not wait
/// returns while the gate is closed, and the test fails on that. It cannot
/// pass because the consumer happened to be fast.
/// </para>
/// </summary>
public sealed class FastAsyncSinkDisposalTests
{
    [Fact]
    public async Task DisposeAsync_delivers_every_event_logged_before_it()
    {
        var sink = new GatedSink();
        var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
        LogBehindClosedGate(result, sink);

        await AssertDrainsBeforeCompleting(sink, () => result.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task DisposeAsync_does_not_dispose_a_sink_that_still_has_queued_events()
    {
        var sink = new GatedSink();
        var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
        LogBehindClosedGate(result, sink);

        var dispose = result.DisposeAsync().AsTask();
        await Task.Delay(PendingWindow);
        var disposedWhileQueued = sink.IsDisposed;
        sink.OpenGate();
        await dispose;

        disposedWhileQueued.Should().BeFalse("the queue was still full");
        sink.IsDisposed.Should().BeTrue("the dispose walk still releases the sink");
        sink.DeliveredWhenDisposed.Should().Be(EventCount);
    }

    // The route the operations and quick-start guides document.
    [Fact]
    public async Task Disposing_AsyncResource_drains_the_queue()
    {
        var sink = new GatedSink();
        var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
        LogBehindClosedGate(result, sink);

        result.AsyncResource.Should().NotBeNull("the pipeline owns a queue that needs a flush");
        await AssertDrainsBeforeCompleting(sink, () => result.AsyncResource!.DisposeAsync().AsTask());
    }

    // The adapters own the pipeline through the build result, not through
    // QuickLogResult, and they also have a synchronous Dispose.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disposing_an_adapter_drains_the_queue(bool synchronous)
    {
        var sink = new GatedSink();
        var adapter = SerilogLoggerAdapter.FromBuild(NewBuilder(sink).WithFastAsyncSink().Build());
        FillBehindClosedGate(sink, EventCount, i => adapter.Information("line {N}", i));

        await AssertDrainsBeforeCompleting(sink, () => synchronous
            ? RunOnOwnThread(adapter.Dispose)
            : adapter.DisposeAsync().AsTask());
        sink.DeliveredWhenDisposed.Should().Be(EventCount, "the adapter closes the sink after the drain");
    }

    // A reload installs a new wrapper on the same logger. Dispose must drain
    // the live one, also when the first build had none. A hot-reload pipeline
    // is not kernel-eligible, so StructuredLogger bypasses the wrapper there;
    // HotPathLogger is the caller that fills the queue.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisposeAsync_drains_the_wrapper_a_hot_reload_installed(bool asyncAtBuild)
    {
        var sink = new GatedSink();
        var builder = NewBuilder(sink).WithHotReload();
        if (asyncAtBuild) builder.WithFastAsyncSink();
        var result = builder.BuildAndCommit();
        var original = result.Logger.FastPathAsyncSinkOrNull;

        result.HotReloadBootstrap!.Reload(
            NewBuilder(sink).WithHotReload().WithFastAsyncSink(128).ExportConfig());
        result.Logger.FastPathAsyncSinkOrNull.Should().NotBeNull().And.NotBeSameAs(original);
        var hotPath = result.CreateHotPathLogger();
        FillBehindClosedGate(sink, EventCount, i => hotPath.Information(LogCategory.App, $"line {i}"));

        await AssertDrainsBeforeCompleting(sink, () => result.DisposeAsync().AsTask());
    }

    // A host flush and an application's own shutdown handler can both dispose
    // the result. The second caller must not dispose the sinks under the
    // first caller's drain.
    [Fact]
    public async Task Overlapping_DisposeAsync_calls_both_wait_for_the_drain()
    {
        var sink = new GatedSink();
        var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
        LogBehindClosedGate(result, sink);

        var first = result.DisposeAsync().AsTask();
        var second = result.DisposeAsync().AsTask();

        await AssertDrainsBeforeCompleting(sink, () => Task.WhenAny(first, second).Unwrap());
        await Task.WhenAll(first, second);
        sink.DeliveredWhenDisposed.Should().Be(EventCount);
    }

    [Fact]
    public async Task DisposeAsync_ends_through_the_drain_timeout_when_the_sink_is_stuck()
    {
        var sink = new GatedSink();
        var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
        LogBehindClosedGate(result, sink);

        try
        {
            var clock = Stopwatch.StartNew();
            var dispose = result.DisposeAsync().AsTask();
            (await Task.WhenAny(dispose, Task.Delay(SchedulingBudget))).Should().BeSameAs(
                dispose, "a stuck sink must not hang shutdown");
            await dispose;
            clock.Elapsed.Should().BeGreaterThan(
                FastPathAsyncSink.DefaultDrainTimeout - TimeSpan.FromSeconds(1),
                "a faster return means dispose never waited for the queue");

            var second = Stopwatch.StartNew();
            await result.DisposeAsync();
            second.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1), "the drain runs once");

            // The sink is still stuck. A late event must not wait on it.
            await RunOnOwnThread(() => result.Logger.Information(LogCategory.App, "late"))
                .CompletesWithin(TimeSpan.FromSeconds(5), "a producer never blocks on a stuck sink");
        }
        finally
        {
            sink.OpenGate();
        }
    }

    // Operators plan container stop limits around this number.
    [Fact]
    public void The_drain_timeout_is_five_seconds() =>
        FastPathAsyncSink.DefaultDrainTimeout.Should().Be(TimeSpan.FromSeconds(5));

    // The factory's resources can stand between the queue and the sinks.
    [Fact]
    public async Task The_pipeline_resource_is_disposed_once_and_after_the_drain()
    {
        var sink = new GatedSink();
        var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
        var resource = new RecordingResource(() => sink.Delivered.Count);
        var owner = new FastPathAsyncSinkOwner(result.Logger, resource);
        LogBehindClosedGate(result, sink);

        await AssertDrainsBeforeCompleting(sink, () => owner.DisposeAsync().AsTask());
        await owner.DisposeAsync();

        resource.DeliveredAtEachDispose.Should().Equal(EventCount);
    }

    [Fact]
    public async Task A_second_dispose_completes_and_reports_no_failure()
    {
        var sink = new GatedSink();
        sink.OpenGate();
        var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
        result.Logger.Information(LogCategory.App, "line 1");
        await result.DisposeAsync();

        await result.AsyncResource!.Invoking(r => r.DisposeAsync().AsTask()).Should().NotThrowAsync();
        await result.DisposeAsync();

        ((DiagnosticLogFailureSink)result.FailureSink).GetEntries().Should().BeEmpty();
    }

    // A reload can swap the kernel while dispose waits. Its choice stands.
    [Fact]
    public async Task A_kernel_installed_during_the_drain_is_left_alone()
    {
        var sink = new GatedSink();
        var other = new GatedSink();
        other.OpenGate();
        var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
        LogBehindClosedGate(result, sink);

        var dispose = result.DisposeAsync().AsTask();
        result.Logger.SwapKernel(KernelCompiler.CompileFanOut(new MMP.Herald.ILogger[] { other }));
        sink.OpenGate();
        await dispose.CompletesWithin(SchedulingBudget, "the gate is open");
        result.Logger.Information(LogCategory.App, "late");

        other.Delivered.Should().Equal("late");
        sink.Delivered.Should().Equal(Lines(EventCount));
    }

    // After dispose the logger is synchronous: the event is in the sink when
    // the call returns, the same as on a pipeline with no async sink.
    [Fact]
    public async Task An_event_logged_after_dispose_reaches_the_sink_on_the_callers_thread()
    {
        var sink = new GatedSink();
        sink.OpenGate();
        var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
        result.Logger.Information(LogCategory.App, "before");
        await result.DisposeAsync();

        result.Logger.Information(LogCategory.App, "after");

        sink.ThreadThatDelivered("after").Should().Be(Environment.CurrentManagedThreadId);
    }

    [Fact]
    public async Task An_audit_failure_after_dispose_throws_to_the_caller()
    {
        var sink = new GatedSink { ThrowOn = "rejected", IsAudit = true };
        sink.OpenGate();
        var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
        await result.DisposeAsync();

        result.Logger.Invoking(l => l.Information(LogCategory.App, "rejected"))
            .Should().Throw<AuditLogFailureException>();
    }

    // ---------- helpers ----------

    private static async Task AssertDrainsBeforeCompleting(GatedSink sink, Func<Task> startDispose)
    {
        var dispose = startDispose();
        bool returnedEarly;
        try
        {
            returnedEarly = await Task.WhenAny(dispose, Task.Delay(PendingWindow)) == dispose;
        }
        finally
        {
            sink.OpenGate();
        }
        await dispose.CompletesWithin(SchedulingBudget, "the gate is open");

        // Read the count first: it is what the caller sees when dispose returns.
        var delivered = sink.Delivered;
        returnedEarly.Should().BeFalse("every event was still queued behind the closed gate");
        delivered.Should().Equal(Lines(EventCount));
    }

    private sealed class RecordingResource(Func<int> delivered) : IAsyncDisposable
    {
        public List<int> DeliveredAtEachDispose { get; } = [];

        public ValueTask DisposeAsync()
        {
            DeliveredAtEachDispose.Add(delivered());
            return default;
        }
    }
}
