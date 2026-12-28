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
/// What happened to the events of the async sinks that dispose drained. Built
/// from the counters the sinks already keep, so logging pays nothing for it.
/// </summary>
/// <param name="Queued">Events the drained queues accepted since they were built.</param>
/// <param name="Delivered">Events handed to the sinks. A sink that throws reports that itself.</param>
/// <param name="Failed">Events whose failure reached the queue, as an audit sink's does.</param>
/// <param name="Dropped">Events logged after the queues closed.</param>
/// <param name="Abandoned">Events not delivered when the time-out ended the wait.</param>
internal sealed record FastPathAsyncSinkDrainReport(
    long Queued, long Delivered, long Failed, long Dropped, long Abandoned)
{
    private const string Source = "FastPathAsyncSink.Shutdown";

    private bool LostEvents => Failed + Dropped + Abandoned > 0;

    public static FastPathAsyncSinkDrainReport Create(
        IReadOnlyList<FastPathAsyncSink> drained, long droppedBeforeDrain)
    {
        var queued = drained.Sum(static s => s.WrittenCount);
        var failed = drained.Sum(static s => s.DrainErrorCount);
        var abandoned = drained.Sum(static s => s.UndeliveredCount);
        return new(
            queued,
            // A producer adds to the queue first and to its counter second, so
            // the counter can be one behind for a moment.
            Delivered: Math.Max(0, queued - failed - abandoned),
            failed,
            Dropped: TotalDropped(drained) - droppedBeforeDrain,
            abandoned);
    }

    public static long TotalDropped(IReadOnlyList<FastPathAsyncSink> sinks) =>
        sinks.Sum(static s => s.DroppedCount);

    /// <summary>
    /// Lost events go to the failure sink. A clean drain is a runtime notice,
    /// so a host that alerts on failures stays quiet. An unused queue says nothing.
    /// </summary>
    public void Write(ILogFailureSink? failureSink, HeraldRuntimeMessagesInstance runtimeMessages)
    {
        if (LostEvents)
        {
            ReportLoss(failureSink);
        }
        else if (Queued > 0)
        {
            runtimeMessages.Publish(Source, Message);
        }
    }

    private void ReportLoss(ILogFailureSink? failureSink)
    {
        var diagnostic = new LogEvent(
            TimeUtc: DateTimeOffset.UtcNow,
            Level: KnownLogLevels.Error,
            Category: LogCategory.None,
            MessageTemplate: Message,
            Message: Message,
            Properties: LogEvent.EmptyProperties,
            Context: LogEvent.EmptyContext);
        try { failureSink?.ReportFailure(diagnostic, new InvalidOperationException(Message), Source); }
        catch { /* the failure sink itself failed; shutdown still has sinks to close */ }
    }

    private string Message =>
        $"Async sink shutdown: {Queued} queued, {Delivered} delivered, {Failed} failed, " +
        $"{Dropped} dropped during the drain, {Abandoned} abandoned at the time-out";
}
