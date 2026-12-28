#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using MMP.Herald.Diagnostics;
using MMP.Herald.Events;
using MMP.Herald.Failures;
using MMP.Herald.Levels;
using MMP.Herald.Pipeline.Kernel;

namespace MMP.Herald.Quick;

/// <summary>
/// What happened to the events of every async queue since the pipeline was
/// built. The numbers come from counters, so logging allocates nothing for it.
/// </summary>
/// <param name="Queued">Events the queues accepted.</param>
/// <param name="Delivered">Events that every sink took without an exception.</param>
/// <param name="Failed">Events that at least one sink threw on.</param>
/// <param name="Refused">
/// Events dropped before dispose because the queue was full. Includes an event
/// that a hot reload caught on its way into the replaced queue.
/// </param>
/// <param name="Dropped">Events logged after the queues closed.</param>
/// <param name="Abandoned">Events not delivered when the time-out ended the wait.</param>
internal sealed record FastPathAsyncSinkDrainReport(
    long Queued, long Delivered, long Failed, long Refused, long Dropped, long Abandoned)
{
    private const string Source = "FastPathAsyncSink.Shutdown";

    private bool LostEvents => Failed + Refused + Dropped + Abandoned > 0;

    public static FastPathAsyncSinkDrainReport Create(
        FastPathAsyncSinkTotals before, FastPathAsyncSinkTotals after, IReadOnlyList<FastPathAsyncSink> drained)
    {
        // The clamp covers a consumer that never got a thread: it holds no event.
        var abandoned = drained.Sum(static s => Math.Min(s.UndeliveredCount, s.WrittenCount));
        return new(
            after.Queued,
            // A producer adds to the queue first and to its counter second, so
            // the counter can be one behind for a moment.
            Delivered: Math.Max(0, after.Queued - after.Failed - abandoned),
            after.Failed,
            Refused: before.Dropped,
            Dropped: after.Dropped - before.Dropped,
            abandoned);
    }

    /// <summary>
    /// Lost events go to the failure sink. A clean drain is a runtime notice,
    /// so a host that alerts on failures stays quiet. An unused queue says nothing.
    /// </summary>
    public void Write(ILogFailureSink? failureSink, HeraldRuntimeMessagesInstance runtimeMessages)
    {
        if (LostEvents)
        {
            ReportLoss(failureSink, Message);
        }
        else if (Queued > 0)
        {
            runtimeMessages.Publish(Source, Message);
        }
    }

    /// <summary>The one line for events logged after a drain that timed out.</summary>
    public static void WriteLateDrop(ILogFailureSink? failureSink) => ReportLoss(
        failureSink,
        "Async sink shutdown: the drain timed out, so this event was dropped. Later events are dropped without a report");

    private static void ReportLoss(ILogFailureSink? failureSink, string message)
    {
        var diagnostic = new LogEvent(
            TimeUtc: DateTimeOffset.UtcNow,
            Level: KnownLogLevels.Error,
            Category: LogCategory.None,
            MessageTemplate: message,
            Message: message,
            Properties: LogEvent.EmptyProperties,
            Context: LogEvent.EmptyContext);
        try { failureSink?.ReportFailure(diagnostic, new InvalidOperationException(message), Source); }
        catch { /* the failure sink itself failed; the shutdown and the caller go on */ }
    }

    private string Message =>
        $"Async sink shutdown: {Queued} queued, {Delivered} delivered, {Failed} failed, " +
        $"{Refused} dropped by a full queue, {Dropped} dropped during the drain, {Abandoned} abandoned at the time-out";
}
