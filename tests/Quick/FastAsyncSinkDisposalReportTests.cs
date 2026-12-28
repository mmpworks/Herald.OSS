#nullable enable

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Diagnostics;
using MMP.Herald.Events;
using MMP.Herald.Failures;
using MMP.Herald.Quick;
using Xunit;
using static MMP.Herald.OSS.Tests.Quick.FastAsyncSinkTestRig;

namespace MMP.Herald.OSS.Tests.Quick;

/// <summary>
/// Pins what dispose tells the operator about the async queue: one report per
/// dispose, with the number of events queued, delivered, failed, dropped while
/// the queue drained, and abandoned at the time-out.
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
            "Async sink shutdown: 9 queued, 9 delivered, 0 failed, 1 dropped during the drain, 0 abandoned at the time-out");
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
                "Async sink shutdown: 9 queued, 0 delivered, 0 failed, 0 dropped during the drain, 9 abandoned at the time-out");
        }
        finally { sink.OpenGate(); }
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
                    && n.Message.EndsWith("23 delivered, 0 failed, 0 dropped during the drain, 0 abandoned at the time-out", StringComparison.Ordinal));
        }
        finally { HeraldRuntimeMessages.OnNotice -= notices.Enqueue; }
    }

    private static string[] ShutdownFailures(QuickLogResult result) =>
        ((DiagnosticLogFailureSink)result.FailureSink).GetEntries()
            .Where(e => e.Source == "FastPathAsyncSink.Shutdown")
            .Select(e => e.Message)
            .ToArray();
}
