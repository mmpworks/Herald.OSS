#nullable enable

using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using MMP.Herald.Events;
using MMP.Herald.Failures;
using MMP.Herald.Levels;
using MMP.Herald.Quick;
using MMP.Herald.Templating;

namespace MMP.Herald.Pipeline.Kernel;

/// <summary>
/// Kernel-aware async sink wrapper. Stays on the kernel fast path —
/// the kernel hands the buffer directly to <see cref="Log(in LogEventBuffer)"/>;
/// the producer copies it into a reused <c>AsyncEnvelope</c>, writes that to a
/// bounded <see cref="Channel{T}"/>, and returns. A background task drains the
/// channel and forwards events to the inner sink.
///
/// <para>
/// <b>Reused envelopes.</b> Each sink keeps the envelopes that the drain has
/// finished with and fills them again. The producer allocates only while the
/// queue is deeper, or an event is wider, than that envelope has held before.
/// After that an event of up to 16 properties allocates nothing on either
/// thread, and numbers are not boxed. The queue carries a reference, so the
/// size of an event does not lengthen the time under the queue's lock.
/// </para>
///
/// <para>
/// <b>Why this exists.</b> Today's <see cref="AsyncLogger"/> is a chain
/// decorator — registering it via <see cref="Quick.QuickLogBuilder.WithAsyncLogging"/>
/// disqualifies the kernel fast path entirely (the "async" strategy
/// step is intolerable to <see cref="KernelEligibility"/> when its
/// policy is enabled). A pipeline whose only async-related need is
/// "wrap this sink so the producer doesn't block on it" does not need
/// to leave the kernel. This wrapper sits at the sink boundary
/// instead — the kernel fans out to it directly.
/// </para>
///
/// <para>
/// <b>What the inner sink receives.</b> The same shape the producer used, as on
/// the sync route. A typed-argument call arrives in
/// <see cref="LogEventBuffer.CompactProperties"/>; a call with full records
/// arrives in <see cref="LogEventBuffer.Properties"/>. A sink must read the span
/// that is not empty. The buffer is valid only during the call: the envelope is
/// cleared and reused after it. When the inner is legacy-only, the drain
/// materialises a heap <see cref="LogEvent"/> and forwards via
/// <see cref="ILogger.Log(LogEvent)"/>; that allocation, and one box for each
/// number, is on the drain thread.
/// </para>
///
/// <para>
/// <b>Lazy-resolution contract.</b> When the producer fills the envelope, it
/// calls the factory of each property whose value is a
/// <see cref="Func{TResult}"/> and stores the result. A factory that throws
/// gives a fallback text. The factory runs on the producer thread while
/// the original async-flow context (tenant scope, HttpContext,
/// AsyncLocal&lt;T&gt;) is still in effect. Deferring resolution to
/// the drain thread is the cross-tenant PII vector closed in 0.10.2;
/// see the security posture link in the CHANGELOG.
/// </para>
///
/// <para>
/// <b>Cost shape.</b> Different from the in-pipeline transforms
/// (redactor, sampler, enricher, dynamic level). Async is a producer/
/// consumer split, not a per-event predicate; the producer always copies
/// the event into an envelope before enqueuing.
/// </para>
///
/// <para>
/// <b>Drop-on-overflow.</b> The channel runs in <c>Wait</c> mode, but the
/// producer enqueues with the non-blocking <c>TryWrite</c>: when the channel
/// is full, <c>TryWrite</c> returns <c>false</c> immediately (it never
/// blocks the producer) and the wrapper increments <see cref="DroppedCount"/>.
/// This keeps the producer non-blocking while counting every drop, which
/// the <c>DropWrite</c> mode could not do — there <c>TryWrite</c> reports
/// success even when the item is dropped.
/// </para>
///
/// <para>
/// <b>Drain semantics for hot-reload.</b> <see cref="DrainAsync"/>
/// completes the channel writer and waits for the consumer to flush
/// every queued event into the inner sink within a bounded timeout.
/// The hot-reload path uses this to retire the old sink instance
/// after installing the new one: in-flight events finish on the old
/// inner sink, post-swap events route through the new instance, and
/// no event is lost during the swap. Drain is idempotent — calling
/// it again on an already-drained sink completes immediately.
/// </para>
/// </summary>
public sealed class FastPathAsyncSink : ILogger, IKernelSink, IAsyncDisposable
{
    private readonly ILogger _inner;
    private readonly IKernelSink? _innerKernel;
    private readonly Channel<AsyncEnvelope> _channel;
    private readonly AsyncEnvelopePool _pool = new();
    private readonly CancellationTokenSource _cts;
    private readonly Task _consumer;

