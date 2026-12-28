#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Configuration.Runtime;
using MMP.Herald.Events;
using MMP.Herald.Levels;
using MMP.Herald.Output.Rendering;
using MMP.Herald.OSS.Tests.TestSupport;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Quick;
using MMP.Herald.Routing;
using MMP.Herald.Services;
using MMP.Herald.Templating;
using Xunit;

namespace MMP.Herald.OSS.Tests.Pipeline.Kernel;

/// <summary>
/// The PiiSensitive promise on the async sink route: the value becomes text on
/// the thread that called the logger, while the caller's ambient state is still
/// in effect. The value used here reads an AsyncLocal in its ToString, as a value
/// that reads the current tenant or HttpContext does.
///
/// <para>
/// Each test holds the drain still, logs as tenant-a, changes the ambient tenant
/// to tenant-b, and only then lets the drain run. The sink formats what it
/// receives, as a real formatter does. A ToString that runs on the drain is
/// therefore recorded, with the thread and the tenant it saw.
/// </para>
/// </summary>
public sealed class PiiSensitiveAsyncHandoffTests
{
    private const string CallerTenant = "tenant-a";
    private const string LaterTenant = "tenant-b";
    private const string CallerText = "card of " + CallerTenant;

    private static readonly AsyncLocal<string?> Tenant = new();

    // ── Through the public builder ───────────────────────────────────────

    public static TheoryData<string, bool, bool> BuilderCases
    {
        get
        {
            var data = new TheoryData<string, bool, bool>();
            foreach (var overload in BuilderCalls.Keys)
                foreach (var kernelInner in new[] { true, false })
                    foreach (var lazy in new[] { true, false })
                        data.Add(overload, kernelInner, lazy);
            return data;
        }
    }

    private static readonly Dictionary<string, Action<QuickLogResult, LogProperty>> BuilderCalls = new()
    {
        ["list"] = static (p, card) => p.Logger.Information(LogCategory.App, "Paid with {card}", properties: [card]),
#if NET9_0_OR_GREATER
        ["span"] = static (p, card) => p.Logger.Information(LogCategory.App, "Paid with {card}", card),
#endif
    };

    [Theory]
    [MemberData(nameof(BuilderCases))]
    public async Task Public_logger_call_turns_the_value_into_text_on_the_caller_thread(
        string overload, bool kernelInner, bool lazy)
    {
        using var sink = GatedSink.Create(kernelInner);
        await using var legacyWrapper = kernelInner ? null : new FastPathAsyncSink(sink);
        await using var pipeline = BuildAsyncPipeline(sink, legacyWrapper);
        var card = new TenantCard();

        Tenant.Value = CallerTenant;
        BuilderCalls[overload](pipeline, Pii(card, lazy));
        Tenant.Value = LaterTenant;
        sink.Release();

        AssertTextWasMadeByTheCaller(card, sink);
    }

