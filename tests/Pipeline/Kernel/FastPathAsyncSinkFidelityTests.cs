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
/// What goes into the async queue comes out the same: names, values, capture
/// modes, formats, and visibility, for the sizes and value types the queue slot
/// has to carry.
///
/// <para>
/// The sinks read events through <see cref="LogEventBuffer.ToLogEvent"/> or as a
/// heap event, so these tests hold whichever property span the drain fills.
/// Values are compared through <see cref="ExactProperty"/>, which keeps the bits
/// of a double, the scale of a decimal, and the offset of a DateTimeOffset.
/// </para>
/// </summary>
public sealed class FastPathAsyncSinkFidelityTests
{
    private static readonly DateTimeOffset EventTime = new(2026, 5, 15, 12, 0, 0, TimeSpan.Zero);

    // ── Compact slots: every kind, edge values, every capture mode ───────

    private sealed record EdgeValue(object? Original, Func<LogPropertyCaptureMode, LogPropertyCompact> Slot);

    private static EdgeValue Edge<T>(T value) =>
        new(value, mode => LogPropertyCompact.From("X", value, mode));

    private enum Color { Red = 1 }

    private readonly record struct ThreeLongs(long A, long B, long C);

    private static readonly object SharedReference = new Version(1, 2, 3);

    private static readonly Dictionary<string, EdgeValue> EdgeValues = new()
    {
        ["int 0"] = Edge(0),
        ["int -1"] = Edge(-1),
        ["int min"] = Edge(int.MinValue),
        ["int max"] = Edge(int.MaxValue),
        ["long min"] = Edge(long.MinValue),
        ["long max"] = Edge(long.MaxValue),
        ["double NaN"] = Edge(double.NaN),
        ["double NaN with payload"] = Edge(BitConverter.Int64BitsToDouble(0x7FF8_0000_DEAD_BEEF)),
        ["double -0.0"] = Edge(-0.0),
        ["double epsilon"] = Edge(double.Epsilon),
        ["double max"] = Edge(double.MaxValue),
        ["double -infinity"] = Edge(double.NegativeInfinity),
        ["bool true"] = Edge(true),
        ["bool false"] = Edge(false),
        ["TimeSpan min"] = Edge(TimeSpan.MinValue),
        ["TimeSpan max"] = Edge(TimeSpan.MaxValue),
        ["Guid empty"] = Edge(Guid.Empty),
        ["Guid"] = Edge(new Guid("6f9619ff-8b86-d011-b42d-00cf4fc964ff")),
        ["decimal max"] = Edge(decimal.MaxValue),
        ["decimal min"] = Edge(decimal.MinValue),
        ["decimal smallest"] = Edge(0.0000000000000000000000000001m),
        ["decimal scale 0"] = Edge(1m),
        ["decimal scale 3"] = Edge(1.000m),
        ["decimal -0.0"] = Edge(new decimal(0, 0, 0, isNegative: true, scale: 1)),
        ["DateTimeOffset +05:30"] = Edge(new DateTimeOffset(2026, 5, 15, 12, 0, 0, new TimeSpan(5, 30, 0))),
        ["DateTimeOffset -11:00"] = Edge(new DateTimeOffset(2026, 5, 15, 12, 0, 0, TimeSpan.FromHours(-11))),
        ["DateTimeOffset min"] = Edge(DateTimeOffset.MinValue),
        ["DateTimeOffset max"] = Edge(DateTimeOffset.MaxValue),
        ["DateTime utc"] = Edge(new DateTime(2026, 5, 15, 12, 0, 0, DateTimeKind.Utc)),
        ["string"] = Edge("text"),
        ["string empty"] = Edge(""),
        ["string null"] = Edge<string?>(null),
        ["string lone surrogate"] = Edge("a\uD83D"),
        ["object null"] = Edge<object?>(null),
        ["reference"] = Edge(SharedReference),
        ["byte"] = Edge((byte)255),
        ["ulong max"] = Edge(ulong.MaxValue),
        ["float NaN"] = Edge(float.NaN),
        ["char"] = Edge('x'),
        ["enum"] = Edge(Color.Red),
        ["24-byte struct"] = Edge(new ThreeLongs(1, 2, 3)),
    };

