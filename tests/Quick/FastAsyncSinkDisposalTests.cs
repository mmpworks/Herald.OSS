#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Configuration.Runtime;
using MMP.Herald.Events;
using MMP.Herald.Levels;
using MMP.Herald.Output.Rendering;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Quick;
using MMP.Herald.Routing;
using MMP.Herald.Serilog;
using Xunit;

namespace MMP.Herald.OSS.Tests.Quick;

/// <summary>
/// Pins the shutdown contract of <c>WithFastAsyncSink</c>: disposing the
/// pipeline drains the async queue into the sinks, and only then disposes
/// the sinks.
///
/// <para>
/// The sink holds the consumer on a gate the test owns, so the queue is
/// known to be full when dispose starts. A dispose that does not wait
/// returns while the gate is closed, and the test fails on that. It cannot
/// pass because the consumer happened to be fast.
/// </para>
/// </summary>
public sealed class FastAsyncSinkDisposalTests
{
    private const int EventCount = 9;

    // Budget for the consumer to get a pool thread while the suite runs in
    // parallel. Not a measure of the code under test.
    private static readonly TimeSpan SchedulingBudget = TimeSpan.FromSeconds(30);

    // How long a dispose must stay pending behind the closed gate. Well under
    // FastPathAsyncSink.DefaultDrainTimeout, so the time-out cannot end it.
    private static readonly TimeSpan PendingWindow = TimeSpan.FromMilliseconds(250);

    [Fact]
    public async Task DisposeAsync_delivers_every_event_logged_before_it()
    {
        var sink = new GatedSink();
        var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
        LogBehindClosedGate(result, sink);

        await AssertDrainsBeforeCompleting(sink, () => result.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task DisposeAsync_does_not_dispose_a_sink_that_still_has_queued_events()
    {
        var sink = new GatedSink();
        var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
        LogBehindClosedGate(result, sink);

        var dispose = result.DisposeAsync().AsTask();
        await Task.Delay(PendingWindow);
        var disposedWhileQueued = sink.IsDisposed;
        sink.OpenGate();
        await dispose;

        disposedWhileQueued.Should().BeFalse("the queue was still full");
        sink.IsDisposed.Should().BeTrue("the dispose walk still releases the sink");
        sink.DeliveredWhenDisposed.Should().Be(EventCount);
    }

    // The route the operations and quick-start guides document.
    [Fact]
    public async Task Disposing_AsyncResource_drains_the_queue()
    {
        var sink = new GatedSink();
        var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
        LogBehindClosedGate(result, sink);

        result.AsyncResource.Should().NotBeNull("the pipeline owns a queue that needs a flush");
        await AssertDrainsBeforeCompleting(sink, () => result.AsyncResource!.DisposeAsync().AsTask());
    }

    // The adapters own the pipeline through the build result, not through
    // QuickLogResult, and they also have a synchronous Dispose.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disposing_an_adapter_drains_the_queue(bool synchronous)
    {
        var sink = new GatedSink();
        var adapter = SerilogLoggerAdapter.FromBuild(NewBuilder(sink).WithFastAsyncSink().Build());
        for (var i = 1; i <= EventCount; i++) adapter.Information("line {N}", i);
        sink.WaitUntilEntered(SchedulingBudget).Should().BeTrue();

        await AssertDrainsBeforeCompleting(sink, () => synchronous
            ? Task.Run(adapter.Dispose)
            : adapter.DisposeAsync().AsTask());
    }

    // A reload installs a new wrapper on the same logger. Dispose must drain
    // the live one, also when the first build had none. A hot-reload pipeline
    // is not kernel-eligible, so StructuredLogger bypasses the wrapper there;
    // HotPathLogger is the caller that fills the queue.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisposeAsync_drains_the_wrapper_a_hot_reload_installed(bool asyncAtBuild)
    {
        var sink = new GatedSink();
        var builder = NewBuilder(sink).WithHotReload();
        if (asyncAtBuild) builder.WithFastAsyncSink();
        var result = builder.BuildAndCommit();
        var original = result.Logger.FastPathAsyncSinkOrNull;

        result.HotReloadBootstrap!.Reload(
            NewBuilder(sink).WithHotReload().WithFastAsyncSink(128).ExportConfig());
        result.Logger.FastPathAsyncSinkOrNull.Should().NotBeNull().And.NotBeSameAs(original);
        var hotPath = result.CreateHotPathLogger();
        for (var i = 1; i <= EventCount; i++) hotPath.Information(LogCategory.App, $"line {i}");
        sink.WaitUntilEntered(SchedulingBudget).Should().BeTrue();

        await AssertDrainsBeforeCompleting(sink, () => result.DisposeAsync().AsTask());
    }

    // A host flush and an application's own shutdown handler can both dispose
    // the result. The second caller must not dispose the sinks under the
    // first caller's drain.
    [Fact]
    public async Task Overlapping_DisposeAsync_calls_both_wait_for_the_drain()
    {
        var sink = new GatedSink();
        var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
        LogBehindClosedGate(result, sink);

        var first = result.DisposeAsync().AsTask();
        var second = result.DisposeAsync().AsTask();

        await AssertDrainsBeforeCompleting(sink, () => Task.WhenAny(first, second).Unwrap());
        await Task.WhenAll(first, second);
        sink.DeliveredWhenDisposed.Should().Be(EventCount);
    }

    [Fact]
    public async Task DisposeAsync_ends_through_the_drain_timeout_when_the_sink_is_stuck()
    {
        var sink = new GatedSink();
        var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
        LogBehindClosedGate(result, sink);

        try
        {
            var clock = Stopwatch.StartNew();
            var dispose = result.DisposeAsync().AsTask();
            (await Task.WhenAny(dispose, Task.Delay(SchedulingBudget))).Should().BeSameAs(
                dispose, "a stuck sink must not hang shutdown");
            await dispose;
            clock.Elapsed.Should().BeGreaterThan(
                FastPathAsyncSink.DefaultDrainTimeout - TimeSpan.FromSeconds(1),
                "a faster return means dispose never waited for the queue");

            var second = Stopwatch.StartNew();
            await result.DisposeAsync();
            second.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1), "the drain runs once");
        }
        finally
        {
            sink.OpenGate();
        }
    }