    // L3 of the async-sink cross-tenant PII fix (0.10.2): capture the
    // tenant scope at CONSTRUCTION time. FastPathAsyncSink must be
    // constructed outside any request scope so this captures the
    // "expected" tenant the drain runs as. QuickLogBuilder.Build()
    // already constructs at bootstrap; the drain-entry assertion below
    // verifies the invariant held.
    private readonly string _constructionTenant;

    // L5 of the async-sink cross-tenant PII fix (0.10.2): structured
    // failure-sink hookup for drain errors. Replaces the prior empty
    // catch — drain errors now surface via _failureSink synchronously
    // (bypassing the possibly-sick async path) carrying GenSource +
    // exception type but NOT the original Properties (no PII through
    // the error path). Null when no failure sink was wired; in that
    // case drain errors still don't crash the consumer thread, they
    // just go unreported (same observable behaviour as 0.10.1).
    private readonly ILogFailureSink? _failureSink;

    private long _droppedCount;
    private long _writtenCount;
    private long _drainErrorCount;
    private Task? _disposal;
    private readonly object _forwarding = new();
    private readonly ExecutionContext? _constructionContext = ExecutionContext.Capture();
    private Task? _emptied;

    public FastPathAsyncSink(
        ILogger inner,
        int boundedCapacity = 1024,
        ILogFailureSink? failureSink = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        if (boundedCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(boundedCapacity), boundedCapacity,
                "Bounded capacity must be greater than zero.");
        }

