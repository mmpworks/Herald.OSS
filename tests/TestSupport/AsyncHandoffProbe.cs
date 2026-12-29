#nullable enable

using System;
using System.Threading;
using MMP.Herald.Configuration.Runtime;
using MMP.Herald.Events;
using MMP.Herald.Levels;
using MMP.Herald.Output.Rendering;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Routing;
using MMP.Herald.Services;

namespace MMP.Herald.OSS.Tests.TestSupport;

/// <summary>
/// Bytes each side of the async handoff allocated for a batch of events that were
/// all queued and all delivered: the median batch of several.
/// </summary>
/// <param name="ProducerBytes">Bytes on the thread that called the logger.</param>
/// <param name="DrainBytes">Bytes on the thread that read the queue and called the sink.</param>
/// <param name="Events">Events in the batch.</param>
/// <param name="PropertiesPerEvent">Properties the sink saw per event.</param>
public readonly record struct AsyncHandoffReading(
    long ProducerBytes, long DrainBytes, int Events, double PropertiesPerEvent)
{
    public double ProducerBytesPerEvent => (double)ProducerBytes / Events;
    public double DrainBytesPerEvent => (double)DrainBytes / Events;
    public double TotalBytesPerEvent => (double)(ProducerBytes + DrainBytes) / Events;
}

/// <summary>
/// Measures allocation on both threads of the async sink route.
///
/// <para>
/// <b>Why AllocationProbe is not enough here.</b> A tight loop against a bounded
/// queue fills it, and the overflow events are dropped. A dropped event may skip
/// work an accepted event does, so an average over both kinds says little about
/// either. The queue also grows its backing array while the loop runs, and that
/// growth lands on the producer whenever the drain falls behind.
/// </para>
///
/// <para>
/// <b>How one round works.</b> The sink parks the drain thread on a first event.
/// The producer then sends a batch that fits in the queue, and its thread counter
/// is read before and after. Then the drain is released and works through the
/// batch while the sink reads the drain thread's counter. The two halves never
/// overlap, so the speed of the drain has no effect on either number.
/// </para>
///
/// <para>
/// <b>Drops.</b> The queue must hold a whole batch. Every round waits until the
/// sink has received the whole batch and throws when it does not, so a reading
/// cannot come from events that were dropped.
/// </para>
///
/// <para>
/// <b>One-off amounts.</b> Each number is the median of several rounds. A cost
/// paid per event is in every round, so the median shows it in full. An amount
/// that turns up in one round, such as the few KB the counter can jump by when
/// the thread moves to a new allocation block, does not reach the median. The
/// price is that a real cost paid in fewer than half of the rounds is not seen.
/// </para>
///
/// <para>
/// <b>What it does not measure.</b> The drain never goes idle inside a batch, so
/// the cost of putting the drain to sleep and waking it again is outside both
/// numbers.
/// </para>
/// </summary>
public static class AsyncHandoffProbe
{
    /// <summary>Events per round. Queues under test need room for more than this.</summary>
    public const int BatchSize = 512;

    /// <summary>A queue capacity that holds a whole batch.</summary>
    public const int QueueCapacity = 1024;

    // 20 rounds of 512 compile the path, fill the name cache, and grow the
    // queue's backing array to its working size before anything is counted.
    private const int WarmupRounds = 20;
    private const int MeasuredRounds = 9;

    public static AsyncHandoffReading Measure(ParkableSink sink, Action<int> send)
    {
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(send);

        for (var i = 0; i < WarmupRounds; i++) Round(sink, send);

        var producer = new long[MeasuredRounds];
        var drain = new long[MeasuredRounds];
        long properties = 0;
        for (var i = 0; i < MeasuredRounds; i++)
        {
            (producer[i], drain[i], var seen) = Round(sink, send);
            properties += seen;
        }

        return new AsyncHandoffReading(
            Median(producer), Median(drain), BatchSize, (double)properties / (MeasuredRounds * BatchSize));
    }

    private static long Median(long[] values)
    {
        Array.Sort(values);
        return values[values.Length / 2];
    }

