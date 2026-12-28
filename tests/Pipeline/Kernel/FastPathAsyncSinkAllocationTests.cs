#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Events;
using MMP.Herald.Levels;
using MMP.Herald.OSS.Tests.TestSupport;
using MMP.Herald.Pipeline;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Quick;
using MMP.Herald.Serilog;
using MMP.Herald.Templating;
using Xunit;

namespace MMP.Herald.OSS.Tests.Pipeline.Kernel;

/// <summary>
/// Pins 0 bytes per event on the async sink route for every value the compact
/// slot stores inline.
///
/// <para>
/// The route boxed each number on its way into the queue (24 bytes for an int),
/// and no test saw it: the 0-byte tests ran the sync route, and the async tests
/// checked values only. These tests run numbers through the queue and read the
/// allocation counters of both threads. <see cref="AsyncHandoffProbe"/> says how
/// the reading avoids dropped events and a slow drain.
/// </para>
///
/// <para>
/// Two costs are outside these tests. A sink without the kernel interface gets a
/// heap event by design. And the drain allocates when it runs out of events and
/// goes back to waiting; the probe keeps the queue non-empty, so 0 here means
/// 0 per event while events are queued, not 0 for a logger that is mostly idle.
/// </para>
/// </summary>
public sealed class FastPathAsyncSinkAllocationTests
{
    // ── The probe itself ─────────────────────────────────────────────────

    private static object? s_boxTarget;

    // A probe that always reads 0 would pass every test below. This one adds a
    // known box to a call that allocates nothing, and the probe must show it.
    [Fact]
    public async Task Probe_reports_a_box_made_on_the_producer_thread()
    {
        using var sink = new ParkableSink();
        await using var async = new FastPathAsyncSink(sink, AsyncHandoffProbe.QueueCapacity);

        var reading = AsyncHandoffProbe.Measure(sink, i =>
        {
            s_boxTarget = i;
            SendCompact(async, NoSlots);
        });

        reading.ProducerBytesPerEvent.Should().Be(IntBoxBytes);
        reading.DrainBytesPerEvent.Should().Be(0);
    }

    // Object header, method table pointer, and the padded payload.
    private static int IntBoxBytes => 3 * IntPtr.Size;

    // ── Through the public builder ───────────────────────────────────────

    [Theory]
    [MemberData(nameof(TypedArgCalls.Names), MemberType = typeof(TypedArgCalls))]
    public async Task Builder_route_allocates_nothing_on_the_calling_thread(string shape)
    {
        var (reading, arity) = await MeasureThroughBuilder(shape);

        reading.PropertiesPerEvent.Should().Be(arity, "a reading only counts when the arguments arrived");
        reading.ProducerBytesPerEvent.Should().Be(0,
            "a call with ({0}) must queue its values without a heap allocation", shape);
    }

    // Both threads. A fix that moves the box from the caller to the drain passes
    // the test above and fails this one.
    [Theory]
    [MemberData(nameof(TypedArgCalls.Names), MemberType = typeof(TypedArgCalls))]
    public async Task Builder_route_allocates_nothing_from_call_to_kernel_sink(string shape)
    {
        var (reading, arity) = await MeasureThroughBuilder(shape);

        reading.PropertiesPerEvent.Should().Be(arity, "a reading only counts when the arguments arrived");
        reading.TotalBytesPerEvent.Should().Be(0,
            "({0}) read {1} B on the caller and {2} B on the drain, per event",
            shape, reading.ProducerBytesPerEvent, reading.DrainBytesPerEvent);
    }

    // The Serilog-shaped adapter feeds the same queue through its own overloads.
    [Fact]
    public async Task Serilog_adapter_route_allocates_nothing_from_call_to_kernel_sink()
    {
        using var sink = new ParkableSink();
        await using var pipeline = BuildAsyncPipeline(sink);
        var adapter = new SerilogLoggerAdapter(pipeline.Logger);

        var reading = AsyncHandoffProbe.Measure(sink,
            i => adapter.Information("a {A} b {B} c {C} d {D}", i, i * 0.5, 1.5m, "text"));

        reading.PropertiesPerEvent.Should().Be(4);
        reading.TotalBytesPerEvent.Should().Be(0);
    }

    // ── Directly on the sink ─────────────────────────────────────────────

    private static readonly LogPropertyCompact[] NoSlots = [];

