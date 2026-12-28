#nullable enable

using System.Threading;

namespace MMP.Herald.Pipeline.Kernel;

/// <summary>
/// The fan-out behind one async queue. The fan-out catches a sink's exception,
/// so the queue cannot see it. This type counts those events for the shutdown
/// report. A sink that catches its own exception stays invisible here.
/// </summary>
internal sealed class FastPathAsyncSinkTarget(SafeCompositeLogger sinks) : ILogger, IKernelSink
{
    private long _failedCount;

    /// <summary>Events that at least one sink threw on. Excludes audit failures, which reach the queue.</summary>
    public long FailedCount => Interlocked.Read(ref _failedCount);

    public void Log(in LogEventBuffer buffer)
    {
        if (!sinks.TryLog(in buffer)) Interlocked.Increment(ref _failedCount);
    }

    public void Log(Events.LogEvent logEvent) => sinks.Log(logEvent);
}

/// <summary>What an async queue did with the events it was given, or the sum over several queues.</summary>
internal readonly record struct FastPathAsyncSinkTotals(long Queued, long Failed, long Dropped)
{
    public FastPathAsyncSinkTotals Add(FastPathAsyncSink sink) => new(
        Queued + sink.WrittenCount,
        Failed + sink.DrainErrorCount + ((sink.Inner as FastPathAsyncSinkTarget)?.FailedCount ?? 0),
        Dropped + sink.DroppedCount);
}
