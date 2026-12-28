#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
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
/// The wrapper is read from the logger at dispose time because a hot reload
/// replaces it. The factory's resources are disposed after the drain, since
/// the queued events still have to pass through them.
/// </para>
/// </summary>
internal sealed class FastPathAsyncSinkOwner(
    StructuredLogger logger,
    IAsyncDisposable? pipelineResource) : IAsyncDisposable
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
            await RetireWrapperAsync().ConfigureAwait(false);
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

    private async ValueTask RetireWrapperAsync()
    {
        var wrapper = logger.InstallFastPathAsyncSink(null);
        if (wrapper is null) return;

        var wrapperKernel = logger.KernelOrNull;
        await wrapper.DisposeAsync().ConfigureAwait(false);

        // A retired wrapper rejects events. Send late ones straight to the
        // sinks, as a pipeline with no async sink does. After a timed-out drain
        // the wrapper stays in place: the sink is stuck, and a direct call
        // would block the caller on it. A kernel swapped in by a concurrent
        // reload is left alone.
        if (wrapper.IsDrained && ReferenceEquals(logger.KernelOrNull, wrapperKernel))
        {
            logger.SwapKernel(KernelCompiler.CompileFanOut(new[] { wrapper.Inner }));
        }
    }
}
