#nullable enable

using System;
using System.Threading;
using MMP.Herald.Events;

namespace MMP.Herald.Pipeline.Kernel;

/// <summary>
/// Takes the place of an async queue whose shutdown timed out. The closed queue
/// still refuses and counts each event. The first one also runs
/// <paramref name="onFirstDrop"/>; one line is enough, and a busy logger must
/// not flood the failure sink.
/// </summary>
internal sealed class LateDropSink(FastPathAsyncSink closedQueue, Action onFirstDrop) : ILogger, IKernelSink
{
    private int _reported;

    public void Log(in LogEventBuffer buffer)
    {
        closedQueue.Log(in buffer);
        ReportOnce();
    }

    public void Log(LogEvent logEvent)
    {
        closedQueue.Log(logEvent);
        ReportOnce();
    }

    private void ReportOnce()
    {
        if (Interlocked.Exchange(ref _reported, 1) == 0) onFirstDrop();
    }
}
