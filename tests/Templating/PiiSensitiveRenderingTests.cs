#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Addons.ManagementApi;
using MMP.Herald.Configuration.Runtime;
using MMP.Herald.Events;
using MMP.Herald.Formatting;
using MMP.Herald.Levels;
using MMP.Herald.OSS.Tests.TestSupport;
using MMP.Herald.Output.Rendering;
using MMP.Herald.Output.Rendering.Themes;
using MMP.Herald.Output.Rich;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Quick;
using MMP.Herald.Routing;
using MMP.Herald.Services;
using MMP.Herald.Templating;
using Xunit;

namespace MMP.Herald.OSS.Tests.Templating;

/// <summary>
/// "Treated as Silent for rendering": a PiiSensitive value stays out of the
/// message text and stays in structured output. Each test runs once with Silent
/// and once with PiiSensitive and expects one result, so the Silent row shows
/// what the contract is.
/// </summary>
public sealed class PiiSensitiveRenderingTests
{
    private const string Secret = "4111-1111";
    private const string Template = "Paid with [{card}] by {user}";
    private const string Rendered = "Paid with [] by Kaelen";

    public static TheoryData<string> Hidden => new() { "Silent", "PiiSensitive" };

    [Theory]
    [MemberData(nameof(Hidden))]
    public void Message_renderer_leaves_the_value_out_and_keeps_the_property(string visibility)
    {
        var rendered = new MessageTemplateParser().Render(Template, Properties(visibility));

        rendered.Message.Should().Be(Rendered);
        rendered.Properties.Should().Contain(p => p.Name == "card" && Equals(p.Value, Secret));
    }

    [Theory]
    [MemberData(nameof(Hidden))]
    public void Console_transformer_leaves_the_value_out(string visibility)
    {
        var transformer = new ConsoleOutputTransformer(new NoBaseTransformer(), new NoStyleTheme());

        var text = transformer.Transform(new LogRenderContext(
            Event(visibility), default!, LogLevelRegistry.CreateDefault())).ToPlainText();

        text.Should().EndWith(" - " + Rendered);
    }

    [Theory]
    [MemberData(nameof(Hidden))]
    public void Live_log_entry_leaves_the_value_out(string visibility)
    {
        var entry = LiveLogEntry.FromLogEvent(1, Event(visibility));

        entry.PropertyNames.Should().Equal("user");
        entry.PropertyValues.Keys.Should().Equal("user");
        entry.Fragments.Should().NotContain(f => f.Text.Contains(Secret) || f.Text == "card");
    }

    // Structured output is where Silent still shows, so PiiSensitive does too.
    [Theory]
    [MemberData(nameof(Hidden))]
    public void Json_output_keeps_the_value(string visibility)
    {
        new JsonFormatter(LogLevelRegistry.CreateDefault()).Format(Event(visibility))
            .Should().Contain(Rendered).And.Contain(Secret);
    }

    // ── The {Properties} token of an output template ─────────────────────

    // Position 0, 1 and 2 pin that no separator is left behind.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Properties_token_leaves_out_a_PiiSensitive_value(int position)
    {
        PropertiesText(LogPropertyVisibility.PiiSensitive, position).Should().Be("[a=1, b=2]");
    }

    [Fact]
    public void Properties_token_is_empty_when_every_value_is_PiiSensitive()
    {
        var properties = new[] { new LogProperty("card", Secret, Visibility: LogPropertyVisibility.PiiSensitive) };

        PropertiesText(properties).Should().Be("[]");
    }

    // This token shows a Silent value. That is today's behaviour, kept as it is.
    [Fact]
    public void Properties_token_still_shows_a_Silent_value()
    {
        PropertiesText(LogPropertyVisibility.Silent, 1).Should().Be("[a=1, card=" + Secret + ", b=2]");
    }

    private static string PropertiesText(LogPropertyVisibility visibility, int position)
    {
        var properties = new List<LogProperty> { new("a", 1), new("b", 2) };
        properties.Insert(position, new LogProperty("card", Secret, Visibility: visibility));
        return PropertiesText(properties);
    }

