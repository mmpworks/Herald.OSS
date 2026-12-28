#nullable enable

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Events;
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
        FillBehindClosedGate(sink, EventCount, line => hotPath.Information(LogCategory.App, line));

        result.HotReloadBootstrap!.Reload(ReloadConfig(newConfigHasAsyncSink));

        await AssertDisposeWaitsForTheSink(result, sink);
    }

    // Two reloads leave two retired queues. Dispose must not keep only the last.
    [Fact]
    public async Task DisposeAsync_drains_every_queue_that_several_reloads_retired()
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

        second.OpenGate();
        await AssertDisposeWaitsForTheSink(result, first);
        second.Delivered.Should().Equal(Lines(EventCount));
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
        FillBehindClosedGate(sink, EventCount, line => hotPath.Information(LogCategory.App, line));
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
