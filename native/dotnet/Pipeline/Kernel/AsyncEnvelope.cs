#nullable enable

using System;
using System.Collections.Concurrent;
using MMP.Herald.Events;
using MMP.Herald.Levels;
using MMP.Herald.Templating;

namespace MMP.Herald.Pipeline.Kernel;

// One event on its way through FastPathAsyncSink's queue. The queue carries the
// reference, so the size of an event does not change the cost of the queue.
//
// Envelopes are reused. One owner at a time: the producer that rented it, then
// the queue, then the drain, then the pool. An owner does not touch an envelope
// after it passed it on.
//
// An envelope keeps the shape the producer used. Compact slots stay compact, so
// a scalar is never boxed. Full records stay full, so no axis is lost.
//
// A LogProperty.Lazy factory runs in Fill, on the producer thread, while the
// caller's AsyncLocal, HttpContext and tenant scope still exist. This is the L1
// layer of the async-sink cross-tenant fix.
internal sealed class AsyncEnvelope
{
    // Eight properties or fewer is the usual event.
    private const int UsualSlots = 8;

    // The widest typed call has 16 arguments. An array that grew past this is
    // released with its event, so one very wide event does not stay in memory.
    private const int RetainedSlots = 16;

    private LogPropertyCompact[] _compact = [];
    private LogProperty[] _full = [];
    private int _compactCount;
    private int _fullCount;
    private string _messageTemplate = "";
    private string _message = "";

    public DateTimeOffset TimeUtc { get; private set; }
    public LogLevel Level { get; private set; } = null!;
    public LogCategory Category { get; private set; } = null!;
    public LogEventId? EventId { get; private set; }
    public string? GenSource { get; private set; }

    public void Fill(in LogEventBuffer buffer)
    {
        SetHeader(
            buffer.TimeUtc, buffer.Level, buffer.Category, buffer.MessageTemplate,
            buffer.Message, buffer.EventId, buffer.GenSource);

        // CopyTo and a second pass, not one loop: a bulk copy into a heap array
        // pays one write barrier for the block. One slot at a time pays two for
        // each slot (8 ints: 37 ns against 68 ns, net10).
        var compact = buffer.CompactProperties;
        EnsureCapacity(ref _compact, compact.Length);
        compact.CopyTo(_compact);
        _compactCount = compact.Length;
        ResolveLazy(_compact.AsSpan(0, _compactCount));

        var full = buffer.Properties;
        EnsureCapacity(ref _full, full.Length);
        full.CopyTo(_full);
        _fullCount = full.Length;
        ResolveLazy(_full.AsSpan(0, _fullCount));
    }

    // Chain entry. LogEvent.Properties is any list, so it is read by index.
    public void Fill(LogEvent logEvent)
    {
        SetHeader(
            logEvent.TimeUtc, logEvent.Level, logEvent.Category, logEvent.MessageTemplate,
            logEvent.Message, logEvent.EventId, logEvent.GenSource);

        var properties = logEvent.Properties;
        var count = properties.Count;
        EnsureCapacity(ref _full, count);
        for (var i = 0; i < count; i++) _full[i] = properties[i];
        _fullCount = count;
        ResolveLazy(_full.AsSpan(0, _fullCount));
    }

    // The buffer points at this envelope's own arrays. It is valid until Clear.
    public LogEventBuffer ToBuffer() => _compactCount > 0
        ? new LogEventBuffer(
            TimeUtc, Level, Category, _messageTemplate, _message,
            new ReadOnlySpan<LogPropertyCompact>(_compact, 0, _compactCount), EventId, GenSource)
        : new LogEventBuffer(
            TimeUtc, Level, Category, _messageTemplate, _message,
            new ReadOnlySpan<LogProperty>(_full, 0, _fullCount), EventId, GenSource);

    // Drop every reference to the event. An envelope that waits in the pool must
    // not keep a caller's objects alive.
    public void Clear()
    {
        Release(ref _compact, ref _compactCount);
        Release(ref _full, ref _fullCount);
        SetHeader(default, null!, null!, "", "", null, null);
    }

    private void SetHeader(
        DateTimeOffset timeUtc, LogLevel level, LogCategory category, string messageTemplate,
        string message, LogEventId? eventId, string? genSource)
    {
        TimeUtc = timeUtc;
        Level = level;
        Category = category;
        _messageTemplate = messageTemplate;
        _message = message;
        EventId = eventId;
        GenSource = genSource;
    }

    // Two sizes up to RetainedSlots, so an envelope grows at most twice for a
    // shape. A shape that a sink never sees costs no memory.
    private static void EnsureCapacity<T>(ref T[] slots, int count)
    {
        if (slots.Length >= count) return;
        slots = new T[count <= UsualSlots ? UsualSlots : Math.Max(count, RetainedSlots)];
    }

    private static void Release<T>(ref T[] slots, ref int count)
    {
        if (slots.Length > RetainedSlots) slots = [];
        else Array.Clear(slots, 0, count);
        count = 0;
    }

    private static void ResolveLazy(Span<LogPropertyCompact> slots)
    {
        foreach (ref var slot in slots)
        {
            // Kind first: it is one byte compare, and only a Reference slot can
            // hold a delegate.
            if (slot.Kind != LogPropertyKind.Reference || slot.RefValue is not Func<object?> factory) continue;
            slot = LogPropertyCompact.From(
                slot.Name, ResolveOnProducerThread(slot.Name, factory), slot.CaptureModeOrDefault);
        }
    }

    private static void ResolveLazy(Span<LogProperty> properties)
    {
        foreach (ref var property in properties)
        {
            if (property.Value is not Func<object?> factory) continue;
            property = property with { Value = ResolveOnProducerThread(property.Name, factory) };
        }
    }

    // A factory that throws gives a fallback text; logging must not fail on a
    // bad property.
    private static object? ResolveOnProducerThread(string propertyName, Func<object?> factory)
    {
        try
        {
            return factory();
        }
        catch (Exception ex)
        {
            return FallbackText.LazyPropertyThrew(propertyName, ex);
        }
    }
}

// The spare envelopes of one sink. The pool starts empty and grows to the
// deepest queue the sink has had; after that Rent does not allocate. It cannot pass the
// queue capacity plus the events that producers and the drain hold at one time.
internal sealed class AsyncEnvelopePool
{
    private readonly ConcurrentQueue<AsyncEnvelope> _spare = new();

    public AsyncEnvelope Rent() => _spare.TryDequeue(out var envelope) ? envelope : new AsyncEnvelope();

    public void Return(AsyncEnvelope envelope)
    {
        envelope.Clear();
        _spare.Enqueue(envelope);
    }
}
