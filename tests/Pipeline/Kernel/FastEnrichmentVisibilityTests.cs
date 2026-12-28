#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Addons.ManagementApi;
using MMP.Herald.Configuration.Runtime;
using MMP.Herald.Events;
using MMP.Herald.Formatting;
using MMP.Herald.Levels;
using MMP.Herald.OSS.Tests.TestSupport;
using MMP.Herald.Output.Rendering;
using MMP.Herald.Output.Rich;
using MMP.Herald.Pipeline;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Quick;
using MMP.Herald.Routing;
using MMP.Herald.Services;
using MMP.Herald.Templating;
using Xunit;

namespace MMP.Herald.OSS.Tests.Pipeline.Kernel;

/// <summary>
/// A static property from <c>WithFastEnrichment</c> keeps its visibility tag on
/// each kind of logger call. The compact property slot has no field for the tag,
/// so a typed-argument or interpolated call lost it, and the value showed in text.
/// </summary>
public sealed class FastEnrichmentVisibilityTests
{
    private const string Secret = "SKSECRET";

    private static readonly Dictionary<string, Action<StructuredLogger>> Calls = new()
    {
        ["list"] = static l => l.Information(LogCategory.App, "P {Id} [{apiKey}]", properties: [new LogProperty("Id", 7)]),
        ["typed"] = static l =>
        {
            var Id = 7;
            l.Information(LogCategory.App, "P {Id} [{apiKey}]", Id);
        },
        ["interpolated"] = static l =>
        {
            var Id = 7;
            l.InformationI(LogCategory.App, $"P {Id} [{{apiKey}}]");
        },
        ["compact"] = static l => l.LogCompact(
            KnownLogLevels.Information, LogCategory.App, "P {Id} [{apiKey}]", [LogPropertyCompact.From("Id", 7)]),
        ["compact, no arguments"] = static l => l.LogCompact(
            KnownLogLevels.Information, LogCategory.App, "P 7 [{apiKey}]", []),
    };

    public static TheoryData<string, string, bool> HiddenCases
    {
        get
        {
            var data = new TheoryData<string, string, bool>();
            foreach (var visibility in new[] { "Silent", "PiiSensitive" })
                foreach (var call in Calls.Keys)
                    foreach (var fastAsync in new[] { false, true })
                        data.Add(visibility, call, fastAsync);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(HiddenCases))]
    public async Task A_tagged_static_shows_in_no_text_output(string visibility, string call, bool fastAsync)
    {
        var tag = new LogPropertyVisibility(visibility);
        var console = new ConsoleText();
        var sink = new TextSink();

        await LogOnce(sink, console, call, fastAsync, new LogProperty("apiKey", Secret, Visibility: tag));

        sink.Message.Should().Be("P 7 []");
        console.Text.Should().Contain("P 7 []").And.NotContain(Secret);
        sink.Live.Should().NotContain(Secret).And.NotContain("apiKey");
        // The {Properties} token shows a Silent value and hides a PiiSensitive one.
        sink.PropertiesToken.Contains(Secret).Should().Be(visibility == "Silent");
        // Structured output still carries the value, with its tag.
        sink.Events.Single().Properties.Should().Contain(new LogProperty("apiKey", Secret, Visibility: tag));
    }

    [Theory]
    [InlineData("list")]
    [InlineData("typed")]
    [InlineData("interpolated")]
    [InlineData("compact")]
    public async Task A_tagged_static_object_becomes_text_on_the_caller_thread(string call)
    {
        var caller = Environment.CurrentManagedThreadId;
        var key = new KeyObject();
        var sink = new TextSink();

        await LogOnce(sink, new ConsoleText(), call, fastAsync: true,
            new LogProperty("apiKey", key, Visibility: LogPropertyVisibility.PiiSensitive));

        key.Threads.Should().NotBeEmpty().And.OnlyContain(thread => thread == caller);
        sink.Events.Single().Properties.Should().Contain(
            new LogProperty("apiKey", Secret, Visibility: LogPropertyVisibility.PiiSensitive));
    }