    public static TheoryData<string> EdgeNames
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (var name in EdgeValues.Keys) data.Add(name);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(EdgeNames))]
    public async Task Compact_value_arrives_as_sent_and_as_on_the_sync_route(string name)
    {
        var edge = EdgeValues[name];

        foreach (var mode in LogPropertyCaptureModes)
        {
            var slots = new[] { edge.Slot(mode) };
            var expected = new ExactProperty(
                "X", ExactProperty.Describe(edge.Original), mode.Value, Format: null, IsSilent: false);

            var viaAsync = await ThroughAsync(new RecordingKernelSink(), slots);
            var viaLegacy = await ThroughAsync(new RecordingLegacySink(), slots);

            ExactProperty.From(viaAsync).Should().Equal([expected], "capture mode {0}", mode.Value);
            ExactProperty.From(viaLegacy).Should().Equal([expected], "capture mode {0}, legacy sink", mode.Value);
            ExactProperty.From(viaAsync).Should().Equal(ExactProperty.From(ThroughSync(slots)));
        }
    }

    // The compact slot stores a DateTime as ticks and reads it back as UTC, on
    // both routes. So this compares the two routes and makes no claim that the
    // original kind survives, because for Local and Unspecified it does not.
    [Theory]
    [InlineData(DateTimeKind.Utc)]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public async Task Compact_DateTime_reads_the_same_on_both_routes_for_each_kind(DateTimeKind kind)
    {
        foreach (var value in new[]
                 {
                     new DateTime(2026, 5, 15, 12, 0, 0, kind),
                     new DateTime(DateTime.MinValue.Ticks, kind),
                     new DateTime(DateTime.MaxValue.Ticks, kind),
                 })
        {
            var slots = new[] { LogPropertyCompact.From("X", value) };
            var viaAsync = await ThroughAsync(new RecordingKernelSink(), slots);

            ExactProperty.From(viaAsync).Should().Equal(ExactProperty.From(ThroughSync(slots)));
            viaAsync.Properties[0].Value.Should().BeOfType<DateTime>().Which.Ticks.Should().Be(value.Ticks);
        }
    }

    [Fact]
    public async Task Reference_value_arrives_as_the_same_instance()
    {
        var received = await ThroughAsync(
            new RecordingKernelSink(), [LogPropertyCompact.From("X", SharedReference)]);

        received.Properties[0].Value.Should().BeSameAs(SharedReference);
    }

    // LogEventBuffer offers name lookups that read either span. A sink that
    // filters or routes by property name uses these.
    [Fact]
    public async Task Property_lookups_by_name_work_on_the_buffer_the_drain_hands_over()
    {
        var sink = new LookupSink();
        await using (var async = new FastPathAsyncSink(sink))
        {
            SendCompact(async, [LogPropertyCompact.From("Count", 42), LogPropertyCompact.From("Tenant", "acme")]);
            (await async.DrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();
        }

        sink.Count.Should().Be(42);
        sink.TenantSpan.Should().Be("acme");
        sink.HasMissing.Should().BeFalse();
    }

    // ── Through the public builder ───────────────────────────────────────

    [Theory]
    [MemberData(nameof(TypedArgCalls.Names), MemberType = typeof(TypedArgCalls))]
    public async Task Builder_call_delivers_the_same_event_on_both_routes(string shape)
    {
        var call = TypedArgCalls.Get(shape);

        var viaSync = await ThroughBuilder(async: false, log => call.Send(log, 7));
        var viaAsync = await ThroughBuilder(async: true, log => call.Send(log, 7));

        viaAsync.Properties.Should().HaveCount(call.Arity);
        ExactProperty.From(viaAsync).Should().Equal(ExactProperty.From(viaSync));
        viaAsync.MessageTemplate.Should().Be(viaSync.MessageTemplate);
        viaAsync.Level.Should().Be(viaSync.Level);
        viaAsync.Category.Should().Be(viaSync.Category);
    }

    [Fact]
    public async Task Serilog_adapter_capture_operators_survive_the_queue()
    {
        static void Send(StructuredLogger log) =>
            new SerilogLoggerAdapter(log).Information("{X} {@Y} {$Z}", 1, 2.5, 3m);

        var viaAsync = await ThroughBuilder(async: true, Send);

        viaAsync.Properties.Select(static p => p.CaptureModeOrDefault).Should().Equal(
            LogPropertyCaptureMode.Default, LogPropertyCaptureMode.Destructure, LogPropertyCaptureMode.Stringify);
        ExactProperty.From(viaAsync).Should().Equal(
            ExactProperty.From(await ThroughBuilder(async: false, Send)));
    }

    // ── Event header ─────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Header_fields_arrive_unchanged(bool kernelInner)
    {
        var id = new LogEventId(1001, "Started");
        RecordingSinkBase inner = kernelInner ? new RecordingKernelSink() : new RecordingLegacySink();
        await using (var async = new FastPathAsyncSink((ILogger)inner))
        {
            var slots = new[] { LogPropertyCompact.From("X", 1) };
            var buffer = new LogEventBuffer(
                EventTime, KnownLogLevels.Error, new LogCategory("Billing"), "x {X}", "x 1",
                (ReadOnlySpan<LogPropertyCompact>)slots, id, genSource: "source-token");
            async.Log(in buffer);
            (await async.DrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();
        }

        var received = inner.Events.Should().ContainSingle().Subject;
        received.TimeUtc.Should().Be(EventTime);
        received.Level.Should().Be(KnownLogLevels.Error);
        received.Category.Should().Be(new LogCategory("Billing"));
        received.MessageTemplate.Should().Be("x {X}");
        received.Message.Should().Be("x 1");
        received.EventId.Should().Be(id);
        received.GenSource.Should().Be("source-token");
    }

    // ── Full LogProperty records ─────────────────────────────────────────

    // Format and visibility exist only on the full record. Three records cycle
    // through the axes so one event mixes them; 9 takes the overflow path.
    [Theory]
    [InlineData(3, true)]
    [InlineData(8, true)]
    [InlineData(9, true)]
    [InlineData(3, false)]
    [InlineData(8, false)]
    [InlineData(9, false)]
    public async Task Full_records_keep_format_visibility_and_capture_mode(int arity, bool kernelInner)
    {
        var records = Enumerable.Range(0, arity).Select(static i => (i % 3) switch
        {
            0 => new LogProperty("p" + i, i, LogPropertyCaptureMode.Destructure, "000"),
            1 => LogProperty.Silent("p" + i, i * 0.5, LogPropertyCaptureMode.Stringify),
            _ => new LogProperty("p" + i, "text" + i, Format: "l", Visibility: LogPropertyVisibility.Silent),
        }).ToArray();
        RecordingSinkBase inner = kernelInner ? new RecordingKernelSink() : new RecordingLegacySink();

        await using (var async = new FastPathAsyncSink((ILogger)inner))
        {
            var buffer = new LogEventBuffer(
                EventTime, KnownLogLevels.Information, LogCategory.App, "t", string.Empty,
                (ReadOnlySpan<LogProperty>)records);
            async.Log(in buffer);
            async.Log(buffer.ToLogEvent());
            (await async.DrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();
        }

        inner.Events.Should().HaveCount(2, "one from the buffer entry and one from the heap-event entry");
        foreach (var received in inner.Events)
            ExactProperty.From(received).Should().Equal(records.Select(ExactProperty.From));
    }

    // ── Lazy factories in a compact slot ─────────────────────────────────

    // Index 0 rides an inline slot; with 9 slots the event takes the overflow path.
    [Theory]
    [InlineData(1)]
    [InlineData(9)]
    public async Task Compact_lazy_factory_runs_once_on_the_producer_thread(int arity)
    {
        var calls = 0;
        var factoryThread = 0;
        var producerThread = 0;
        Func<object?> factory = () =>
        {
            calls++;
            factoryThread = Environment.CurrentManagedThreadId;
            return 42;
        };
        var slots = Ints(arity);
        slots[0] = LogPropertyCompact.From("p0", factory, LogPropertyCaptureMode.Destructure);

        var inner = new RecordingKernelSink();
        await using (var async = new FastPathAsyncSink(inner))
        {
            producerThread = Environment.CurrentManagedThreadId;
            SendCompact(async, slots);
            calls.Should().Be(1, "the factory must have run before Log returned");
            (await async.DrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();
        }

        var received = inner.Events.Should().ContainSingle().Subject;
        received.Properties[0].ResolvedValue.Should().Be(42);
        received.Properties[0].Value.Should().Be(42, "the sink gets the result, not the factory");
        received.Properties[0].CaptureModeOrDefault.Should().Be(LogPropertyCaptureMode.Destructure);
        calls.Should().Be(1, "reading the value in the sink must not run the factory again");
        factoryThread.Should().Be(producerThread);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(9)]
    public async Task Compact_lazy_factory_that_throws_leaves_the_fallback_text(int arity)
    {
        Func<object?> factory = static () => throw new InvalidOperationException("secret detail");
        var slots = Ints(arity);
        slots[0] = LogPropertyCompact.From("p0", factory);

        var received = await ThroughAsync(new RecordingKernelSink(), slots);

        received.Properties[0].Value.Should().BeOfType<string>()
            .Which.Should().Contain("Lazy property 'p0' threw InvalidOperationException")
            .And.NotContain("secret detail");
        received.Properties.Skip(1).Select(static p => p.Value)
            .Should().Equal(Enumerable.Range(1, arity - 1).Cast<object?>(), "the other slots are untouched");
    }

    // ── Property count and slot reuse ────────────────────────────────────

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(16)]
    [InlineData(40)]
    public async Task Every_property_arrives_in_order_at_each_count(int arity)
    {
        var expected = Enumerable.Range(0, arity).Select(static i => ("p" + i, (object?)i));

        var kernel = await ThroughAsync(new RecordingKernelSink(), Ints(arity));
        var legacy = await ThroughAsync(new RecordingLegacySink(), Ints(arity));

        kernel.Properties.Select(static p => (p.Name, p.Value)).Should().Equal(expected);
        legacy.Properties.Select(static p => (p.Name, p.Value)).Should().Equal(expected);
    }

    // Each event waits for the one before it, so a queue of one slot is used
    // over and over. A slot that keeps old contents would show them as extra
    // properties or as an old value under a new name.
    [Fact]
    public async Task A_small_event_after_a_large_one_shows_nothing_left_over()
    {
        var inner = new RecordingKernelSink();
        await using var async = new FastPathAsyncSink(inner, boundedCapacity: 1);

        var events = new List<LogPropertyCompact[]>();
        for (var round = 0; round < 25; round++)
        {
            events.Add(Ints(8));
            events.Add([LogPropertyCompact.From("s", "text"), LogPropertyCompact.From<string?>("n", null)]);
            events.Add(Ints(12));
            events.Add([]);
            events.Add([LogPropertyCompact.From("g", Guid.Empty)]);
        }

        for (var i = 0; i < events.Count; i++)
        {
            SendCompact(async, events[i]);
            var received = inner.WaitFor(i + 1)[i];
            ExactProperty.From(received).Should().Equal(
                events[i].Select(static s => ExactProperty.From(s.ToLogProperty())), "event {0}", i);
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static readonly LogPropertyCaptureMode[] LogPropertyCaptureModes =
        [LogPropertyCaptureMode.Default, LogPropertyCaptureMode.Destructure, LogPropertyCaptureMode.Stringify];

    private static LogPropertyCompact[] Ints(int count) =>
        Enumerable.Range(0, count).Select(static i => LogPropertyCompact.From("p" + i, i)).ToArray();

    private static void SendCompact(IKernelSink sink, LogPropertyCompact[] slots)
    {
        var buffer = new LogEventBuffer(
            EventTime, KnownLogLevels.Information, LogCategory.App,
            "t", string.Empty, (ReadOnlySpan<LogPropertyCompact>)slots);
        sink.Log(in buffer);
    }

    private static LogEvent ThroughSync(LogPropertyCompact[] slots)
    {
        var sink = new RecordingKernelSink();
        SendCompact(sink, slots);
        return sink.Events.Should().ContainSingle().Subject;
    }

    private static async Task<LogEvent> ThroughAsync<TSink>(TSink inner, LogPropertyCompact[] slots)
        where TSink : RecordingSinkBase, ILogger
    {
        await using var async = new FastPathAsyncSink(inner);
        SendCompact(async, slots);
        (await async.DrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();
        return inner.Events.Should().ContainSingle().Subject;
    }

    private static async Task<LogEvent> ThroughBuilder(bool async, Action<StructuredLogger> send)
    {
        var sink = new RecordingKernelSink();
        var builder = QuickLogBuilder.Create()
            .WithCustomSinkProvider(sink)
            .WithNullSink()
            .WithMinimumLevel("trace");
        if (async) builder = builder.WithFastAsyncSink();
        await using var pipeline = builder.BuildAndCommit();
        send(pipeline.Logger);
        return sink.WaitFor(1).Should().ContainSingle().Subject;
    }

    private sealed class LookupSink : ILogger, IKernelSink
    {
        public object? Count { get; private set; }
        public string? TenantSpan { get; private set; }
        public bool HasMissing { get; private set; } = true;

        public void Log(in LogEventBuffer buffer)
        {
            Count = buffer.GetProperty("Count");
            TenantSpan = buffer.TryGetStringSpan("Tenant", out var span) ? span.ToString() : null;
            HasMissing = buffer.HasProperty("Missing");
        }

        public void Log(LogEvent logEvent) => throw new InvalidOperationException("Expected the buffer.");
    }
}