    // Dispose does not close the logger. A late event still reaches a sink
    // that accepts it, the same as on a pipeline with no async sink.
    [Fact]
    public async Task An_event_logged_after_dispose_still_reaches_the_sink()
    {
        var sink = new GatedSink();
        sink.OpenGate();
        var result = NewBuilder(sink).WithFastAsyncSink().BuildAndCommit();
        result.Logger.Information(LogCategory.App, "before");
        await result.DisposeAsync();

        result.Logger.Information(LogCategory.App, "after");

        SpinWait.SpinUntil(() => sink.Delivered.Contains("after"), SchedulingBudget).Should().BeTrue();
    }

    // ---------- helpers ----------

    private static QuickLogBuilder NewBuilder(GatedSink sink) =>
        QuickLogBuilder.Create()
            .WithCustomSinkProvider(new GatedSinkProvider(sink))
            .WithNetworkSink(GatedSinkProvider.Kind, "memory://gated")
            .WithMinimumLevel("info");

    private static void LogBehindClosedGate(QuickLogResult result, GatedSink sink)
    {
        for (var i = 1; i <= EventCount; i++)
        {
            result.Logger.Information(LogCategory.App, "line {N}", i);
        }
        sink.WaitUntilEntered(SchedulingBudget).Should().BeTrue(
            "the consumer must hold the first event, with the rest queued behind it");
    }

    private static async Task AssertDrainsBeforeCompleting(GatedSink sink, Func<Task> startDispose)
    {
        var dispose = startDispose();
        bool returnedEarly;
        try
        {
            returnedEarly = await Task.WhenAny(dispose, Task.Delay(PendingWindow)) == dispose;
        }
        finally
        {
            sink.OpenGate();
        }
        await dispose;

        // Read the count first: it is what the caller sees when dispose returns.
        var delivered = sink.Delivered;
        returnedEarly.Should().BeFalse("every event was still queued behind the closed gate");
        delivered.Should().Equal(Enumerable.Range(1, EventCount).Select(i => $"line {i}"));
    }

    private sealed class GatedSink : MMP.Herald.ILogger, IKernelSink, IDisposable
    {
        private readonly ManualResetEventSlim _gate = new(false);
        private readonly ManualResetEventSlim _entered = new(false);
        private readonly List<string> _delivered = new();
        private int _deliveredWhenDisposed = -1;

        public IReadOnlyList<string> Delivered { get { lock (_delivered) return _delivered.ToArray(); } }
        public int DeliveredWhenDisposed => Volatile.Read(ref _deliveredWhenDisposed);
        public bool IsDisposed => DeliveredWhenDisposed >= 0;

        public bool WaitUntilEntered(TimeSpan timeout) => _entered.Wait(timeout);
        public void OpenGate() => _gate.Set();

        public void Log(in LogEventBuffer buffer) => Accept(buffer.ToLogEvent());
        public void Log(LogEvent logEvent) => Accept(logEvent);

        // The kernel path leaves Message empty and lets the sink render.
        private static string Render(LogEvent logEvent) =>
            logEvent.MessageTemplate.Replace("{N}", logEvent.GetProperty("N")?.Value?.ToString());

        public ValueTask LogAsync(LogEvent logEvent, CancellationToken cancellationToken = default)
        {
            Accept(logEvent);
            return ValueTask.CompletedTask;
        }

        private void Accept(LogEvent logEvent)
        {
            _entered.Set();
            // Bounded, so an event that takes a synchronous path fails the test
            // instead of hanging the run on the producer thread.
            if (!_gate.Wait(SchedulingBudget)) return;
            lock (_delivered) _delivered.Add(Render(logEvent));
        }

        // Records state and leaves the gate usable: a sink that is disposed
        // too early must show up as a failed assertion, not as an exception.
        public void Dispose() =>
            Interlocked.CompareExchange(ref _deliveredWhenDisposed, Delivered.Count, -1);
    }

    private sealed class GatedSinkProvider(GatedSink sink) : ILogSinkProvider
    {
        public const string Kind = "gated-disposal-test";
        public string SinkKind => Kind;

        public MMP.Herald.ILogger CreateSink(
            LoggingRuntimeSinkDefinition definition,
            ILogLevelRegistry levelRegistry,
            ILogOutputTransformerRegistry transformerRegistry) => sink;
    }
}
