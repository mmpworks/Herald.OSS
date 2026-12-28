#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Enrichers;
using MMP.Herald.Events;
using MMP.Herald.Levels;
using MMP.Herald.OSS.Tests.TestSupport;
using MMP.Herald.Pipeline;
using MMP.Herald.Predicates;
using MMP.Herald.Quick;
using MMP.Herald.Serilog.Core;
using MMP.Herald.Serilog.Enrichers;
using MMP.Herald.Serilog.Events;
using MMP.Herald.Templating;
using MMP.Herald.Time;
using Xunit;
using LogEvent = MMP.Herald.Events.LogEvent;

namespace MMP.Herald.OSS.Tests.Events;

/// <summary>
/// The decorators that move an event to another thread (async, batching,
/// post-filtering) carry the LogEvent as the factory built it. So the factory
/// must resolve lazy factories and PiiSensitive values on the calling thread,
/// also when the pipeline has no enricher, no scope and no call context.
///
/// <para>
/// Each test logs as tenant-a, changes the ambient tenant, and then lets the
/// other thread run. The sink formats what it gets, as a real sink does, so a
/// second factory call or a late ToString is recorded with its thread and tenant.
/// </para>
/// </summary>
public sealed class ChainHandoffResolutionTests
{
    private const string CallerTenant = "tenant-a";
    private const string LaterTenant = "tenant-b";
    private const string CallerText = "card of " + CallerTenant;

    private static readonly AsyncLocal<string?> Tenant = new();

    // ── Through the public builder, default settings ─────────────────────

    private static readonly Dictionary<string, Func<QuickLogBuilder, QuickLogBuilder>> Handoffs = new()
    {
        ["async"] = static b => b.WithAsyncLogging(),
        ["async-deferred"] = static b => b.WithAsyncLogging(deferRendering: true),
        ["batching"] = static b => b.WithBatching(maxBatchSize: 100, maxBatchDelayMs: 50),
        ["post-filtering"] = static b => b.WithPostFiltering(
            new PredicateSpec.False(), new PredicateSpec.True(), new PredicateSpec.True(),
            maxBatchSize: 100, maxBatchDelayMs: 50),
    };