    // Untagged statics stay on the compact route: the sink gets compact slots.
    [Theory]
    [InlineData("typed", false)]
    [InlineData("typed", true)]
    [InlineData("interpolated", false)]
    [InlineData("interpolated", true)]
    public async Task An_untagged_static_stays_on_the_compact_route(string call, bool fastAsync)
    {
        var sink = new TextSink();

        await LogOnce(sink, new ConsoleText(), call, fastAsync,
            new LogProperty("apiKey", "public"),
            new LogProperty("host", "h1", Visibility: LogPropertyVisibility.Rendered));

        sink.Message.Should().Be("P 7 [public]");
        sink.CompactCount.Should().Be(3);
    }

    // The caller's own values must survive the change of route.
    [Fact]
    public async Task Typed_arguments_keep_their_values_beside_a_tagged_static()
    {
        var sink = new TextSink();
        var pipeline = Build(sink, new ConsoleText(), fastAsync: false,
            new LogProperty("apiKey", Secret, Visibility: LogPropertyVisibility.PiiSensitive));
        var Count = 42;
        var Id = Guid.NewGuid();
        var Price = 9.99m;

        pipeline.Logger.Information(LogCategory.App, "{Count} {Id} {Price}", Count, Id, Price);
        await pipeline.DisposeAsync();

        sink.Events.Single().Properties.Select(static p => p.Value).Should().Equal(Count, Id, Price, Secret);
        sink.Message.Should().Be($"42 {Id} 9.99");
    }

    private static async Task LogOnce(
        TextSink sink, ConsoleText console, string call, bool fastAsync, params LogProperty[] statics)
    {
        await using var pipeline = Build(sink, console, fastAsync, statics);
        Calls[call](pipeline.Logger);
        sink.WaitFor(1);
    }

    private static QuickLogResult Build(
        TextSink sink, ConsoleText console, bool fastAsync, params LogProperty[] statics)
    {
        var builder = QuickLogBuilder.Create()
            .WithConsoleSink(console)
            .WithCustomSinkProvider(sink)
            .WithNullSink()
            .WithMinimumLevel("trace")
            .WithFastEnrichment(statics);
        return (fastAsync ? builder.WithFastAsyncSink(16) : builder).BuildAndCommit();
    }

    // Makes each text form that a real sink makes from one event.
    private sealed class TextSink : RecordingSinkBase, ILogger, IKernelSink, ILogSinkProvider
    {
        private readonly OutputTemplateFormatter _formatter =
            new(LogLevelRegistry.CreateDefault(), "{Properties}");

        public string SinkKind => KnownSinkKinds.Null;
        public string Message { get; private set; } = "";
        public string PropertiesToken { get; private set; } = "";
        public string Live { get; private set; } = "";
        public int CompactCount { get; private set; }

        public ILogger CreateSink(
            LoggingRuntimeSinkDefinition definition,
            ILogLevelRegistry levelRegistry,
            ILogOutputTransformerRegistry transformerRegistry) => this;

        public void Log(LogEvent logEvent) =>
            throw new InvalidOperationException("The kernel route gives the buffer.");

        public void Log(in LogEventBuffer buffer)
        {
            var rendered = KernelBufferAdapter.MaterializeAndRender(in buffer);
            var entry = LiveLogEntry.FromLogEvent(1, rendered);
            CompactCount = buffer.CompactProperties.Length;
            Message = rendered.Message;
            PropertiesToken = _formatter.Format(rendered);
            Live = string.Concat(entry.Fragments.Select(static f => f.Text))
                + string.Concat(entry.PropertyValues.Select(static p => p.Key + p.Value));
            Add(rendered);
        }
    }

    private sealed class ConsoleText : IRenderedLogOutputWriter
    {
        private readonly StringBuilder _text = new();

        public string Text
        {
            get { lock (_text) return _text.ToString(); }
        }

        public void Write(RenderedLogOutput output)
        {
            lock (_text) _text.AppendLine(output.ToPlainText());
        }
    }

    private sealed class KeyObject
    {
        private readonly ConcurrentQueue<int> _threads = new();

        public IEnumerable<int> Threads => _threads;

        public override string ToString()
        {
            _threads.Enqueue(Environment.CurrentManagedThreadId);
            return Secret;
        }
    }
}