        _inner = inner;
        // Inner-sink kind decides the drain reconstitution path. We cache
        // the cast once at construction so the drain loop's branch is a
        // single null-check per event instead of a per-event `as`.
        _innerKernel = inner as IKernelSink;
        _failureSink = failureSink;
        // Capture the construction-time tenant once. Subsequent drain-entry
        // assertions compare against this baseline — a mismatch means the
        // sink was constructed inside a request scope (operator error) and
        // the drain would inherit a non-default tenant.
        _constructionTenant = HeraldTenantScope.Current;
        // Wait mode + non-blocking TryWrite gives producer-never-blocks
        // behaviour WITH correct drop counting. Under DropWrite, TryWrite
        // returns true even when the item is silently dropped, so the
        // drop counter never fired. Under Wait, the synchronous TryWrite
        // returns false the instant the channel is full (it does not block —
        // only WriteAsync would). The producer reads that false and counts
        // the drop. Mirrors BatchingLogSinkDecorator in Herald.Sinks.
        _channel = Channel.CreateBounded<AsyncEnvelope>(new BoundedChannelOptions(boundedCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
        _cts = new CancellationTokenSource();
        _consumer = Task.Run(ConsumeAsync);
    }

    /// <summary>Total events successfully enqueued.</summary>
    public long WrittenCount => Interlocked.Read(ref _writtenCount);

    /// <summary>Total events dropped because the channel was full.</summary>
    public long DroppedCount => Interlocked.Read(ref _droppedCount);

    /// <summary>
    /// Total drain-side errors observed while forwarding events to the
    /// inner sink. Increments once per failed forward; the corresponding
    /// failure is also surfaced through <c>ILogFailureSink</c> when one is
    /// wired. Operators can poll this counter as a cheap health signal
    /// without needing a failure-sink subscription.
    /// </summary>
    public long DrainErrorCount => Interlocked.Read(ref _drainErrorCount);

    /// <summary>
    /// The tenant scope this sink was constructed under. The drain entry
    /// asserts the consumer-thread tenant matches this baseline before
    /// processing each event; a mismatch indicates the sink was created
    /// inside a request scope (an operator error) and is reported once
    /// via the failure-sink hookup.
    /// </summary>
    public string ConstructionTenant => _constructionTenant;

    /// <summary>The sink the consumer forwards to.</summary>
    internal ILogger Inner => _inner;

    /// <summary>True once the consumer has finished and no event is queued.</summary>
    internal bool IsDrained => UndeliveredCount == 0;

    /// <summary>
    /// Events still queued, plus the one a running consumer holds. Use it after
    /// a drain: while the queue is open, an idle consumer counts as one too.
    /// </summary>
    internal long UndeliveredCount => Volatile.Read(ref _emptied) switch
    {
        null => _channel.Reader.Count + (_consumer.IsCompleted ? 0 : 1),
        { IsCompletedSuccessfully: true } => 0,
        // The closing thread can hold an event after the consumer has ended.
        _ => _channel.Reader.Count + 1,
    };

    /// <summary>
    /// Kernel-path entry. Copy the buffer into a reused envelope, enqueue,
    /// return. The producer allocates only when the queue is deeper than it
    /// has been before; a warm sink allocates nothing, at any property count
    /// up to 16. An event with more than 16 properties allocates one array on
    /// each call.
    /// </summary>
    public void Log(in LogEventBuffer buffer)
    {
        var envelope = _pool.Rent();
        envelope.Fill(in buffer);
        Enqueue(envelope);
    }

    /// <summary>
    /// Chain-path entry. Copies the heap event into the same envelope, so the
    /// drain handles one type. Lazy factories resolve here, on the chain
    /// caller's thread, which keeps the lazy-resolution contract.
    /// </summary>
    public void Log(LogEvent logEvent)
    {
        var envelope = _pool.Rent();
        envelope.Fill(logEvent);
        Enqueue(envelope);
    }

    // After a successful write the drain owns the envelope, so the producer
    // must not touch it again. A refused envelope is still the producer's.
    private void Enqueue(AsyncEnvelope envelope)
    {
        if (_channel.Writer.TryWrite(envelope))
        {
            Interlocked.Increment(ref _writtenCount);
        }
        else
        {
            Interlocked.Increment(ref _droppedCount);
            _pool.Return(envelope);
        }
    }

    // Read and forward one event as a unit. At a close, the consumer and the
    // closing thread both call this: the lock keeps the order, and keeps the
    // sink from getting two events at once.
    private bool ForwardNext()
    {
        lock (_forwarding)
        {
            if (!_channel.Reader.TryRead(out var envelope)) return false;

            try
            {
                ForwardEnvelope(envelope);
            }
            catch (Exception ex)
            {
                // L5 of the async-sink cross-tenant PII fix (0.10.2):
                // structured fail-loud, never drop. We DO NOT re-throw
                // (would starve the sink) and we DO NOT include the
                // envelope's original properties in the failure event
                // (no PII propagation through the error path). The
                // diagnostic carries the envelope's GenSource (audit
                // context) + the exception type, nothing else.
                Interlocked.Increment(ref _drainErrorCount);
                ReportDrainForwardError(envelope, ex);
            }
            finally
            {
                // Last: the error report above still reads the envelope.
                _pool.Return(envelope);
            }

            return true;
        }
    }

    private async Task ConsumeAsync()
    {
        // L3 of the async-sink cross-tenant PII fix (0.10.2): assert the
        // drain thread's ambient tenant matches the construction-time
        // tenant. The drain thread inherits the ExecutionContext at
        // Task.Run time, which is the bootstrap context; if a future
        // refactor accidentally lifts FastPathAsyncSink construction
        // into a request scope, the assertion catches the drift the
        // first time the drain runs. Defense-in-depth — the L1/L2
        // eager-resolution layers already prevent the actual leak;
        // this catches the structural error that would degrade them.
        if (!string.Equals(HeraldTenantScope.Current, _constructionTenant, StringComparison.Ordinal))
        {
            ReportDrainEntryTenantMismatch();
        }

        // The wait takes no token on purpose. Without one, the channel reuses a
        // single waiter; with one, it allocates a waiter each time the drain goes
        // to sleep. Shutdown still ends the wait: only DisposeAsync cancels, and
        // it completes the writer first.
        while (!_cts.IsCancellationRequested
            && await _channel.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (ForwardNext()) { }
        }
    }

    // Build the smallest event that lets the failure-sink trace which
    // pipeline failed without leaking property contents. GenSource carries
    // the pipeline-provenance token; nothing else does.
    private void ReportDrainEntryTenantMismatch()
    {
        if (_failureSink is null) return;
        var diagnostic = new LogEvent(
            TimeUtc: DateTimeOffset.UtcNow,
            Level: KnownLogLevels.Error,
            Category: LogCategory.None,
            MessageTemplate: "FastPathAsyncSink drain-entry tenant mismatch",
            Message: "FastPathAsyncSink drain-entry tenant mismatch",
            Properties: LogEvent.EmptyProperties,
            Context: LogEvent.EmptyContext,
            TenantId: HeraldTenantScope.Current);
        var ex = new InvalidOperationException(
            $"FastPathAsyncSink drain thread tenant '{HeraldTenantScope.Current}' " +
            $"does not match the construction-time tenant '{_constructionTenant}'. " +
            "The sink must be constructed outside any request scope.");
        try { _failureSink.ReportFailure(diagnostic, ex, source: "FastPathAsyncSink.L3"); }
        catch { /* failure-sink itself failed; swallow to keep drain alive */ }
    }

    private void ReportDrainForwardError(AsyncEnvelope envelope, Exception ex)
    {
        if (_failureSink is null) return;
        // Carry only audit context — GenSource + envelope.TimeUtc + Level
        // + Category + a fixed message. No Properties span the boundary.
        var diagnostic = new LogEvent(
            TimeUtc: envelope.TimeUtc,
            Level: envelope.Level,
            Category: envelope.Category,
            MessageTemplate: "FastPathAsyncSink drain forward failed",
            Message: "FastPathAsyncSink drain forward failed",
            Properties: LogEvent.EmptyProperties,
            Context: LogEvent.EmptyContext,
            EventId: envelope.EventId,
            GenSource: envelope.GenSource,
            TenantId: _constructionTenant);
        try { _failureSink.ReportFailure(diagnostic, ex, source: "FastPathAsyncSink.L5"); }
        catch { /* failure-sink itself failed; swallow to keep drain alive */ }
    }

    // Forward one envelope to the inner sink in the shape the producer used.
    // A legacy inner needs a heap LogEvent, so that allocation, and one box for
    // each scalar, happen here on the drain thread.
    private void ForwardEnvelope(AsyncEnvelope envelope)
    {
        var buffer = envelope.ToBuffer();
        if (_innerKernel is not null) _innerKernel.Log(in buffer);
        else _inner.Log(buffer.ToLogEvent());
    }

    /// <summary>
    /// Default drain timeout used by <see cref="DisposeAsync"/> and the
    /// no-arg <see cref="DrainAsync()"/> overload. Five seconds matches
    /// the original DisposeAsync wait — long enough for a healthy inner
    /// sink to process a backlog, short enough that a hung sink does not
    /// block a hot-reload indefinitely.
    /// </summary>
    public static readonly TimeSpan DefaultDrainTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Complete the channel writer and wait for the consumer to flush
    /// every queued event into the inner sink. Returns <c>true</c> when
    /// the consumer drained successfully within <paramref name="timeout"/>;
    /// <c>false</c> when the wait timed out (the consumer is still alive,
    /// the events still in flight). There is no hard cutoff: after a
    /// time-out <see cref="DisposeAsync"/> cancels, but a consumer that
    /// has started still forwards the whole backlog, and the dispose
    /// waits for it. An inner sink that never returns keeps it waiting.
    ///
    /// <para>
    /// <b>Idempotent.</b> Subsequent calls return immediately because the
    /// writer is already completed and the consumer task is already
    /// terminal. After drain completes, further <see cref="Log(in LogEventBuffer)"/>
    /// calls are silent drops — the writer rejects them and the dropped
    /// counter increments. Operationally this is the right shape: a
    /// drained sink should not pretend events succeeded.
    /// </para>
    /// </summary>
    public async ValueTask<bool> DrainAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        // TryComplete is idempotent — first caller wins, later callers
        // observe false but it does not throw. Safe to call from any
        // thread, any number of times.
        _channel.Writer.TryComplete();

        var emptied = StartEmptying();
        try
        {
            await emptied.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            // A busy pool can deliver the time-out late, after the work ended.
            return emptied.IsCompletedSuccessfully;
        }
    }

    private Task StartEmptying()
    {
        lock (_channel)
        {
            return _emptied ??= ClosingThread.Run(
                _constructionContext, () => { while (ForwardNext()) { } }, _consumer);
        }
    }

    /// <summary>
    /// Drain with the <see cref="DefaultDrainTimeout"/>. Same contract
    /// as the timeout overload otherwise.
    /// </summary>
    public ValueTask<bool> DrainAsync() =>
        DrainAsync(DefaultDrainTimeout, CancellationToken.None);

    public ValueTask DisposeAsync()
    {
        // Every caller waits for the same close. A caller that returned early
        // would go on to close the sinks while the queue still writes to them.
        lock (_channel) return new ValueTask(_disposal ??= CloseAsync());
    }

    private async Task CloseAsync()
    {
        // Drain first. After a time-out the cancel stops only a consumer
        // that has not started yet. A started consumer forwards the rest
        // of the backlog, and this method waits for it to end.
        if (await DrainAsync(DefaultDrainTimeout, CancellationToken.None).ConfigureAwait(false))
        {
            // The consumer may still wait for a worker, only to find the queue empty.
            if (_consumer.IsCompleted) _cts.Dispose();
            return;
        }

        _cts.Cancel();
        try { await _consumer.ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }
}
