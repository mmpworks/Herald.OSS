#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MMP.Herald.Events;
using MMP.Herald.Levels;
using MMP.Herald.OSS.Tests.TestSupport;
using MMP.Herald.Output.Rich;
using MMP.Herald.Pipeline;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Quick;
using MMP.Herald.Templating;
using Xunit;

namespace MMP.Herald.OSS.Tests.Pipeline;

/// <summary>
/// Regression: a Destructure rule that leaves out a password was ignored by the
/// kernel route, by the console on every route, and by the property values that
/// JSON and network sinks write.
/// </summary>
public sealed class DestructuringRuleReachesEveryOutputTests
{
    private const string Secret = "hunter2";

    private sealed class Customer
    {
        public string Name { get; } = "Ann";
        public string Password { get; } = Secret;
        public override string ToString() => $"{Name}/{Password}";
    }

    private sealed class Broken
    {
        public override string ToString() => throw new InvalidOperationException("no text");
    }

    private sealed class ConsoleText : IRenderedLogOutputWriter
    {
        public List<string> Lines { get; } = [];
        public void Write(RenderedLogOutput output)
        {
            lock (Lines) Lines.Add(string.Concat(output.Fragments.Select(f => f.Text)));
        }
    }

    /// <summary>Keeps the message and every property value, as a network sink would read them.</summary>
    private sealed class StructuredSink : ILogger, IKernelSink
    {
        public List<string> Lines { get; } = [];
        public void Log(in LogEventBuffer buffer) => Log(KernelBufferAdapter.MaterializeAndRender(in buffer));
        public void Log(LogEvent e)
        {
            lock (Lines) Lines.Add(e.Message + "|" + string.Join("|", e.Properties.Select(p => $"{p.Name}={p.ResolvedValue}")));
        }
        public ValueTask LogAsync(LogEvent e, CancellationToken cancellationToken = default) { Log(e); return default; }
    }

    public static TheoryData<string, string> OutputsAndRoutes()
    {
        var data = new TheoryData<string, string>();
        foreach (var output in new[] { "console", "json", "plain", "structured" })
            foreach (var route in new[] { "normal", "filter", "async", "fast async", "recorder", "hot reload" })
                data.Add(output, route);
        return data;
    }

