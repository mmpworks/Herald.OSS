#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Events;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Quick;
using Xunit;
using static MMP.Herald.OSS.Tests.Quick.FastAsyncSinkReloadDisposalTests;
using static MMP.Herald.OSS.Tests.Quick.FastAsyncSinkTestRig;

namespace MMP.Herald.OSS.Tests.Quick;

/// <summary>Runs alone, because its tests measure how long a close takes.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CloseTimeLimitCollection
{
    public const string Name = "Measures how long a close takes";
}

/// <summary>
/// Pins the time limit of a close. Other tests in this process can hold every
/// thread-pool worker, and the end of a close needs one, so a parallel run
/// measures the other tests too.
/// </summary>
[Collection(CloseTimeLimitCollection.Name)]
public sealed class FastAsyncSinkCloseTimeLimitTests
{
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
}