    public static TheoryData<string, bool> HandoffCases
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (var handoff in Handoffs.Keys)
                foreach (var withContext in new[] { false, true })
                    data.Add(handoff, withContext);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(HandoffCases))]
    public async Task A_tagged_object_becomes_text_once_on_the_caller_thread(string handoff, bool withContext)
    {
        var card = new Probe();

        var received = await LogThrough(handoff, withContext,
            new LogProperty("card", card, Visibility: LogPropertyVisibility.PiiSensitive));

        card.TextCalls.Should().Equal(OnCaller);
        received.Value.Should().Be(CallerText);
        received.Visibility.Should().Be(LogPropertyVisibility.PiiSensitive);
    }

    [Theory]
    [MemberData(nameof(HandoffCases))]
    public async Task A_tagged_factory_runs_once_on_the_caller_thread(string handoff, bool withContext)
    {
        var card = new Probe();

        var received = await LogThrough(handoff, withContext,
            LogProperty.Lazy("card", card.MakeSelf, visibility: LogPropertyVisibility.PiiSensitive));

        card.FactoryCalls.Should().Equal(OnCaller);
        card.TextCalls.Should().Equal(OnCaller);
        received.Value.Should().Be(CallerText);
    }

    [Theory]
    [MemberData(nameof(HandoffCases))]
    public async Task An_untagged_factory_runs_once_on_the_caller_thread(string handoff, bool withContext)
    {
        var card = new Probe();

        var received = await LogThrough(handoff, withContext, LogProperty.Lazy("card", card.MakeText));

        card.FactoryCalls.Should().Equal(OnCaller);
        received.Value.Should().Be(CallerText);
    }

    // ── An enricher that replaces a tagged property ──────────────────────

    // Each entry replaces "card" with a new value on the tagged property.
    private static readonly Dictionary<string, Func<Probe, ILogEnricher>> Replacers = new()
    {
        ["object"] = static card => new Replacer(card),
        ["lazy"] = static card => new Replacer((Func<object?>)card.MakeSelf),
        ["serilog"] = static card => new SerilogEnricherAdapter(new SerilogReplacer(card)),
    };

    public static TheoryData<string, string> ReplacerCases
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var handoff in Handoffs.Keys)
                foreach (var replacer in Replacers.Keys)
                    data.Add(handoff, replacer);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(ReplacerCases))]
    public async Task A_replaced_tagged_value_keeps_the_tag_and_is_text_from_the_caller(string handoff, string replacer)
    {
        var card = new Probe();

        var received = await LogThrough(handoff, withContext: false,
            new LogProperty("card", "first", Visibility: LogPropertyVisibility.PiiSensitive),
            Replacers[replacer](card));

        received.Visibility.Should().Be(LogPropertyVisibility.PiiSensitive);
        received.Value.Should().Be(CallerText);
        card.TextCalls.Should().Equal(OnCaller);
    }

    [Theory]
    [InlineData("object", false)]
    [InlineData("object", true)]
    [InlineData("lazy", false)]
    [InlineData("lazy", true)]
    [InlineData("serilog", false)]
    [InlineData("serilog", true)]
    public void Both_factories_resolve_a_replaced_tagged_value(string replacer, bool deferred)
    {
        Tenant.Value = CallerTenant;

        var e = Create("Paid with [{card}]",
            [new LogProperty("card", "first", Visibility: LogPropertyVisibility.PiiSensitive)],
            Replacers[replacer](new Probe()), deferred);

        e.Message.Should().Be(deferred ? "" : "Paid with []");
        e.Properties.Single().Should().Be(
            new LogProperty("card", CallerText, Visibility: LogPropertyVisibility.PiiSensitive));
    }

    // Both factories resolve before the enrichers, so an enricher that copies a
    // value to another place copies text and not the object.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_enricher_sees_resolved_values(bool deferred)
    {
        Tenant.Value = CallerTenant;
        var card = new Probe();
        Func<object?> factory = static () => 42;
        var spy = new Spy();

        Create("t", [new LogProperty("card", card, Visibility: LogPropertyVisibility.PiiSensitive),
            LogProperty.Lazy("n", factory)], spy, deferred);

        spy.Seen.Should().Equal(CallerText, 42);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_value_that_an_enricher_copies_is_text(bool deferred)
    {
        Tenant.Value = CallerTenant;
        var card = new Probe();

        var e = Create("t", [new LogProperty("card", card, Visibility: LogPropertyVisibility.PiiSensitive)],
            new Copier(), deferred);

        e.GetProperty("copy")!.Value.Value.Should().Be(CallerText);
        e.Context["copy"].Should().Be(CallerText);
        card.TextCalls.Should().Equal(OnCaller);
    }

    // Until 0.14.2 the outer property was untagged, so the tag of the LogProperty
    // inside it had no effect and the value showed.
    [Fact]
    public void A_LogProperty_passed_as_an_object_argument_keeps_its_tag()
    {
        var sink = new RecordingLegacySink();
        var pipeline = QuickLogBuilder.Create().WithBridge(sink).WithMinimumLevel("trace").BuildAndCommit();

        pipeline.Logger.Information(LogCategory.App, "Paid with {A} {B}",
            (object)new LogProperty("card", "4111", Visibility: LogPropertyVisibility.PiiSensitive), (object)1);

        var card = sink.Events.Single().Properties[0];
        card.Name.Should().Be("card");
        card.Visibility.Should().Be(LogPropertyVisibility.PiiSensitive);
        sink.Events.Single().Message.Should().NotContain("4111");
    }

    [Theory]
    [InlineData("Silent")]
    [InlineData(null)]
    public void A_replaced_value_keeps_any_other_visibility_and_stays_an_object(string? visibility)
    {
        var card = new Probe();
        var tag = visibility is null ? null : new LogPropertyVisibility(visibility);

        var e = Create("t", [new LogProperty("card", "first", Visibility: tag)], new Replacer(card));

        e.Properties.Single().Should().Be(new LogProperty("card", card, Visibility: tag));
    }

    // ── A hand-built event, with AllowExternalEventInjection ─────────────

    private static readonly Dictionary<string, Func<Probe, LogProperty>> InjectedValues = new()
    {
        ["tagged object"] = static card => new LogProperty("card", card, Visibility: LogPropertyVisibility.PiiSensitive),
        ["tagged lazy"] = static card =>
            LogProperty.Lazy("card", card.MakeSelf, visibility: LogPropertyVisibility.PiiSensitive),
        ["untagged lazy"] = static card => LogProperty.Lazy("card", card.MakeText),
    };

    public static TheoryData<string, string, bool> InjectionCases
    {
        get
        {
            var data = new TheoryData<string, string, bool>();
            foreach (var handoff in Handoffs.Keys)
                foreach (var value in InjectedValues.Keys)
                    foreach (var throughInterface in new[] { false, true })
                        data.Add(handoff, value, throughInterface);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(InjectionCases))]
    public async Task An_injected_event_is_resolved_on_the_caller_thread(
        string handoff, string value, bool throughInterface)
    {
        var card = new Probe();
        var property = InjectedValues[value](card);
        var injected = Injected(property);

        var received = await LogThrough(handoff, withContext: false, property, inject: logger =>
        {
            if (throughInterface) ((ILogger)logger).Log(injected);
            else logger.Log(injected);
        });

        received.Should().Be(property with { Value = CallerText });
        card.FactoryCalls.Should().Equal(value == "tagged object" ? [] : [OnCaller]);
        card.TextCalls.Should().Equal(value == "untagged lazy" ? [] : [OnCaller]);
        injected.Properties.Single().Should().Be(property, "the caller's event is never written");
    }

    // A bridge skips the consent check of the target, but not the resolver.
    public static TheoryData<string, string> BridgeCases
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var handoff in Handoffs.Keys)
                foreach (var value in InjectedValues.Keys)
                    data.Add(handoff, value);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(BridgeCases))]
    public async Task An_event_given_to_a_bridge_is_resolved_on_the_caller_thread(string handoff, string value)
    {
        var card = new Probe();
        var property = InjectedValues[value](card);
        var built = Injected(property);

        var received = await LogThrough(handoff, withContext: false, property,
            inject: hub => new PipelineBridge(hub).Log(built));

        received.Should().Be(property with { Value = CallerText });
        card.FactoryCalls.Should().Equal(value == "tagged object" ? [] : [OnCaller]);
        card.TextCalls.Should().Equal(value == "untagged lazy" ? [] : [OnCaller]);
        built.Properties.Single().Should().Be(property, "the caller's event is never written");
    }

    [Fact]
    public void A_bridged_event_that_needs_no_work_passes_as_the_same_instance()
    {
        var sink = new RecordingLegacySink();
        var hub = QuickLogBuilder.Create().WithBridge(sink).WithMinimumLevel("trace").BuildAndCommit();
        var built = Injected(new LogProperty("card", "4111", Visibility: LogPropertyVisibility.PiiSensitive));

        new PipelineBridge(hub.Logger).Log(built);

        sink.Events.Single().Should().BeSameAs(built);
    }

    [Fact]
    public void An_injected_event_that_needs_no_work_passes_as_the_same_instance()
    {
        var sink = new RecordingLegacySink();
        var pipeline = QuickLogBuilder.Create().WithBridge(sink).WithMinimumLevel("trace")
            .AllowExternalEventInjection().BuildAndCommit();
        var injected = Injected(new LogProperty("card", "4111", Visibility: LogPropertyVisibility.PiiSensitive));

        pipeline.Logger.Log(injected);

        sink.Events.Single().Should().BeSameAs(injected);
    }

    // ── Directly on the factory ──────────────────────────────────────────

    [Fact]
    public void The_message_and_the_property_hold_one_factory_result()
    {
        var calls = 0;

        var e = Create("n={n}", [LogProperty.Lazy("n", () => ++calls)]);

        calls.Should().Be(1);
        e.Message.Should().Be("n=1");
        e.Properties.Single().Value.Should().Be(1);
    }

    [Fact]
    public void The_callers_list_is_not_changed()
    {
        var card = new Probe();
        Func<object?> factory = card.MakeText;
        LogProperty[] properties =
        [
            new LogProperty("user", "Kaelen"),
            LogProperty.Lazy("lazy", factory),
            new LogProperty("card", card, Visibility: LogPropertyVisibility.PiiSensitive),
        ];

        var e = Create("t", properties);

        properties[1].Value.Should().BeSameAs(factory);
        properties[2].Value.Should().BeSameAs(card);
        e.Properties.Select(static p => p.Name).Should().Equal("user", "lazy", "card");
        e.Properties[1].Value.Should().BeOfType<string>();
        e.Properties[2].Value.Should().BeOfType<string>();
    }

    // The common event: the factory hands on the caller's array, with no copy.
    [Fact]
    public void Properties_that_need_no_work_are_not_copied()
    {
        LogProperty[] properties =
            [new LogProperty("user", "Kaelen"), LogProperty.Silent("trace", new Version(1, 2))];

        Create("t", properties).Properties.Should().BeSameAs(properties);
    }

    // A string cannot run code later, so a tagged string or null needs no copy.
    // The Silent row is the control: it renders the same message and is never copied.
    [Theory]
    [InlineData("4111")]
    [InlineData(null)]
    public void A_tagged_string_or_null_adds_no_allocation(string? value)
    {
        LogProperty[] tagged =
            [new LogProperty("user", "Kaelen"), new LogProperty("card", value, Visibility: LogPropertyVisibility.PiiSensitive)];
        LogProperty[] control = [tagged[0], LogProperty.Silent("card", value)];

        Create("t {card}", tagged).Properties.Should().BeSameAs(tagged);
        BytesPerEvent(tagged).Should().Be(BytesPerEvent(control));
    }

    [Fact]
    public void A_tagged_factory_that_returns_a_string_still_runs_on_the_caller()
    {
        var text = new string('4', 16);
        var calls = 0;

        var e = Create("t {card}", [LogProperty.Lazy(
            "card", () => { calls++; return text; }, visibility: LogPropertyVisibility.PiiSensitive)]);

        calls.Should().Be(1);
        e.Properties.Single().Value.Should().BeSameAs(text);
    }

    [Fact]
    public void A_factory_that_throws_gives_fallback_text_after_one_call()
    {
        var calls = 0;

        var e = Create("n={n}", [LogProperty.Lazy("n", () => { calls++; throw new FormatException("4111"); })]);

        calls.Should().Be(1);
        e.Properties.Single().Value.Should().Be("[Lazy property 'n' threw FormatException]");
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static (int Thread, string? Tenant) OnCaller => (Environment.CurrentManagedThreadId, CallerTenant);

    private static LogEvent Injected(LogProperty property) => new(
        DateTimeOffset.UnixEpoch, KnownLogLevels.Information, LogCategory.App,
        "Paid with {card}", "Paid", [property], LogEvent.EmptyContext);

    // The lowest of several rounds, so a pool that grows once does not count.
    private static long BytesPerEvent(LogProperty[] properties)
    {
        const int events = 200;
        var factory = new LogEventFactory(
            new SystemDateTimeProvider(), new MessageTemplateParser(),
            new AsyncLocalLogScopeProvider(), new NullLogEnricher());
        var lowest = long.MaxValue;
        for (var round = 0; round < 10; round++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < events; i++)
                factory.Create(KnownLogLevels.Information, LogCategory.App, "t {card}", properties);
            lowest = Math.Min(lowest, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return lowest / events;
    }

    private static LogEvent Create(
        string template, LogProperty[] properties, ILogEnricher? enricher = null, bool deferred = false)
    {
        var time = new SystemDateTimeProvider();
        var scope = new AsyncLocalLogScopeProvider();
        enricher ??= new NullLogEnricher();
        ILogEventFactory factory = deferred
            ? new DeferredLogEventFactory(time, scope, enricher)
            : new LogEventFactory(time, new MessageTemplateParser(), scope, enricher);
        return factory.Create(KnownLogLevels.Information, LogCategory.App, template, properties);
    }

    // Completes synchronously, so the assertions stay on the thread that logged.
    // The pipeline is disposed after the event arrived, without a wait for it.
    private static ValueTask<LogProperty> LogThrough(
        string handoff, bool withContext, LogProperty property, ILogEnricher? enricher = null,
        Action<StructuredLogger>? inject = null)
    {
        var sink = new GatedSink();
        var builder = QuickLogBuilder.Create().WithBridge(sink).WithMinimumLevel("trace");
        if (enricher is not null) builder = builder.WithEnrichers(enricher);
        if (inject is not null) builder = builder.AllowExternalEventInjection();
        inject ??= logger => logger.Information(LogCategory.App, "Paid with {card}",
            context: withContext ? new Dictionary<string, object?> { ["request"] = "r-1" } : null,
            properties: [property]);
        var pipeline = Handoffs[handoff](builder).BuildAndCommit();
        try
        {
            Tenant.Value = CallerTenant;
            inject(pipeline.Logger);
            Tenant.Value = LaterTenant;
            sink.Release();

            var received = sink.WaitFor(1)[0].Properties.Single();
            sink.Thread.Should().NotBe(Environment.CurrentManagedThreadId,
                "the test means nothing unless the sink ran on another thread");
            return ValueTask.FromResult(received);
        }
        finally
        {
            sink.Release();
            _ = pipeline.DisposeAsync().AsTask();
        }
    }

    private sealed class Replacer(object? value) : ILogEnricher
    {
        public void Enrich(LogEventEnrichmentContext context) => context.UpsertProperty("card", value);
    }

    private sealed class Spy : ILogEnricher
    {
        public object?[] Seen { get; private set; } = [];

        public void Enrich(LogEventEnrichmentContext context) =>
            Seen = context.Properties.Select(static p => p.Value).ToArray();
    }

    private sealed class Copier : ILogEnricher
    {
        public void Enrich(LogEventEnrichmentContext context)
        {
            var value = context.Properties[0].Value;
            context.AddProperty("copy", value);
            context.SetContextValue("copy", value);
        }
    }

    private sealed class SerilogReplacer(object? value) : ILogEventEnricher
    {
        public void Enrich(MMP.Herald.Serilog.Events.LogEvent logEvent, ILogEventPropertyFactory propertyFactory) =>
            logEvent.AddOrUpdateProperty(new LogEventProperty("card", new ScalarValue(value)));
    }

    // Records the thread and the tenant of each factory call and each ToString.
    private sealed class Probe
    {
        private readonly ConcurrentQueue<(int, string?)> _factoryCalls = new();
        private readonly ConcurrentQueue<(int, string?)> _textCalls = new();

        public IEnumerable<(int, string?)> FactoryCalls => _factoryCalls;
        public IEnumerable<(int, string?)> TextCalls => _textCalls;

        public object? MakeSelf()
        {
            _factoryCalls.Enqueue(Here);
            return this;
        }

        public object? MakeText()
        {
            _factoryCalls.Enqueue(Here);
            return "card of " + Tenant.Value;
        }

        public override string ToString()
        {
            _textCalls.Enqueue(Here);
            return "card of " + Tenant.Value;
        }

        private static (int, string?) Here => (Environment.CurrentManagedThreadId, Tenant.Value);
    }

    private sealed class GatedSink : RecordingSinkBase, ILogger
    {
        private readonly ManualResetEventSlim _released = new(false);

        public int Thread { get; private set; }

        public void Release() => _released.Set();

        public void Log(LogEvent logEvent)
        {
            _released.Wait(TimeSpan.FromSeconds(30));
            Thread = Environment.CurrentManagedThreadId;
            foreach (var property in logEvent.Properties) _ = property.ResolvedValue?.ToString();
            Add(logEvent);
        }
    }
}
