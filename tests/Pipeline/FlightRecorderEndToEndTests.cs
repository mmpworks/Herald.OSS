#nullable enable

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MMP.Herald.Configuration;
using MMP.Herald.Events;
using MMP.Herald.OSS.Tests.TestSupport;
using MMP.Herald.Pipeline;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Quick;
using Xunit;

namespace MMP.Herald.OSS.Tests.Pipeline;

/// <summary>
/// Regression: WithFlightRecorder was accepted and then ignored. The policy was
/// lost between the JSON mapper and the pipeline factory, no preset strategy
/// listed the step, and the entry gate rejected below-minimum events before the
/// recorder saw them. These tests check what reaches the sink BEFORE and AFTER
/// the trigger. A count taken only after the trigger cannot tell a working
/// recorder from a pipeline that has debug logging switched on.
/// </summary>
public class FlightRecorderEndToEndTests
{
    // A plain ILogger sink keeps the pipeline on the decorator chain. The
    // derived class below runs every test again on the kernel route.
    private protected virtual Capture NewSink() => new();
    private protected virtual QuickLogBuilder Attach(QuickLogBuilder builder, Capture sink) => builder.WithBridge(sink);

    private protected class Capture : ILogger
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public string[] Lines => Events.Select(e => e.Message).ToArray();
        public void Log(LogEvent logEvent) => Events.Enqueue(logEvent);
        public ValueTask LogAsync(LogEvent logEvent, CancellationToken cancellationToken = default)
        {
            Log(logEvent);
            return ValueTask.CompletedTask;
        }
    }

    private (StructuredLogger Log, Capture Sink) Build(Func<QuickLogBuilder, QuickLogBuilder> configure)
    {
        var sink = NewSink();
        var result = configure(Attach(QuickLogBuilder.Create("flight-recorder-e2e"), sink)).BuildAndCommit();
        return (result.Logger, sink);
    }

    private static void Story(StructuredLogger log)
    {
        log.Information(LogCategory.App, "start");
        log.Debug(LogCategory.App, "d {N}", 1);
        log.Debug(LogCategory.App, "d {N}", 2);
    }

    private static readonly string[] Shown = ["start"];
    private static readonly string[] Replayed = ["start", "d 1", "d 2", "boom"];

    [Fact]
    public void One_line_setup_holds_debug_events_until_the_error()
    {
        var (log, sink) = Build(b => b.WithMinimumLevel("information").WithFlightRecorder());

        Story(log);
        Assert.Equal(Shown, sink.Lines);

        log.Error(LogCategory.App, "boom");
        Assert.Equal(Replayed, sink.Lines);
    }

    [Fact]
    public void Default_minimum_level_works_without_naming_a_level()
    {
        var (log, sink) = Build(b => b.WithFlightRecorder(200));

        Story(log);
        Assert.Equal(Shown, sink.Lines);

        log.Error(LogCategory.App, "boom");
        Assert.Equal(Replayed, sink.Lines);
    }

    [Fact]
    public void Explicit_strategy_that_lists_the_step_works()
    {
        var (log, sink) = Build(b => b
            .WithPipelineStrategy(PipelineStrategy.Create().FlightRecorder().Filtering().FanOut())
            .WithMinimumLevel("information")
            .WithFlightRecorder(triggerLevel: "error"));

        Story(log);
        Assert.Equal(Shown, sink.Lines);

        log.Error(LogCategory.App, "boom");
        Assert.Equal(Replayed, sink.Lines);
    }

    [Theory]
    [InlineData("minimal")]
    [InlineData("filterEarly")]
    public void Preset_strategies_get_the_step_when_the_recorder_is_on(string preset)
    {
        var strategy = preset == "minimal" ? PipelineStrategy.Minimal() : PipelineStrategy.FilterEarly();
        var (log, sink) = Build(b => b.WithPipelineStrategy(strategy).WithMinimumLevel("information").WithFlightRecorder());

        Story(log);
        Assert.Equal(Shown, sink.Lines);

        log.Error(LogCategory.App, "boom");
        Assert.Equal(Replayed, sink.Lines);
    }

    [Fact]
    public void Recorder_level_above_the_pipeline_minimum_makes_the_minimum_the_capture_floor()
    {
        var (log, sink) = Build(b => b.WithMinimumLevel("debug").WithFlightRecorder(minLevel: "information"));

        log.Verbose(LogCategory.App, "too low to keep");
        Story(log);
        Assert.Equal(Shown, sink.Lines);

        log.Error(LogCategory.App, "boom");
        Assert.Equal(Replayed, sink.Lines);
    }

    [Fact]
    public void Buffer_keeps_only_the_newest_events_and_empties_after_a_trigger()
    {
        var (log, sink) = Build(b => b.WithMinimumLevel("information").WithFlightRecorder(bufferSize: 2));

        for (var i = 1; i <= 5; i++) log.Debug(LogCategory.App, "d {N}", i);
        Assert.Empty(sink.Lines);

        log.Error(LogCategory.App, "boom");
        Assert.Equal(["d 4", "d 5", "boom"], sink.Lines);

        log.Error(LogCategory.App, "again");
        Assert.Equal(["d 4", "d 5", "boom", "again"], sink.Lines);
    }

    [Fact]
    public void Custom_filter_still_applies_to_replayed_events()
    {
        var (log, sink) = Build(b => b
            .WithMinimumLevel("information")
            .WithFlightRecorder()
            .WithCustomFilter(e => e.Message != "d 1"));

        Story(log);
        log.Error(LogCategory.App, "boom");

        Assert.Equal(["start", "d 2", "boom"], sink.Lines);
    }

    [Fact]
    public async Task Async_pipeline_replays_in_order()
    {
        var sink = NewSink();
        var result = Attach(QuickLogBuilder.Create("flight-recorder-async"), sink)
            
            .WithAsyncLogging()
            .WithMinimumLevel("information")
            .WithFlightRecorder()
            .BuildAndCommit();

        Story(result.Logger);
        result.Logger.Error(LogCategory.App, "boom");
        if (result.AsyncResource is { } resource) await resource.DisposeAsync();

        Assert.Equal(Replayed, sink.Lines);
    }

    [Fact]
    public void Without_the_recorder_debug_events_stay_dropped()
    {
        var (log, sink) = Build(b => b.WithMinimumLevel("information"));

        Story(log);
        log.Error(LogCategory.App, "boom");

        Assert.Equal(["start", "boom"], sink.Lines);
        Assert.False(log.IsEnabled(MMP.Herald.Levels.KnownLogLevels.Debug));
    }

    [Fact]
    public void Lowering_the_live_level_switch_shows_debug_events_at_once()
    {
        var sink = NewSink();
        var result = Attach(QuickLogBuilder.Create("flight-recorder-dynamic"), sink)
            .WithMinimumLevel("information").WithDynamicLevels().WithFlightRecorder()
            .BuildAndCommit();

        result.Logger.Debug(LogCategory.App, "held");
        Assert.Empty(sink.Lines);

        result.DynamicLevelPolicy!.GlobalLevelSwitch.MinimumLevel = MMP.Herald.Levels.KnownLogLevels.Debug;
        result.Logger.Debug(LogCategory.App, "shown");
        Assert.Equal(["shown"], sink.Lines);
    }

    [Fact]
    public void Fast_level_switch_decides_what_shows_and_the_recorder_keeps_the_rest()
    {
        var sink = NewSink();
        var level = new MMP.Herald.Levels.LogLevelSwitch(MMP.Herald.Levels.KnownLogLevels.Information);
        var log = Attach(QuickLogBuilder.Create("flight-recorder-fast-dynamic"), sink)
            .WithMinimumLevel("information").WithFastDynamicLevel(level).WithFlightRecorder()
            .BuildAndCommit().Logger;

        Story(log);
        Assert.Equal(Shown, sink.Lines);

        log.Error(LogCategory.App, "boom");
        Assert.Equal(Replayed, sink.Lines);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Fast_redaction_covers_every_event_that_leaves_the_kernel_path(bool recorder)
    {
        var (log, sink) = Build(b =>
        {
            b = b.WithMinimumLevel("information")
                 .WithFastRedaction(new MMP.Herald.Pipeline.Processors.CompiledRedactionRule("Ssn", MMP.Herald.Output.Rendering.RedactionMode.Remove));
            // A custom filter also moves the pipeline off the kernel path.
            return recorder ? b.WithFlightRecorder() : b.WithCustomFilter(_ => true);
        });

        log.Debug(LogCategory.App, "held {Ssn}", "123-45-6789");
        log.Information(LogCategory.App, "shown {Ssn}", "123-45-6789");
        log.Error(LogCategory.App, "boom {Ssn}", "123-45-6789");

        Assert.Equal(recorder ? 3 : 2, sink.Events.Count);
        Assert.All(sink.Events, e =>
        {
            Assert.DoesNotContain("123-45-6789", e.Message);
            Assert.DoesNotContain(e.Properties, p => Equals(p.Value, "123-45-6789"));
        });
    }

    [Fact]
    public void Reload_keeps_the_recorder_working()
    {
        var sink = NewSink();
        QuickLogBuilder Config() => Attach(QuickLogBuilder.Create("flight-recorder-reload"), sink)
            .WithMinimumLevel("information").WithFlightRecorder().WithHotReload();
        var live = Config().BuildAndCommit();
        using var reload = live.HotReloadBootstrap!;

        reload.Reload(Config().WithMinimumLevel("warn").ExportConfig());

        Story(live.Logger);
        Assert.Empty(sink.Lines);
        live.Logger.Error(LogCategory.App, "boom");
        Assert.Equal(Replayed, sink.Lines);
    }

    [Fact]
    public void Reload_can_turn_the_recorder_on()
    {
        var sink = NewSink();
        QuickLogBuilder Config() => Attach(QuickLogBuilder.Create("flight-recorder-reload-on"), sink)
            .WithMinimumLevel("information").WithHotReload();
        var live = Config().BuildAndCommit();
        using var reload = live.HotReloadBootstrap!;

        reload.Reload(Config().WithFlightRecorder().ExportConfig());

        Story(live.Logger);
        Assert.Equal(Shown, sink.Lines);
        live.Logger.Error(LogCategory.App, "boom");
        Assert.Equal(Replayed, sink.Lines);
    }

    [Fact]
    public void Fast_redaction_covers_a_context_logger_on_a_kernel_pipeline()
    {
        var (log, sink) = Build(b => b.WithMinimumLevel("information")
            .WithFastRedaction(new MMP.Herald.Pipeline.Processors.CompiledRedactionRule(
                "Ssn", MMP.Herald.Output.Rendering.RedactionMode.Remove)));

        log.ForContext(new System.Collections.Generic.Dictionary<string, object?> { ["tenant"] = "a" })
            .Information(LogCategory.App, "user {Ssn}", "123-45-6789");

        var logged = Assert.Single(sink.Events);
        Assert.DoesNotContain("123-45-6789", logged.Message);
        Assert.DoesNotContain(logged.Properties, p => Equals(p.Value, "123-45-6789"));
    }

    [Fact]
    public void Reload_that_lowers_the_level_lets_new_events_through()
    {
        var sink = NewSink();
        QuickLogBuilder Config(string level) => Attach(QuickLogBuilder.Create("reload-lower"), sink)
            .WithMinimumLevel(level).WithHotReload();
        var live = Config("information").BuildAndCommit();
        using var reload = live.HotReloadBootstrap!;

        live.Logger.Debug(LogCategory.App, "before");
        reload.Reload(Config("debug").ExportConfig());
        live.Logger.Debug(LogCategory.App, "after");

        Assert.Equal(["after"], sink.Lines);
    }

    private static MMP.Herald.Pipeline.Processors.CompiledRedactionRule RemoveSsn() =>
        new("Ssn", MMP.Herald.Output.Rendering.RedactionMode.Remove);

    [Fact]
    public void Fast_redaction_covers_microsoft_logging_calls_with_an_event_id_or_exception()
    {
        var (log, sink) = Build(b => b.WithMinimumLevel("information").WithFastRedaction(RemoveSsn()));
        using var provider = new MMP.Herald.Addons.MelAdapter.HeraldLoggerProvider(log);
        var mel = provider.CreateLogger("app");

        Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(
            mel, new Microsoft.Extensions.Logging.EventId(7), "user {Ssn}", "123-45-6789");
        Microsoft.Extensions.Logging.LoggerExtensions.LogError(
            mel, new InvalidOperationException("x"), "failed {Ssn}", "123-45-6789");

        Assert.Equal(2, sink.Events.Count);
        Assert.All(sink.Events, e => Assert.DoesNotContain("123-45-6789", e.Message));
        Assert.All(sink.Events, e => Assert.DoesNotContain(e.Properties, p => Equals(p.Value, "123-45-6789")));
    }

    [Fact]
    public void Hot_path_logger_events_reach_the_recorder()
    {
        var sink = NewSink();
        var hot = Attach(QuickLogBuilder.Create("flight-recorder-hot"), sink)
            .WithMinimumLevel("information").WithFlightRecorder().BuildAndCommit().CreateHotPathLogger();

        hot.Debug(LogCategory.App, "held");
        Assert.Empty(sink.Lines);
        hot.Error(LogCategory.App, "boom");
        Assert.Equal(["held", "boom"], sink.Lines);
    }

    [Fact]
    public void Level_only_reload_also_installs_a_new_redaction_rule()
    {
        var sink = NewSink();
        QuickLogBuilder Config(string level) => Attach(QuickLogBuilder.Create("reload-redact"), sink)
            .WithMinimumLevel(level).WithDynamicLevels().WithHotReload();
        var live = Config("information").BuildAndCommit();
        using var reload = live.HotReloadBootstrap!;
        reload.Reload(Config("information").ExportConfig());

        reload.Reload(Config("warn").WithFastRedaction(RemoveSsn()).ExportConfig());
        live.Logger.Error(LogCategory.App, "user {Ssn}", "123-45-6789");

        Assert.DoesNotContain("123-45-6789", Assert.Single(sink.Events).Message);
    }

    [Fact]
    public void Context_logger_made_after_a_reload_uses_the_new_level()
    {
        var sink = NewSink();
        QuickLogBuilder Config(string level) => Attach(QuickLogBuilder.Create("reload-context"), sink)
            .WithMinimumLevel(level).WithHotReload();
        var live = Config("information").BuildAndCommit();
        using var reload = live.HotReloadBootstrap!;
        reload.Reload(Config("debug").ExportConfig());

        live.Logger.ForContext(new System.Collections.Generic.Dictionary<string, object?> { ["tenant"] = "a" })
            .Debug(LogCategory.App, "seen");

        Assert.Equal(["seen"], sink.Lines);
    }
}

/// <summary>The same behaviour on the kernel route, which holds lines without building events.</summary>
public sealed class FlightRecorderKernelRouteTests : FlightRecorderEndToEndTests
{
    private sealed class KernelCapture : Capture, IKernelSink
    {
        public int KernelLines;
        public void Log(in LogEventBuffer buffer)
        {
            Interlocked.Increment(ref KernelLines);
            Log(KernelBufferAdapter.MaterializeAndRender(in buffer));
        }
    }

    private protected override Capture NewSink() => new KernelCapture();
    private protected override QuickLogBuilder Attach(QuickLogBuilder builder, Capture sink) => builder.WithKernelTestSink(sink);

    [Fact]
    public void These_tests_really_use_the_kernel_route()
    {
        var sink = new KernelCapture();
        var log = Attach(QuickLogBuilder.Create(), sink).WithMinimumLevel("information").WithFlightRecorder().BuildAndCommit().Logger;

        log.Debug(LogCategory.App, "held");
        log.Error(LogCategory.App, "boom");

        Assert.Equal(2, sink.KernelLines);
    }
}
