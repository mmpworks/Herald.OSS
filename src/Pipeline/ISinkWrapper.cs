#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MMP.Herald.Routing.Loopback;

namespace MMP.Herald.Pipeline;

/// <summary>
/// A decorator around one sink that owns nothing itself. Shutdown code looks
/// through it, so the sink underneath still gets its close call.
/// </summary>
internal interface ISinkWrapper
{
    ILogger WrappedSink { get; }
}

internal static class SinkClosing
{
    /// <summary>The first object under <paramref name="sink"/> that is not a plain wrapper.</summary>
    public static ILogger Unwrap(ILogger sink)
    {
        while (sink is ISinkWrapper wrapper)
        {
            sink = wrapper.WrappedSink;
        }

        return sink;
    }

    // Two routes can share one sink, and that sink closes once.
    public static IEnumerable<ILogger> Owners(IEnumerable<ILogger> sinks) =>
        sinks.Select(Unwrap).Distinct<ILogger>(ReferenceEqualityComparer.Instance);

    /// <summary>The async close of an unwrapped sink, or null when it has none.</summary>
    public static IAsyncDisposable? AsyncClose(ILogger owner) => owner switch
    {
        LoopbackInterceptor { NeedsAsyncClose: false } => null,
        _ => owner as IAsyncDisposable,
    };
}

/// <summary>
/// Closes the async sinks a pipeline uses at the moment it closes. It reads the
/// sinks then, not when the pipeline is built, because a hot reload can swap them.
/// </summary>
internal sealed class AsyncSinkCloser(ILogger routedSinks) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        IReadOnlyList<ILogger> sinks = routedSinks is SafeCompositeLogger composite
            ? composite.Children
            : [routedSinks];

        // Side by side, so one slow sink does not use up the time of the others.
        await Task.WhenAll(SinkClosing.Owners(sinks)
            .Select(SinkClosing.AsyncClose)
            .OfType<IAsyncDisposable>()
            .Select(CloseAsync)).ConfigureAwait(false);
    }

    // An async method, so a sink that throws at once does not stop the others.
    private static async Task CloseAsync(IAsyncDisposable sink) =>
        await sink.DisposeAsync().ConfigureAwait(false);
}
