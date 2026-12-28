#nullable enable

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MMP.Herald.Failures;
using MMP.Herald.Pipeline;
using MMP.Herald.Pipeline.Kernel;

namespace MMP.Herald.Quick;

/// <summary>
/// Gives the <see cref="FastPathAsyncSink"/> installed on a logger an owner at
/// shutdown. The pipeline factory finishes before the wrapper exists, so the
/// factory's own resource list cannot carry it. This type stands in front of
/// that list as the bootstrap result's <c>AsyncResource</c>.
///
/// <para>
/// The wrappers are read from the logger at dispose time because a hot reload
/// replaces them, and a replaced one can still have events queued. The
/// factory's resources are disposed after the drain, since the queued events
/// still have to pass through them.
/// </para>
/// </summary>
internal sealed class FastPathAsyncSinkOwner(
    StructuredLogger logger,
    IAsyncDisposable? pipelineResource,
    ILogFailureSink? failureSink = null) : IAsyncDisposable
{
    private Task? _disposal;

    // An overlapping caller waits for the first one. If it returned early, its
    // caller would go on to dispose the sinks under the running drain.
    public async ValueTask DisposeAsync()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _disposal, completion.Task, null) is { } running)
        {
            await running.ConfigureAwait(false);
            return;
        }

        try
        {
            var report = await DrainWrappersAsync().ConfigureAwait(false);
            report.Write(failureSink, logger.RuntimeMessages);
        }
        finally
        {
            try
            {
                if (pipelineResource is not null)
                {
                    await pipelineResource.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                completion.SetResult();
            }
        }
    }

    // Closing the slot first means a concurrent reload cannot add a queue this
    // drain does not know about. The wrappers drain side by side, so one
    // time-out covers them all.
    private async ValueTask<FastPathAsyncSinkDrainReport> DrainWrappersAsync()
    {
        var slot = logger.FastPathAsyncSinkSlot;
        var wrappers = slot.Close();
        var before = slot.Totals();
        // DrainAsync, because DisposeAsync goes on waiting for a stuck sink
        // after the time-out.
        await Task.WhenAll(wrappers.Select(static w => w.DrainAsync().AsTask())).ConfigureAwait(false);

        // A closed wrapper rejects events. Send late ones straight to the
        // sinks, as a pipeline with no async sink does. After a timed-out drain
        // drop them instead: a sink is stuck, and a direct call could block the
        // caller on it. Two queues can share a sink, so one stuck queue decides.
        if (wrappers.All(static w => w.IsDrained))
        {
            slot.BypassCurrent();
        }
        else
        {
            slot.DropLaterEvents(() => FastPathAsyncSinkDrainReport.WriteLateDrop(failureSink));
        }

        // Counted after the kernel change, because until then a wrapper drops events.
        return FastPathAsyncSinkDrainReport.Create(before, after: slot.Totals(), wrappers);
    }
}
