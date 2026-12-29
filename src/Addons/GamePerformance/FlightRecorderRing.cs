#nullable enable

using System;
using MMP.Herald.Events;
using MMP.Herald.Levels;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Templating;

namespace MMP.Herald.Addons.GamePerformance;

/// <summary>
/// The storage behind the flight recorder: a fixed number of slots, reserved
/// when the pipeline is built. Holding a line copies it into the oldest slot and
/// adds no memory. A slot whose line has more values than any line before it
/// grows once and keeps the larger size.
///
/// <para>
/// One ring serves both routes through the pipeline. Most calls arrive on the
/// kernel as a stack buffer. A call with a context or an event id arrives on the
/// decorator chain as a heap event. An error on either route replays the lines
/// held by both, in the order they were logged.
/// </para>
/// <para>
/// There are two sets of slots. A trigger swaps them and replays the full set
/// outside the lock, so logging continues during a replay and a sink that logs
/// an error while it receives the replay cannot deadlock.
/// </para>
/// </summary>
internal sealed class FlightRecorderRing
{
    // Values reserved per slot. Lines with more values grow their slot once.
    private const int ReservedValues = 4;

    private readonly object _sync = new();
    private readonly int _capacity;
    private Slots _active;
    private Slots? _spare;
    private bool _reserveValues;
    private ILogger? _chainNext;
    private LogKernel? _kernelNext;

    public FlightRecorderRing(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
        _active = new Slots(capacity);
        _spare = new Slots(capacity);
    }

    /// <summary>Where replayed heap events go.</summary>
    public void SendEventsTo(ILogger next) => System.Threading.Volatile.Write(ref _chainNext, next);

    /// <summary>Where replayed kernel lines go. Reserves the value storage that only kernel lines use.</summary>
    public void SendLinesTo(LogKernel next)
    {
        lock (_sync)
        {
            _kernelNext = next;
            if (_reserveValues) return;
            _reserveValues = true;
            _active.ReserveValues(ReservedValues);
            _spare?.ReserveValues(ReservedValues);
        }
    }

    public void Hold(LogEvent logEvent)
    {
        lock (_sync)
        {
            ref var slot = ref _active.Next();
            slot.Empty();
            slot.Event = logEvent;
        }
    }

    /// <summary>Copy a line into a slot. The caller checks <see cref="CanCopy"/> first.</summary>
    public void Hold(in LogEventBuffer line)
    {
        lock (_sync)
        {
            _active.Next().Copy(in line);
        }
    }

    /// <summary>Send every held line on, oldest first, and empty the ring.</summary>
    public void Replay()
    {
        Slots full;
        lock (_sync)
        {
            if (_active.Count == 0) return;
            full = _active;
            _active = _spare ?? NewSlots();
            _spare = null;
        }

        try
        {
            var chainNext = System.Threading.Volatile.Read(ref _chainNext);
            var kernelNext = System.Threading.Volatile.Read(ref _kernelNext);
            for (var i = 0; i < full.Count; i++)
            {
                full.Oldest(i).Send(chainNext, kernelNext);
            }
        }
        finally
        {
            full.Clear();
            lock (_sync) { _spare ??= full; }
        }
    }

    private Slots NewSlots()
    {
        var slots = new Slots(_capacity);
        if (_reserveValues) slots.ReserveValues(ReservedValues);
        return slots;
    }

    /// <summary>
    /// True when every value is text, a number, a date or another fixed value.
    /// Any other object can change before the replay, and can have a
    /// destructuring rule that hides part of it.
    /// </summary>
    public static bool CanCopy(in LogEventBuffer line)
    {
        foreach (ref readonly var value in line.CompactProperties)
        {
            if (value.Kind is LogPropertyKind.Reference or LogPropertyKind.Boxed && !IsFixed(value.RefValue)) return false;
        }
        foreach (ref readonly var property in line.Properties)
        {
            if (!IsFixed(property.Value)) return false;
            // A private value must become text on this thread, not at the replay.
            if (property.IsPiiSensitive && property.Value is not (null or string)) return false;
        }
        return true;
    }

    private static bool IsFixed(object? value) =>
        value is null
        || Type.GetTypeCode(value.GetType()) != TypeCode.Object
        || value is Guid or DateTimeOffset or TimeSpan or DateOnly or TimeOnly;

    private sealed class Slots
    {
        private readonly Slot[] _items;
        private int _next;

        public Slots(int capacity) => _items = new Slot[capacity];

        public int Count { get; private set; }

        public ref Slot Next()
        {
            ref var slot = ref _items[_next];
            _next = _next + 1 == _items.Length ? 0 : _next + 1;
            if (Count < _items.Length) Count++;
            return ref slot;
        }

        public ref Slot Oldest(int offset)
        {
            var start = Count < _items.Length ? 0 : _next;
            return ref _items[(start + offset) % _items.Length];
        }

        public void ReserveValues(int count)
        {
            for (var i = 0; i < _items.Length; i++) _items[i].ReserveValues(count);
        }

        public void Clear()
        {
            for (var i = 0; i < Count; i++) _items[i].Empty();
            Count = 0;
            _next = 0;
        }
    }

    // Holds either a heap event or a copied kernel line. A kernel line carries
    // its values in one of two forms, the same two that LogEventBuffer has.
    private struct Slot
    {
        public LogEvent? Event;

        private DateTimeOffset _timeUtc;
        private LogLevel? _level;
        private LogCategory? _category;
        private string _template;
        private string _message;
        private LogEventId? _eventId;
        private string? _genSource;
        private LogPropertyCompact[]? _values;
        private int _valueCount;
        private LogProperty[]? _properties;
        private int _propertyCount;

        public void ReserveValues(int count) => _values ??= new LogPropertyCompact[count];

        public void Copy(in LogEventBuffer line)
        {
            Event = null;
            _timeUtc = line.TimeUtc;
            _level = line.Level;
            _category = line.Category;
            _template = line.MessageTemplate;
            _message = line.Message;
            _eventId = line.EventId;
            _genSource = line.GenSource;
            Store(line.CompactProperties, ref _values, ref _valueCount);
            Store(line.Properties, ref _properties, ref _propertyCount);
        }

        // Clears what the previous line left past the new end, so a slot never
        // keeps an old value reachable.
        private static void Store<T>(ReadOnlySpan<T> source, ref T[]? target, ref int count)
        {
            if (source.Length > (target?.Length ?? 0)) target = new T[source.Length];
            source.CopyTo(target);
            if (count > source.Length) Array.Clear(target!, source.Length, Math.Min(count, target!.Length) - source.Length);
            count = source.Length;
        }

        public void Empty()
        {
            Store(ReadOnlySpan<LogPropertyCompact>.Empty, ref _values, ref _valueCount);
            Store(ReadOnlySpan<LogProperty>.Empty, ref _properties, ref _propertyCount);
            Event = null;
            _template = _message = string.Empty;
            _level = null;
            _category = null;
            _eventId = null;
            _genSource = null;
        }

        public readonly void Send(ILogger? chainNext, LogKernel? kernelNext)
        {
            if (Event is null)
            {
                var line = _propertyCount > 0
                    ? new LogEventBuffer(_timeUtc, _level!, _category!, _template, _message,
                        new ReadOnlySpan<LogProperty>(_properties, 0, _propertyCount), _eventId, _genSource)
                    : new LogEventBuffer(_timeUtc, _level!, _category!, _template, _message,
                        new ReadOnlySpan<LogPropertyCompact>(_values, 0, _valueCount), _eventId, _genSource);
                kernelNext!(in line);
                return;
            }

            chainNext!.Log(Event);
        }
    }
}
