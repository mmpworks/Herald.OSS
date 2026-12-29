#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Bootstrap;
using MMP.Herald.Configuration.Runtime;
using MMP.Herald.Events;
using MMP.Herald.Filters;
using MMP.Herald.Levels;
using MMP.Herald.Metrics;
using MMP.Herald.Output.Rendering;
using MMP.Herald.Pipeline;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Quick;
using MMP.Herald.Routing;
using MMP.Herald.Routing.Loopback;
using Xunit;

namespace MMP.Herald.OSS.Tests.Quick;

/// <summary>
/// A sink that sends in the background (the HTTP sink and its batching
/// decorator) has only an async close, and that close sends the last group.
/// Herald wraps every sink, so the close must reach the sink through each wrapper.
/// </summary>
public sealed class AsyncSinkCloseThroughWrappersTests
{
    private static readonly ILogLevelRegistry Levels = new DefaultLogLevelRegistryFactory().Create();

    [Fact]
    public async Task Closing_the_logger_waits_for_a_background_sink_to_send()
    {
        var sink = new BackgroundSink();
        var result = QuickLogBuilder.Create()
            .WithNullSink()
            .WithCustomSinkProvider(new Provider(() => sink))
            .BuildAndCommit();

        result.Logger.Information(LogCategory.App, "last line");
        await result.DisposeAsync();

        sink.Sent.Should().Be(1, "closing must wait for the background send");
        sink.CloseCount.Should().Be(1);
    }

    public static TheoryData<string> Wrappers => new() { "none", "level filter", "metrics", "level filter in metrics" };

    [Theory]
    [MemberData(nameof(Wrappers))]
    public async Task Close_reaches_an_async_sink_through_each_wrapper(string wrapper)
    {
        var sink = new BackgroundSink();

        await Intercept(Wrap(sink, wrapper)).DisposeAsync();

        sink.CloseCount.Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(Wrappers))]
    public void Close_reaches_a_sync_sink_through_each_wrapper(string wrapper)
    {
        var sink = new SyncSink();

        Intercept(Wrap(sink, wrapper)).Dispose();

        sink.CloseCount.Should().Be(1);
    }

    [Fact]
    public async Task A_sink_that_never_finishes_cannot_hang_the_close()
    {
        var sink = new BackgroundSink { NeverFinishes = true };
        var interceptor = Intercept(sink);
        interceptor.CloseTimeout = TimeSpan.FromMilliseconds(100);

        var close = async () => await interceptor.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        (await close.Should().ThrowAsync<TimeoutException>()).WithMessage("*probe-sink*");
    }

    // The second reload differs in one sink setting, which takes the short path
    // that swaps the sinks and keeps the rest of the live pipeline.
    [Theory]
    [InlineData("whole pipeline", 1)]
    [InlineData("then sinks only", 2)]
    public async Task A_hot_reload_closes_the_old_sink_and_keeps_the_new_one_open(string change, int reloads)
    {
        var made = new List<BackgroundSink>();
        var live = Reloadable("info", sinkLevel: null)
            .WithCustomSinkProvider(new Provider(() => { var s = new BackgroundSink(); made.Add(s); return s; }))
            .BuildAndCommit();

        live.HotReloadBootstrap!.Reload(Reloadable("debug", sinkLevel: null).ExportConfig())
            .Should().Be(HotReloadOutcome.Applied);
        if (reloads == 2)
        {
            live.HotReloadBootstrap!.Reload(Reloadable("debug", sinkLevel: "info").ExportConfig())
                .Should().Be(HotReloadOutcome.Applied);
        }

        made.Should().HaveCount(reloads + 1, "each reload makes a new sink ({0})", change);
        await WaitUntil(() => made.SkipLast(1).All(s => s.Closed));
        await Task.Delay(200);
        made[^1].CloseCount.Should().Be(0, "the new sink is in use");

        live.Logger.Information(LogCategory.App, "last line");
        await live.DisposeAsync();

        made[^1].Sent.Should().Be(1, "the final close must reach the sink the reload made");
        made.Should().OnlyContain(s => s.CloseCount == 1);
    }

    private static QuickLogBuilder Reloadable(string level, string? sinkLevel) =>
        QuickLogBuilder.Create().WithNullSink(sinkLevel).WithMinimumLevel(level).WithHotReload();

    private static async Task WaitUntil(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++) await Task.Delay(20);
        done().Should().BeTrue("the old sink closes in the background");
    }

    private static ILogger Wrap(ILogger sink, string wrapper) => wrapper switch
    {
        "level filter" => Filtered(sink),
        "metrics" => new MetricsCapturingLogger(sink, new LogMetricsCollector("probe")),
        "level filter in metrics" => new MetricsCapturingLogger(Filtered(sink), new LogMetricsCollector("probe")),
        _ => sink,
    };

    private static FilteringLogger Filtered(ILogger sink) =>
        new(sink, [new LevelFilter(Levels, Levels.GetByKeyOrNull("information")!)]);

    private static LoopbackInterceptor Intercept(ILogger sink) => LoopbackInterceptor.Wrap(
        sink, new SinkRunStateHolder(SinkRunState.Live), new SinkOverridesHolder(null, false, false),
        Levels, "probe-pipeline", "probe-sink", file: null, url: null);

    private sealed class Provider(Func<ILogger> make) : ILogSinkProvider
    {
        public string SinkKind => Services.KnownSinkKinds.Null;

        public ILogger CreateSink(
            LoggingRuntimeSinkDefinition definition,
            ILogLevelRegistry levelRegistry,
            ILogOutputTransformerRegistry transformerRegistry) => make();
    }

    // Like the batching decorator: Log only queues, and the async close sends.
    private sealed class BackgroundSink : ILogger, IAsyncDisposable
    {
        private int _queued;

        public int Sent { get; private set; }
        public bool Closed { get; private set; }
        public int CloseCount { get; private set; }
        public bool NeverFinishes { get; init; }

        public void Log(LogEvent logEvent) => Interlocked.Increment(ref _queued);

        public async ValueTask DisposeAsync()
        {
            CloseCount++;
            await Task.Delay(NeverFinishes ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(20));
            Sent = _queued;
            Closed = true;
        }
    }

    private sealed class SyncSink : ILogger, IDisposable
    {
        public int CloseCount { get; private set; }

        public void Log(LogEvent logEvent) { }

        public void Dispose() => CloseCount++;
    }
}