    // ── Directly on the sink, both entries ───────────────────────────────

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, false, false)]
    public async Task Both_sink_entries_turn_the_value_into_text_on_the_caller_thread(
        bool bufferEntry, bool kernelInner, bool lazy)
    {
        using var sink = GatedSink.Create(kernelInner);
        await using var async = new FastPathAsyncSink(sink);
        var card = new TenantCard();

        Tenant.Value = CallerTenant;
        Send(async, bufferEntry, Pii(card, lazy));
        Tenant.Value = LaterTenant;
        sink.Release();

        AssertTextWasMadeByTheCaller(card, sink);
    }

    // 9 and 17 pass the sizes at which the envelope grows its arrays.
    [Theory]
    [InlineData(true, 9)]
    [InlineData(true, 17)]
    [InlineData(false, 9)]
    [InlineData(false, 17)]
    public async Task The_last_property_of_a_wide_event_is_text_too(bool bufferEntry, int count)
    {
        using var sink = GatedSink.Create(kernelInner: true);
        await using var async = new FastPathAsyncSink(sink);
        var card = new TenantCard();
        var properties = Enumerable.Range(0, count - 1).Select(static i => new LogProperty("p" + i, i))
            .Append(Pii(card)).ToArray();

        Tenant.Value = CallerTenant;
        Send(async, bufferEntry, properties);
        Tenant.Value = LaterTenant;
        sink.Release();

        sink.WaitFor(1)[0].Properties.Should().HaveCount(count);
        AssertTextWasMadeByTheCaller(card, sink);
    }

    // The renderer adds a second property for a hole such as {@card}. When the
    // event reaches the sink already rendered, that copy crosses the queue too.
    [Theory]
    [InlineData("{@card}")]
    [InlineData("{$card}")]
    [InlineData("{card:N2}")]
    public async Task The_copy_that_the_renderer_adds_for_a_hole_is_text_too(string hole)
    {
        using var sink = GatedSink.Create(kernelInner: true);
        await using var async = new FastPathAsyncSink(sink);
        var card = new TenantCard();
        var rendered = new MessageTemplateParser().Render("Paid with " + hole, [Pii(card)]);

        Tenant.Value = CallerTenant;
        Send(async, false, rendered.Properties.ToArray());
        Tenant.Value = LaterTenant;
        sink.Release();

        var received = sink.WaitFor(1)[0].Properties;
        received.Should().HaveCount(2).And.OnlyContain(static p => Equals(p.Value, CallerText));
        var caller = (Environment.CurrentManagedThreadId, CallerTenant);
        card.Calls.Should().Equal(caller, caller);
    }

    // LogPropertyVisibility is an open record, so an equal instance is the same tag.
    [Fact]
    public async Task An_equal_visibility_instance_is_honoured()
    {
        using var sink = GatedSink.Create(kernelInner: true);
        await using var async = new FastPathAsyncSink(sink);
        var card = new TenantCard();

        Tenant.Value = CallerTenant;
        Send(async, true, new LogProperty("card", card, Visibility: new LogPropertyVisibility("PiiSensitive")));
        Tenant.Value = LaterTenant;
        sink.Release();

        AssertTextWasMadeByTheCaller(card, sink);
    }

    [Fact]
    public async Task Capture_mode_format_and_visibility_survive()
    {
        using var sink = GatedSink.Create(kernelInner: true);
        await using var async = new FastPathAsyncSink(sink);

        Send(async, true, new LogProperty(
            "card", new TenantCard(), LogPropertyCaptureMode.Stringify, "l", LogPropertyVisibility.PiiSensitive));
        sink.Release();

        var received = ReceivedCard(sink);
        received.Value.Should().BeOfType<string>();
        received.CaptureMode.Should().Be(LogPropertyCaptureMode.Stringify);
        received.Format.Should().Be("l");
        received.Visibility.Should().Be(LogPropertyVisibility.PiiSensitive);
    }

    // ── A value that throws ──────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_ToString_that_throws_gives_fallback_text_and_the_call_returns(bool bufferEntry)
    {
        using var sink = GatedSink.Create(kernelInner: true);
        await using var async = new FastPathAsyncSink(sink);

        var thrown = Record.Exception(() => Send(async, bufferEntry, Pii(new ThrowingCard())));
        sink.Release();

        thrown.Should().BeNull();
        ReceivedCard(sink).Value.Should().Be("[Property 'card' ToString threw FormatException]");
    }

    // ── What must not change ─────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_null_value_stays_null(bool lazy)
    {
        using var sink = GatedSink.Create(kernelInner: true);
        await using var async = new FastPathAsyncSink(sink);

        Send(async, true, Pii(null, lazy));
        sink.Release();

        ReceivedCard(sink).Value.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_string_value_stays_the_same_instance(bool lazy)
    {
        using var sink = GatedSink.Create(kernelInner: true);
        await using var async = new FastPathAsyncSink(sink);
        var text = new string('4', 16);

        Send(async, true, Pii(text, lazy));
        sink.Release();

        ReceivedCard(sink).Value.Should().BeSameAs(text);
    }

    [Fact]
    public async Task Untagged_and_silent_objects_cross_as_objects()
    {
        using var sink = GatedSink.Create(kernelInner: true, format: false);
        await using var async = new FastPathAsyncSink(sink);
        var untagged = new TenantCard();
        var silent = new TenantCard();

        Send(async, true, new LogProperty("untagged", untagged), LogProperty.Silent("silent", silent));
        sink.Release();

        var received = sink.WaitFor(1)[0].Properties;
        received[0].Value.Should().BeSameAs(untagged);
        received[1].Value.Should().BeSameAs(silent);
        untagged.Calls.Should().BeEmpty();
        silent.Calls.Should().BeEmpty();
    }

    // Full records: untagged, silent, and a tagged string. None needs new text,
    // so none may allocate.
    [Fact]
    public async Task Records_that_need_no_new_text_allocate_nothing()
    {
        using var sink = new ParkableSink();
        await using var async = new FastPathAsyncSink(sink, AsyncHandoffProbe.QueueCapacity);
        LogProperty[] properties =
        [
            new LogProperty("untagged", new TenantCard()),
            LogProperty.Silent("silent", new TenantCard()),
            Pii("4111"),
            Pii(null),
        ];

        var reading = AsyncHandoffProbe.Measure(sink, _ => Send(async, true, properties));

        reading.PropertiesPerEvent.Should().Be(properties.Length);
        reading.TotalBytesPerEvent.Should().Be(0);
    }

    // ── A full queue ─────────────────────────────────────────────────────

    // The text is made before the queue refuses the event, so a dropped event
    // still costs the caller one ToString.
    [Fact]
    public async Task A_dropped_event_runs_ToString_on_the_caller_and_does_not_throw()
    {
        using var sink = GatedSink.Create(kernelInner: true);
        await using var async = new FastPathAsyncSink(sink, boundedCapacity: 1);
        Send(async, true, new LogProperty("card", "first"));
        sink.WaitUntilHeld();
        Send(async, true, new LogProperty("card", "second"));
        var card = new TenantCard();

        Tenant.Value = CallerTenant;
        var thrown = Record.Exception(() => Send(async, true, Pii(card)));
        // Before the assertions: a failed one must not leave the drain held.
        sink.Release();

        thrown.Should().BeNull();
        async.DroppedCount.Should().Be(1);
        card.Calls.Should().Equal((Environment.CurrentManagedThreadId, CallerTenant));
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static LogProperty Pii(object? value, bool lazy = false) => lazy
        ? LogProperty.Lazy("card", () => value, visibility: LogPropertyVisibility.PiiSensitive)
        : new LogProperty("card", value, Visibility: LogPropertyVisibility.PiiSensitive);

    private static void AssertTextWasMadeByTheCaller(TenantCard card, GatedSink sink)
    {
        var caller = Environment.CurrentManagedThreadId;
        var received = ReceivedCard(sink);

        sink.DrainThread.Should().NotBe(caller, "the test means nothing unless the sink ran on another thread");
        card.Calls.Should().Equal((caller, CallerTenant));
        received.Value.Should().Be(CallerText);
    }

    private static LogProperty ReceivedCard(GatedSink sink) =>
        sink.WaitFor(1)[0].Properties.Single(static p => p.Name == "card");

    private static void Send(FastPathAsyncSink sink, bool bufferEntry, params LogProperty[] properties)
    {
        if (bufferEntry)
        {
            var buffer = new LogEventBuffer(
                DateTimeOffset.UnixEpoch, KnownLogLevels.Information, LogCategory.App,
                "Paid with {card}", string.Empty, (ReadOnlySpan<LogProperty>)properties);
            sink.Log(in buffer);
            return;
        }

        sink.Log(new LogEvent(
            DateTimeOffset.UnixEpoch, KnownLogLevels.Information, LogCategory.App,
            "Paid with {card}", string.Empty, properties, LogEvent.EmptyContext));
    }

    // WithFastAsyncSink has no effect when a sink lacks the kernel interface: that
    // pipeline stays synchronous. A caller who wants such a sink behind the queue
    // wraps it by hand, so the legacy case does the same.
    private static QuickLogResult BuildAsyncPipeline(GatedSink sink, FastPathAsyncSink? legacyWrapper)
    {
        var builder = QuickLogBuilder.Create()
            .WithCustomSinkProvider(new SinkProvider(legacyWrapper ?? (ILogger)sink))
            .WithNullSink()
            .WithMinimumLevel("trace");
        return (legacyWrapper is null ? builder.WithFastAsyncSink(16) : builder).BuildAndCommit();
    }

    // Records where each ToString ran and which tenant it saw.
    private sealed class TenantCard
    {
        private readonly ConcurrentQueue<(int Thread, string? Tenant)> _calls = new();

        public IEnumerable<(int Thread, string? Tenant)> Calls => _calls;

        public override string ToString()
        {
            _calls.Enqueue((Environment.CurrentManagedThreadId, Tenant.Value));
            return "card of " + (Tenant.Value ?? "nobody");
        }
    }

    private sealed class ThrowingCard
    {
        public override string ToString() => throw new FormatException("4111-1111");
    }

    private sealed class SinkProvider(ILogger sink) : ILogSinkProvider
    {
        public string SinkKind => KnownSinkKinds.Null;

        public ILogger CreateSink(
            LoggingRuntimeSinkDefinition definition,
            ILogLevelRegistry levelRegistry,
            ILogOutputTransformerRegistry transformerRegistry) => sink;
    }

    // Holds the drain until Release, then formats each value as a real sink does.
    private abstract class GatedSink(bool format) : RecordingSinkBase, ILogger, IDisposable
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

        private readonly ManualResetEventSlim _held = new(false);
        private readonly ManualResetEventSlim _released = new(false);

        public int DrainThread { get; private set; }

        public static GatedSink Create(bool kernelInner, bool format = true) =>
            kernelInner ? new Kernel(format) : new Legacy(format);

        public void Release() => _released.Set();

        public void WaitUntilHeld() => _held.Wait(Timeout).Should().BeTrue("the drain must reach the sink");

        public abstract void Log(LogEvent logEvent);

        // Not disposed: a drain that is still in Receive would fail on the event.
        public void Dispose() => _released.Set();

        protected void Receive(LogEvent logEvent)
        {
            _held.Set();
            _released.Wait(Timeout);
            DrainThread = Environment.CurrentManagedThreadId;
            if (format)
                foreach (var property in logEvent.Properties) Format(property);
            Add(logEvent);
        }

        private static void Format(LogProperty property)
        {
            try { _ = property.ResolvedValue?.ToString(); }
            catch (FormatException) { /* the assertion reads the value */ }
        }

        private sealed class Kernel(bool format) : GatedSink(format), IKernelSink
        {
            public void Log(in LogEventBuffer buffer) => Receive(buffer.ToLogEvent());

            public override void Log(LogEvent logEvent) =>
                throw new InvalidOperationException("A kernel sink must get the buffer, not a heap event.");
        }

        private sealed class Legacy(bool format) : GatedSink(format)
        {
            public override void Log(LogEvent logEvent) => Receive(logEvent);
        }
    }
}
