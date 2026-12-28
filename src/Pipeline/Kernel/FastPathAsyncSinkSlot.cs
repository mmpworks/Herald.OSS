#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace MMP.Herald.Pipeline.Kernel;

/// <summary>
/// Holds the <see cref="FastPathAsyncSink"/> a logger writes to, and every
/// earlier one that still has events queued. Dispose needs both: a hot reload
/// drains the old queue in the background, and the sinks behind that queue
/// must stay open until it is empty.
///
/// <para>
/// One lock covers the queue, its kernel and the retired list. No caller can
/// see a queue that has left the slot and is not yet on the list. Logging
/// threads never take the lock; they read the kernel only.
/// </para>
/// </summary>
internal sealed class FastPathAsyncSinkSlot(KernelHolder kernelHolder, Func<LogKernel, LogKernel> withRecorder)
{
    private readonly object _sync = new();
    private readonly List<FastPathAsyncSink> _retired = [];
    private FastPathAsyncSink? _current;
    private LogKernel? _currentKernel;
    private bool _isClosed;

    // The retired queues that are empty and no longer on the list.
    private FastPathAsyncSinkTotals _forgotten;

    /// <summary>
    /// The installed async sink. It stays here after <see cref="Close"/>, so
    /// its counters can be read after dispose.
    /// </summary>
    public FastPathAsyncSink? Current => Volatile.Read(ref _current);

    /// <summary>
    /// Queue events for <paramref name="sinks"/> from now on. Returns the
    /// replaced async sink, which the caller must dispose. A closed slot
    /// ignores the call: no one would drain the new queue, so the kernel the
    /// caller already installed keeps writing to the sinks directly.
    /// </summary>
    public FastPathAsyncSink? Install(SafeCompositeLogger sinks, int boundedCapacity)
    {
        lock (_sync)
        {
            if (_isClosed) return null;

            var next = new FastPathAsyncSink(new FastPathAsyncSinkTarget(sinks), boundedCapacity);
            var prior = RetireCurrent();
            _currentKernel = withRecorder(KernelCompiler.CompileFanOut(new ILogger[] { next }));
            Volatile.Write(ref _current, next);
            kernelHolder.Swap(_currentKernel);
            return prior;
        }
    }

    /// <summary>
    /// Take the async sink out. The caller must dispose the returned instance
    /// and has already installed a kernel that does not use it. A closed slot
    /// returns null, because dispose owns the instance.
    /// </summary>
    public FastPathAsyncSink? Remove()
    {
        lock (_sync)
        {
            if (_isClosed) return null;

            var prior = RetireCurrent();
            Volatile.Write(ref _current, null);
            _currentKernel = null;
            return prior;
        }
    }

    /// <summary>
    /// Refuse further changes and return every async sink that can still have
    /// queued events, the installed one last.
    /// </summary>
    public IReadOnlyList<FastPathAsyncSink> Close()
    {
        lock (_sync)
        {
            _isClosed = true;
            return _current is null ? [.. _retired] : [.. _retired, _current];
        }
    }

    /// <summary>The totals of every queue since the pipeline was built.</summary>
    public FastPathAsyncSinkTotals Totals()
    {
        lock (_sync)
        {
            var retired = Sum(_forgotten, _retired);
            return _current is null ? retired : retired.Add(_current);
        }
    }

    /// <summary>Send later events straight to the sinks, on the caller's thread.</summary>
    public void BypassCurrent() => ReplaceCurrentKernel(static queue => queue.Inner);

    /// <summary>Drop later events, and run <paramref name="onFirstDrop"/> for the first one.</summary>
    public void DropLaterEvents(Action onFirstDrop) =>
        ReplaceCurrentKernel(queue => new LateDropSink(queue, onFirstDrop));

    // Does nothing when a reload has installed another kernel since.
    private void ReplaceCurrentKernel(Func<FastPathAsyncSink, ILogger> target)
    {
        lock (_sync)
        {
            if (_current is null) return;
            var next = withRecorder(KernelCompiler.CompileFanOut(new[] { target(_current) }));
            kernelHolder.TrySwap(expected: _currentKernel, next);
        }
    }

    private static FastPathAsyncSinkTotals Sum(
        FastPathAsyncSinkTotals seed, IEnumerable<FastPathAsyncSink> sinks) =>
        sinks.Aggregate(seed, static (totals, sink) => totals.Add(sink));

    // Drops the drained entries first, so the list does not grow with the
    // number of reloads. Their totals stay for the shutdown report.
    private FastPathAsyncSink? RetireCurrent()
    {
        var drained = _retired.FindAll(static sink => sink.IsDrained);
        _forgotten = Sum(_forgotten, drained);
        _retired.RemoveAll(drained.Contains);
        if (_current is not null) _retired.Add(_current);
        return _current;
    }
}
