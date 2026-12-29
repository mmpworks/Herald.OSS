#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;

namespace MMP.Herald.Pipeline;

/// <summary>
/// Empties an async queue at shutdown on a thread of its own. The normal
/// consumer needs a thread-pool worker, and a busy program can have none free
/// for longer than a close waits.
/// </summary>
internal static class ClosingThread
{
    /// <summary>
    /// Run <paramref name="emptyQueue"/> once. The work sees the ambient values
    /// of <paramref name="context"/>, never those of the caller that closes: the
    /// caller can be inside another tenant's scope.
    /// </summary>
    /// <returns>
    /// A task that ends with the work, or <paramref name="consumer"/> when this
    /// platform cannot start a thread.
    /// </returns>
    public static Task Run(ExecutionContext? context, Action emptyQueue, Task consumer)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void Work()
        {
            try
            {
                emptyQueue();
                done.TrySetResult();
            }
            catch (OperationCanceledException)
            {
                done.TrySetCanceled();
            }
            catch (Exception exception)
            {
                done.TrySetException(exception);
            }
        }

        try
        {
            new Thread(() =>
            {
                if (context is null) Work();
                else ExecutionContext.Run(context, static work => ((Action)work!)(), (Action)Work);
            })
            {
                IsBackground = true,
                Name = "Herald queue close",
            }.UnsafeStart();
        }
        catch (Exception exception) when (
            exception is PlatformNotSupportedException or OutOfMemoryException or ThreadStartException)
        {
            return consumer;
        }

        return done.Task;
    }
}