    private static readonly Dictionary<string, LogPropertyCompact[]> Slots = new()
    {
        ["Null"] = [new LogPropertyCompact("X", null)],
        ["Int32"] = [LogPropertyCompact.From("X", 42)],
        ["Int64"] = [LogPropertyCompact.From("X", 42L)],
        ["Double"] = [LogPropertyCompact.From("X", 4.2)],
        ["Boolean"] = [LogPropertyCompact.From("X", true)],
        ["DateTime"] = [LogPropertyCompact.From("X", DateTime.UnixEpoch)],
        ["String"] = [LogPropertyCompact.From("X", "text")],
        ["Reference"] = [LogPropertyCompact.From("X", new Version(1, 2))],
        ["Boxed"] = [new LogPropertyCompact("X", (object)42)],
        ["TimeSpan"] = [LogPropertyCompact.From("X", TimeSpan.FromSeconds(1))],
        ["Guid"] = [LogPropertyCompact.From("X", Guid.Empty)],
        ["Decimal"] = [LogPropertyCompact.From("X", 4.2m)],
        ["DateTimeOffset"] = [LogPropertyCompact.From("X", DateTimeOffset.UnixEpoch)],
        ["Int32 {@X}"] = [LogPropertyCompact.From("X", 42, LogPropertyCaptureMode.Destructure)],
        ["Decimal {$X}"] = [LogPropertyCompact.From("X", 4.2m, LogPropertyCaptureMode.Stringify)],
        ["4 x Int32"] = Ints(4),
        ["8 x Int32"] = Ints(8),
    };

    public static TheoryData<string> SlotNames
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (var name in Slots.Keys) data.Add(name);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(SlotNames))]
    public async Task Direct_sink_allocates_nothing_for_any_compact_slot(string name)
    {
        var slots = Slots[name];
        var reading = await MeasureDirect(slots);

        reading.PropertiesPerEvent.Should().Be(slots.Length, "a reading only counts when the slots arrived");
        reading.TotalBytesPerEvent.Should().Be(0,
            "({0}) read {1} B on the producer and {2} B on the drain, per event",
            name, reading.ProducerBytesPerEvent, reading.DrainBytesPerEvent);
    }

    // The table above names kinds by hand, so a kind added to the enum later
    // would otherwise go unmeasured.
    [Fact]
    public void Direct_sink_cases_cover_every_LogPropertyKind()
    {
        Slots.Values.SelectMany(static s => s).Select(static s => s.Kind).Distinct()
            .Should().BeEquivalentTo(Enum.GetValues<LogPropertyKind>());
    }

    // Above 8 properties the sink documents one overflow array per event, so the
    // number is not 0. Numbers must still cost the same as strings: any
    // difference between the two is boxing.
    [Theory]
    [InlineData(9)]
    [InlineData(16)]
    public async Task More_than_8_numbers_cost_the_same_as_the_same_count_of_strings(int arity)
    {
        var strings = await MeasureDirect(Enumerable.Range(0, arity)
            .Select(static i => LogPropertyCompact.From("p" + i, "text")).ToArray());
        var numbers = await MeasureDirect(Ints(arity));

        numbers.TotalBytesPerEvent.Should().Be(strings.TotalBytesPerEvent);
    }

    // A full queue is when the process is already behind. The events it drops
    // must not add garbage on top.
    [Fact]
    public async Task Events_dropped_on_a_full_queue_allocate_nothing()
    {
        const int capacity = 4, warmup = 10_000, measured = 10_000;
        using var sink = new ParkableSink();
        await using var async = new FastPathAsyncSink(sink, capacity);
        var slots = Ints(1);

        sink.ParkOnNextEvent(thenExpect: capacity);
        SendCompact(async, slots);
        sink.WaitUntilParked();
        for (var i = 0; i < capacity + warmup; i++) SendCompact(async, slots);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < measured; i++) SendCompact(async, slots);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;

        sink.Release();
        sink.WaitForExpectedEvents();

        async.DroppedCount.Should().Be(warmup + measured, "every measured event must have been a drop");
        ((double)bytes / measured).Should().Be(0);
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static LogPropertyCompact[] Ints(int count) =>
        Enumerable.Range(0, count).Select(static i => LogPropertyCompact.From("p" + i, i)).ToArray();

    private static QuickLogResult BuildAsyncPipeline(ParkableSink sink) =>
        QuickLogBuilder.Create()
            .WithCustomSinkProvider(sink)
            .WithNullSink()
            .WithMinimumLevel("trace")
            .WithFastAsyncSink(AsyncHandoffProbe.QueueCapacity)
            .BuildAndCommit();

    private static async Task<(AsyncHandoffReading Reading, int Arity)> MeasureThroughBuilder(string shape)
    {
        var call = TypedArgCalls.Get(shape);
        using var sink = new ParkableSink();
        await using var pipeline = BuildAsyncPipeline(sink);
        var logger = pipeline.Logger;
        return (AsyncHandoffProbe.Measure(sink, i => call.Send(logger, i)), call.Arity);
    }

    private static async Task<AsyncHandoffReading> MeasureDirect(LogPropertyCompact[] slots)
    {
        using var sink = new ParkableSink();
        await using var async = new FastPathAsyncSink(sink, AsyncHandoffProbe.QueueCapacity);
        return AsyncHandoffProbe.Measure(sink, _ => SendCompact(async, slots));
    }

    private static void SendCompact(FastPathAsyncSink sink, LogPropertyCompact[] slots)
    {
        var buffer = new LogEventBuffer(
            DateTimeOffset.UnixEpoch, KnownLogLevels.Information, LogCategory.App,
            "t", string.Empty, (ReadOnlySpan<LogPropertyCompact>)slots);
        sink.Log(in buffer);
    }
}