    private static (long Producer, long Drain, long Properties) Round(ParkableSink sink, Action<int> send)
    {
        sink.ParkOnNextEvent(thenExpect: BatchSize);
        send(0);
        sink.WaitUntilParked();

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 1; i <= BatchSize; i++) send(i);
        var producer = GC.GetAllocatedBytesForCurrentThread() - before;

        sink.Release();
        sink.WaitForExpectedEvents();
        return (producer, sink.DrainBytes, sink.PropertiesSeen);
    }
}

/// <summary>
/// Kernel sink that can hold the drain thread still and that records the drain
/// thread's allocation counter between the release and the last expected event.
///
/// <para>
/// It reads whichever property span the event carries, without boxing a scalar,
/// so the sink adds nothing to the drain number under either layout. As a
/// provider of the "null" kind it stands in for the sink that
/// <c>WithNullSink()</c> adds.
/// </para>
/// </summary>
public sealed class ParkableSink : ILogger, IKernelSink, ILogSinkProvider, IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly ManualResetEventSlim _parked = new(false);
    private readonly ManualResetEventSlim _released = new(true);
    private readonly ManualResetEventSlim _done = new(false);
    private bool _parkNext;
    private int _expected;
    private int _remaining;
    private int _drainThread;
    private bool _threadChanged;
    private long _drainStart;
    private long _checksum;

    /// <summary>Bytes the drain thread allocated for the last expected batch.</summary>
    public long DrainBytes { get; private set; }

    /// <summary>Properties the sink saw in the last expected batch.</summary>
    public long PropertiesSeen { get; private set; }

    /// <summary>Folded property contents; keeps the reads observable.</summary>
    public long Checksum => _checksum;

    public string SinkKind => KnownSinkKinds.Null;

    public ILogger CreateSink(
        LoggingRuntimeSinkDefinition definition,
        ILogLevelRegistry levelRegistry,
        ILogOutputTransformerRegistry transformerRegistry) => this;

    /// <summary>Hold the drain on the next event, then count <paramref name="thenExpect"/> more.</summary>
    public void ParkOnNextEvent(int thenExpect)
    {
        _expected = thenExpect;
        _remaining = thenExpect;
        PropertiesSeen = 0;
        _threadChanged = false;
        _done.Reset();
        _parked.Reset();
        _released.Reset();
        Volatile.Write(ref _parkNext, true);
    }

    public void WaitUntilParked()
    {
        if (!_parked.Wait(Timeout))
            throw new TimeoutException("The first event never reached the sink, so the drain was never parked.");
    }

    public void Release() => _released.Set();

    public void WaitForExpectedEvents()
    {
        if (!_done.Wait(Timeout))
        {
            throw new TimeoutException(
                $"{_expected - Volatile.Read(ref _remaining)} of {_expected} events reached the sink. " +
                "The rest were dropped or lost, so there is no valid allocation reading.");
        }
        if (_threadChanged)
            throw new InvalidOperationException("The drain changed thread inside a batch, so its counter reading is not valid.");
    }

    public void Log(in LogEventBuffer buffer)
    {
        if (Volatile.Read(ref _parkNext))
        {
            _parkNext = false;
            _parked.Set();
            _released.Wait(Timeout);
            _drainThread = Environment.CurrentManagedThreadId;
            _drainStart = GC.GetAllocatedBytesForCurrentThread();
            return;
        }

        var soFar = GC.GetAllocatedBytesForCurrentThread() - _drainStart;
        if (Environment.CurrentManagedThreadId != _drainThread) _threadChanged = true;

        foreach (ref readonly var property in buffer.CompactProperties)
            _checksum += property.ScalarBits ^ property.ScalarBitsHigh ^ (property.RefValue is null ? 0 : 1);
        foreach (ref readonly var property in buffer.Properties)
            _checksum += property.Value is null ? 0 : 1;
        PropertiesSeen += buffer.CompactProperties.Length + buffer.Properties.Length;

        var remaining = _remaining - 1;
        Volatile.Write(ref _remaining, remaining);
        if (remaining == 0)
        {
            DrainBytes = soFar;
            _done.Set();
        }
    }

    public void Log(LogEvent logEvent) =>
        throw new InvalidOperationException("The event left the kernel route, so this sink cannot measure it.");

    public void Dispose()
    {
        _released.Set();
    }
}