    private static string PropertiesText(IReadOnlyList<LogProperty> properties) =>
        new OutputTemplateFormatter(LogLevelRegistry.CreateDefault(), "[{Properties}]").Format(new LogEvent(
            DateTimeOffset.UnixEpoch, KnownLogLevels.Information, LogCategory.App,
            "t", "t", properties, LogEvent.EmptyContext));

    // ── A hole that changes the capture mode or the format ───────────────

    // The renderer adds a second property for such a hole. That copy is the one
    // the console and the live view find, so it must carry the tag as well.
    private static readonly string[] Holes = ["{@card}", "{$card}", "{card:N2}"];

    public static TheoryData<string, string> HiddenHoles
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var visibility in new[] { "Silent", "PiiSensitive" })
                foreach (var hole in Holes)
                    data.Add(visibility, hole);
            return data;
        }
    }

    public static TheoryData<string, string, string> HiddenHolesByRoute
    {
        get
        {
            var data = new TheoryData<string, string, string>();
            foreach (var visibility in new[] { "Silent", "PiiSensitive" })
                foreach (var hole in Holes)
                    foreach (var route in new[] { "kernel", "chain", "async" })
                        data.Add(visibility, hole, route);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(HiddenHoles))]
    public void The_copy_for_a_hole_keeps_the_tag_and_the_value(string visibility, string hole)
    {
        var card = Event(visibility, hole).Properties.Where(static p => p.Name == "card").ToArray();

        card.Should().HaveCount(2);
        card.Should().OnlyContain(p => p.Visibility == new LogPropertyVisibility(visibility));
        card.Should().OnlyContain(static p => Equals(p.Value, Secret));
    }

    [Theory]
    [MemberData(nameof(HiddenHoles))]
    public void Console_transformer_leaves_the_value_out_for_a_hole(string visibility, string hole)
    {
        ConsoleText(Event(visibility, hole)).Should().EndWith(" - " + Rendered);
    }

    [Theory]
    [MemberData(nameof(HiddenHoles))]
    public void Live_log_entry_leaves_the_value_out_for_a_hole(string visibility, string hole)
    {
        var entry = LiveLogEntry.FromLogEvent(1, Event(visibility, hole));

        entry.PropertyNames.Should().Equal("user");
        entry.PropertyValues.Keys.Should().Equal("user");
        entry.Fragments.Should().NotContain(f => f.Text.Contains(Secret) || f.Text == "card");
    }

    [Theory]
    [MemberData(nameof(HiddenHoles))]
    public void Json_output_keeps_the_value_for_a_hole(string visibility, string hole)
    {
        new JsonFormatter(LogLevelRegistry.CreateDefault()).Format(Event(visibility, hole))
            .Should().Contain(Rendered).And.Contain(Secret);
    }

    [Theory]
    [MemberData(nameof(HiddenHolesByRoute))]
    public Task Public_logger_call_shows_the_value_in_no_text_output_for_a_hole(
        string visibility, string hole, string route) => AssertNoTextOutputShowsTheValue(visibility, route, hole);

    [Theory]
    [InlineData("{@card}")]
    [InlineData("{$card}")]
    [InlineData("{card:N2}")]
    public void An_untagged_value_still_shows_for_a_hole(string hole)
    {
        var e = Event(null, hole);

        e.Message.Should().Be("Paid with [" + Secret + "] by Kaelen");
        e.Properties.Should().OnlyContain(static p => p.Visibility == null);
        ConsoleText(e).Should().EndWith(" - " + e.Message);
        LiveLogEntry.FromLogEvent(1, e).PropertyNames.Should().Equal("card", "user", "card");
    }

    // ── Through the public logger ────────────────────────────────────────

    // "chain" passes a context, which the kernel path does not carry.
    [Theory]
    [InlineData("Silent", "kernel")]
    [InlineData("Silent", "chain")]
    [InlineData("Silent", "async")]
    [InlineData("PiiSensitive", "kernel")]
    [InlineData("PiiSensitive", "chain")]
    [InlineData("PiiSensitive", "async")]
    public Task Public_logger_call_shows_the_value_in_no_text_output(string visibility, string route) =>
        AssertNoTextOutputShowsTheValue(visibility, route, "{card}");

    private static async Task AssertNoTextOutputShowsTheValue(string visibility, string route, string hole)
    {
        var caller = Environment.CurrentManagedThreadId;
        var console = new CapturingWriter();
        using var live = new LiveLogCapture();
        // A capture also records what filters reject anywhere in the process, and
        // GetRecent returns the last 200 entries, so parallel tests could push this
        // event out. Dispose ends that subscription; Log still records.
        live.Dispose();
        var structured = new LiveAndStructuredSink(live);
        var builder = QuickLogBuilder.Create()
            .WithConsoleSink(console)
            .WithCustomSinkProvider(structured)
            .WithNullSink()
            .WithMinimumLevel("trace");
        if (route == "async") builder = builder.WithFastAsyncSink(16);

        // Dispose drains the queue, so every sink has the event after this block.
        await using (var pipeline = builder.BuildAndCommit())
        {
            pipeline.Logger.Information(LogCategory.App, TemplateWith(hole),
                context: route == "chain" ? new Dictionary<string, object?> { ["request"] = "r-1" } : null,
                properties: Properties(visibility));
            structured.WaitFor(1);
        }

        (console.Thread != caller).Should().Be(route == "async", "the row must take the route it names");
        console.Text.Should().Contain(Rendered).And.NotContain(Secret);
        var entry = live.GetRecent().Single(e => e.Fragments.Any(f => f.Text.Contains("Paid with")));
        entry.Fragments.Should().Contain(f => f.Text == Rendered);
        entry.Fragments.Should().NotContain(f => f.Text.Contains(Secret));
        entry.PropertyValues.Values.Should().NotContain(Secret);
        structured.Events.Single().Properties.Should().Contain(p => p.Name == "card" && Equals(p.Value, Secret));
    }

    private static string TemplateWith(string hole) => Template.Replace("{card}", hole);

    private static string ConsoleText(LogEvent e) =>
        new ConsoleOutputTransformer(new NoBaseTransformer(), new NoStyleTheme())
            .Transform(new LogRenderContext(e, default!, LogLevelRegistry.CreateDefault())).ToPlainText();

    private static LogProperty[] Properties(string? visibility) =>
    [
        new LogProperty("card", Secret, Visibility: visibility is null ? null : new LogPropertyVisibility(visibility)),
        new LogProperty("user", "Kaelen"),
    ];

    // Message comes from the renderer, as in a real event.
    private static LogEvent Event(string? visibility, string hole = "{card}")
    {
        var template = TemplateWith(hole);
        var rendered = new MessageTemplateParser().Render(template, Properties(visibility));
        return new LogEvent(
            DateTimeOffset.UnixEpoch, KnownLogLevels.Information, LogCategory.App,
            template, rendered.Message, rendered.Properties, LogEvent.EmptyContext);
    }

    // One kernel sink that feeds the live capture and keeps the structured event.
    // LiveLogCapture as a bridge would keep the pipeline off the kernel route.
    private sealed class LiveAndStructuredSink(LiveLogCapture live)
        : RecordingSinkBase, ILogger, IKernelSink, ILogSinkProvider
    {
        public string SinkKind => KnownSinkKinds.Null;

        public ILogger CreateSink(
            LoggingRuntimeSinkDefinition definition,
            ILogLevelRegistry levelRegistry,
            ILogOutputTransformerRegistry transformerRegistry) => this;

        public void Log(LogEvent logEvent)
        {
            live.Log(logEvent);
            Add(logEvent);
        }

        public void Log(in LogEventBuffer buffer)
        {
            live.Log(in buffer);
            Add(buffer.ToLogEvent());
        }
    }

    private sealed class NoStyleTheme : IConsoleTheme
    {
        public OutputStyle? Resolve(OutputElementKind element, string? qualifier = null) => null;
    }

    private sealed class NoBaseTransformer : ILogOutputTransformer
    {
        public RenderedLogOutput Transform(LogRenderContext context) =>
            throw new InvalidOperationException("The console transformer does not call its base.");
    }

    private sealed class CapturingWriter : IRenderedLogOutputWriter
    {
        private readonly List<string> _lines = new();

        public int Thread { get; private set; }

        public string Text
        {
            get { lock (_lines) return string.Join("\n", _lines); }
        }

        public void Write(RenderedLogOutput output)
        {
            lock (_lines)
            {
                Thread = Environment.CurrentManagedThreadId;
                _lines.Add(output.ToPlainText());
            }
        }
    }
}
