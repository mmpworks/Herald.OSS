#nullable enable

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Diagnostics;
using MMP.Herald.Events;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Quick;
using Xunit;
using static MMP.Herald.OSS.Tests.Quick.FastAsyncSinkTestRig;

namespace MMP.Herald.OSS.Tests.Quick;

/// <summary>
/// Pins the line the first dispose of a used async queue writes: the number of
/// events queued, delivered, failed, dropped by a full queue, dropped during the
/// drain, and abandoned at the time-out.
/// </summary>
public sealed class FastAsyncSinkDisposalReportTests
{
    // The queue takes no new events once dispose started. The event is lost,
    // so it must be counted and reported.
    [Fact]
    public async Task An_event_logged_during_the_drain_is_dropped_counted_and_reported()
    {
        var sink = new GatedSink();
        var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
        LogBehindClosedGate(result, sink);

        var dispose = result.DisposeAsync().AsTask();
        result.Logger.Information(LogCategory.App, "during the drain");
        sink.OpenGate();
        await dispose.CompletesWithin(SchedulingBudget, "the gate is open");

        sink.Delivered.Should().Equal(Lines(EventCount));
        result.Logger.FastPathAsyncSinkOrNull!.DroppedCount.Should().Be(1, "the count stays readable after dispose");
        ShutdownFailures(result).Should().Equal(
            "Async sink shutdown: 9 queued, 9 delivered, 0 failed, 0 dropped by a full queue, 1 dropped during the drain, 0 abandoned at the time-out");
    }

    [Fact]
    public async Task Events_still_queued_at_the_time_out_are_reported_as_abandoned()
    {
        var sink = new GatedSink();
        var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
        LogBehindClosedGate(result, sink);
        try
        {
            await result.DisposeAsync().AsTask().CompletesWithin(SchedulingBudget, "a stuck sink must not hang shutdown");

            ShutdownFailures(result).Should().Equal(
                "Async sink shutdown: 9 queued, 0 delivered, 0 failed, 0 dropped by a full queue, 0 dropped during the drain, 9 abandoned at the time-out");
        }
        finally { sink.OpenGate(); }
    }

    [Fact]
    public async Task Only_the_first_event_dropped_after_a_timed_out_drain_writes_a_line()
    {
        var sink = new GatedSink();
        var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
        LogBehindClosedGate(result, sink);
        try
        {
            await result.DisposeAsync().AsTask().CompletesWithin(SchedulingBudget, "a stuck sink must not hang shutdown");

            result.Logger.Information(LogCategory.App, "late 1");
            ShutdownFailures(result).Skip(1).Should().Equal(LateDropLine);
            result.Logger.Information(LogCategory.App, "late 2");
            ShutdownFailures(result).Skip(1).Should().Equal(LateDropLine);
            result.Logger.FastPathAsyncSinkOrNull!.DroppedCount.Should().Be(2);
        }
        finally { sink.OpenGate(); }
    }

    // A consumer that is not finished counts as holding one event. When it never
    // held one, the line must not say that more was abandoned than was queued.
    [Fact]
    public async Task Abandoned_is_never_more_than_queued()
    {
        var sink = new GatedSink();
        await using var neverUsed = new FastPathAsyncSink(sink);

        var report = FastPathAsyncSinkDrainReport.Create(default, default, [neverUsed]);

        report.Abandoned.Should().Be(0);
    }

    // A clean shutdown is not a failure. A host that alerts on its failure
    // sink must stay quiet, so the report goes out as a runtime notice.
    [Fact]
    public async Task A_dispose_that_loses_nothing_reports_a_notice_and_no_failure()
    {
        const int uniqueCount = 23; // tells this pipeline's notice from parallel tests
        var notices = new ConcurrentQueue<RuntimeNotice>();
        HeraldRuntimeMessages.OnNotice += notices.Enqueue;
        try
        {
            var sink = new GatedSink();
            var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
            LogBehindClosedGate(result, sink, uniqueCount);
            sink.OpenGate();
            await result.DisposeAsync();
            await result.DisposeAsync();

            ShutdownFailures(result).Should().BeEmpty();
            notices.Where(n => n.Message.StartsWith("Async sink shutdown: 23 queued", StringComparison.Ordinal))
                .Should().ContainSingle("a second dispose has nothing to report")
                .Which.Should().Match<RuntimeNotice>(n =>
                    n.Severity == NoticeSeverity.Info
                    && n.Message.EndsWith("23 delivered, 0 failed, 0 dropped by a full queue, 0 dropped during the drain, 0 abandoned at the time-out", StringComparison.Ordinal));
        }
        finally { HeraldRuntimeMessages.OnNotice -= notices.Enqueue; }
    }

    // An audit sink's exception reaches the queue. Another sink's exception
    // stops in the fan-out. The event is lost for that sink either way.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_event_the_sink_throws_on_is_reported_as_failed_and_not_as_delivered(bool isAudit)
    {
        var sink = new GatedSink { ThrowOn = "line 3", IsAudit = isAudit };
        var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
        LogBehindClosedGate(result, sink);
        sink.OpenGate();

        await result.DisposeAsync().AsTask().CompletesWithin(SchedulingBudget, "the gate is open");

        ShutdownFailures(result).Should().Equal(
            "Async sink shutdown: 9 queued, 8 delivered, 1 failed, 0 dropped by a full queue, 0 dropped during the drain, 0 abandoned at the time-out");
    }
}