    private static async Task<string> Run(string output, string route, Action<StructuredLogger> log)
    {
        var console = new ConsoleText();
        var structured = new StructuredSink();
        var folder = Directory.CreateTempSubdirectory("herald-destructure").FullName;
        try
        {
            var path = Path.Combine(folder, "log.txt");
            var builder = QuickLogBuilder.Create().WithMinimumLevel("information")
                .Destructure<Customer>(c => new { c.Name });
            builder = output switch
            {
                "console" => builder.WithConsoleSink(console),
                "structured" => builder.WithKernelTestSink(structured),
                _ => builder.WithFileSink(path, output),
            };
            builder = route switch
            {
                "filter" => builder.WithSampling(1),
                "async" => builder.WithAsyncLogging(),
                "fast async" => builder.WithFastAsyncSink(),
                "recorder" => builder.WithFlightRecorder(),
                "hot reload" => builder.WithHotReload(),
                _ => builder,
            };

            var result = builder.BuildAndCommit();
            log(result.Logger);
            await result.DisposeAsync();

            var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(File.ReadAllText);
            return string.Join("\n", console.Lines.Concat(structured.Lines).Concat(files));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [MemberData(nameof(OutputsAndRoutes))]
    public async Task The_rule_hides_the_same_part_everywhere(string output, string route)
    {
        var customer = new Customer();
        var text = await Run(output, route, log =>
        {
            log.Information(LogCategory.App, "typed {@C}", customer);
            log.Log(KnownLogLevels.Information, LogCategory.App, "listed {@C}", new List<LogProperty> { new("C", customer) });
            log.Log(KnownLogLevels.Information, LogCategory.App, "marked {C}", new List<LogProperty> { new("C", customer, LogPropertyCaptureMode.Destructure) });
            log.Log(KnownLogLevels.Information, LogCategory.App, "lazy {@C}", new List<LogProperty> { new("C", (Func<object?>)(() => customer)) });
            log.ForContext(new Dictionary<string, object?> { ["Order"] = "7" }).Information(LogCategory.App, "child {@C}", customer);
            log.Debug(LogCategory.App, "held {@C}", customer);
            log.Error(LogCategory.App, "boom");
        });

        Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
        foreach (var line in new[] { "typed", "listed", "marked", "lazy", "child" })
            Assert.Contains($"{line} {{ Name = Ann }}", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("filter")]
    public async Task A_rule_that_throws_never_prints_the_object(string route)
    {
        var sink = new StructuredSink();
        var builder = QuickLogBuilder.Create().WithKernelTestSink(sink)
            .Destructure<Customer>(_ => throw new InvalidOperationException("rule failed"));
        if (route == "filter") builder = builder.WithSampling(1);
        var result = builder.BuildAndCommit();

        result.Logger.Information(LogCategory.App, "who {@C}", new Customer());
        await result.DisposeAsync();

        var line = Assert.Single(sink.Lines);
        Assert.DoesNotContain(Secret, line, StringComparison.Ordinal);
        Assert.Contains("destructuring rule threw InvalidOperationException", line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("filter")]
    public async Task A_rule_for_text_runs_once(string route)
    {
        var sink = new StructuredSink();
        var builder = QuickLogBuilder.Create().WithKernelTestSink(sink).Destructure<string>(s => "<" + s + ">");
        if (route == "filter") builder = builder.WithSampling(1);
        var result = builder.BuildAndCommit();

        result.Logger.Information(LogCategory.App, "who {@C}", "ann");
        await result.DisposeAsync();

        Assert.StartsWith("who <ann>|", Assert.Single(sink.Lines), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(OutputsAndRoutes))]
    public async Task A_value_that_cannot_make_its_text_does_not_lose_the_line(string output, string route)
    {
        var text = await Run(output, route, log => log.Information(LogCategory.App, "order {N} bad {B}", 42, new Broken()));

        Assert.Contains("order 42 bad [Property 'B' ToString threw InvalidOperationException]", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Closing_the_logger_waits_for_the_fast_async_queue()
    {
        var text = await Run("plain", "fast async", log =>
        {
            for (var i = 0; i < 500; i++) log.Information(LogCategory.App, "line {N} end", i);
        });

        Assert.Equal(500, text.Split(" end").Length - 1);
    }

    private sealed class AddsCustomer : MMP.Herald.Enrichers.ILogEnricher
    {
        public void Enrich(LogEventEnrichmentContext context) =>
            context.AddProperty("C", new Customer(), LogPropertyCaptureMode.Destructure);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_rule_covers_values_that_an_enricher_adds(bool fast)
    {
        var sink = new StructuredSink();
        var builder = QuickLogBuilder.Create().WithKernelTestSink(sink).Destructure<Customer>(c => new { c.Name });
        builder = fast
            ? builder.WithFastEnrichment(new LogProperty("C", new Customer(), LogPropertyCaptureMode.Destructure))
            : builder.WithEnrichers(new AddsCustomer());
        var result = builder.BuildAndCommit();

        result.Logger.Information(LogCategory.App, "hello");
        result.Logger.LogCompact(KnownLogLevels.Information, LogCategory.App, "hello", [new LogPropertyCompact("N", 1)]);
        await result.DisposeAsync();

        Assert.Equal(2, sink.Lines.Count);
        Assert.All(sink.Lines, line => Assert.Contains("C={ Name = Ann }", line, StringComparison.Ordinal));
        Assert.DoesNotContain(Secret, builder.ExportConfigJson(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("who { @C }")]
    [InlineData("who {@C")]
    public async Task An_odd_template_does_not_open_a_hole(string template)
    {
        foreach (var route in new[] { "normal", "filter", "fast async" })
        {
            var text = await Run("json", route, log => log.Log(
                KnownLogLevels.Information, LogCategory.App, template, new List<LogProperty> { new("C", new Customer()) }));
            Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
            Assert.Contains("who ", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_lazy_value_is_read_once()
    {
        var calls = 0;
        var text = await Run("json", "fast async", log => log.Log(
            KnownLogLevels.Information, LogCategory.App, "lazy {@C}",
            new List<LogProperty> { new("C", (Func<object?>)(() => ++calls == 1 ? null : new Customer())) }));

        Assert.Equal(1, calls);
        Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(OutputsAndRoutes))]
    public async Task A_bad_context_value_or_format_does_not_lose_the_line(string output, string route)
    {
        var text = await Run(output, route, log =>
        {
            log.ForContext(new Dictionary<string, object?> { ["Bad"] = new Broken() }).Information(LogCategory.App, "context line");
            log.Information(LogCategory.App, "format line {N:Q}", 42);
        });

        Assert.Contains("context line", text, StringComparison.Ordinal);
        Assert.Contains("format line", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fast_redaction_keeps_a_line_with_a_bad_value()
    {
        var sink = new StructuredSink();
        var result = QuickLogBuilder.Create().WithKernelTestSink(sink).WithFastRedaction(new MMP.Herald.Pipeline.Processors.CompiledRedactionRule("B", MMP.Herald.Output.Rendering.RedactionMode.Mask)).BuildAndCommit();
        result.Logger.Information(LogCategory.App, "order {N} bad {B}", 42, new Broken());
        await result.DisposeAsync();

        Assert.StartsWith("order 42 bad ", Assert.Single(sink.Lines), StringComparison.Ordinal);
    }

    private sealed class WritesThenThrows : ILogger, IKernelSink
    {
        public int Calls;
        public void Log(in LogEventBuffer buffer) { Calls++; throw new IOException("disk"); }
        public void Log(LogEvent e) { Calls++; throw new IOException("disk"); }
    }

    [Fact]
    public async Task A_failed_write_is_never_sent_twice()
    {
        var sink = new WritesThenThrows();
        var result = QuickLogBuilder.Create().WithKernelTestSink(sink).BuildAndCommit();
        result.Logger.Information(LogCategory.App, "bad {B}", new Broken());
        await result.DisposeAsync();

        Assert.Equal(1, sink.Calls);
    }

    private sealed class SlowSink : ILogger, IKernelSink
    {
        public int Lines;
        public void Log(in LogEventBuffer buffer) { Thread.Sleep(20); Interlocked.Increment(ref Lines); }
        public void Log(LogEvent e) { Thread.Sleep(20); Interlocked.Increment(ref Lines); }
    }

    [Fact]
    public async Task Two_closes_at_once_both_wait_for_the_queue()
    {
        var sink = new SlowSink();
        var result = QuickLogBuilder.Create().WithKernelTestSink(sink).WithFastAsyncSink().BuildAndCommit();
        for (var i = 0; i < 10; i++) result.Logger.Information(LogCategory.App, "line");

        var first = result.DisposeAsync().AsTask();
        await result.DisposeAsync();
        var seenBySecond = Volatile.Read(ref sink.Lines);
        await first;

        Assert.Equal(10, seenBySecond);
    }

    [Theory]
    [MemberData(nameof(OutputsAndRoutes))]
    public async Task The_rule_follows_a_value_that_the_call_renames(string output, string route)
    {
        var buyer = new Customer();
        var text = await Run(output, route, log =>
        {
            log.Information(LogCategory.App, "lower {@customer} end", buyer);
            log.Information(LogCategory.App, "snake {N} {@order_customer} end", 1, buyer);
        });

        Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
        Assert.Contains("lower ", text, StringComparison.Ordinal);
        Assert.Contains("snake ", text, StringComparison.Ordinal);
    }

    [Fact]
    public void An_exported_setup_never_holds_the_hidden_part()
    {
        var builder = QuickLogBuilder.Create().WithNullSink().Destructure<Customer>(c => new { c.Name })
            .WithFastEnrichment(new LogProperty("C", new Customer()));

        Assert.DoesNotContain(Secret, builder.ExportConfigJson(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_lazy_value_outside_the_rule_still_shows_its_first_reading()
    {
        var calls = 0;
        var text = await Run("plain", "normal", log => log.Log(KnownLogLevels.Information, LogCategory.App, "value {N} end",
            new List<LogProperty> { new("N", (Func<object?>)(() => ++calls)) }));

        Assert.Contains("value 1 end", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("filter")]
    [InlineData("fast async")]
    public async Task The_rule_finds_a_renamed_or_doubly_lazy_value(string route)
    {
        var customer = new Customer();
        var text = await Run("json", route, log =>
        {
            log.Information(LogCategory.App, "twins {@customer} {Customer}", customer, 42);
            log.Log(KnownLogLevels.Information, LogCategory.App, "nested {@C}",
                new List<LogProperty> { new("C", (Func<object?>)(() => (Func<object?>)(() => customer))) });
        });

        Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
        Assert.Contains("twins ", text, StringComparison.Ordinal);
        Assert.Contains("nested { Name = Ann }", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_hole_without_the_at_sign_keeps_its_plain_text()
    {
        var text = await Run("plain", "normal", log => log.Log(KnownLogLevels.Information, LogCategory.App, "swap {C} {@A}",
            new List<LogProperty> { new("A", 1), new("C", new Customer()) }));

        Assert.Contains("swap Ann/hunter2 1", text, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(OutputsAndRoutes))]
    public async Task The_rule_covers_calls_through_the_Microsoft_adapter(string output, string route)
    {
        var customer = new Customer();
        var text = await Run(output, route, log =>
        {
            using var provider = new MMP.Herald.Addons.MelAdapter.HeraldLoggerProvider(log);
            var logger = provider.CreateLogger("Shop");
            Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(logger, "adapter {@Customer}", customer);
            Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(
                logger, new InvalidOperationException("late"), "adapter error {@Customer}", customer);
        });

        Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
        Assert.Contains("adapter", text, StringComparison.Ordinal);
    }
}
