#nullable enable

using System;
using System.Diagnostics;
using System.Threading;
using MMP.Herald.Events;
using MMP.Herald.Levels;
using MMP.Herald.OSS.Tests.TestSupport;
using MMP.Herald.Pipeline;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Quick;
using Xunit;

namespace MMP.Herald.OSS.Tests.Pipeline;

/// <summary>Runs alone, because its tests take every thread-pool worker.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class BusyWorkersCollection
{
    public const string Name = "Takes every thread-pool worker";
}

/// <summary>
/// Regression: only a thread-pool worker could empty an async queue. When all
/// workers were busy, a close gave up after five seconds and lost the lines.
/// </summary>
[Collection(BusyWorkersCollection.Name)]
public sealed class CloseWithBusyWorkersTests
{
    private sealed class CountingSink : ILogger, IKernelSink
    {
        private int _count;
        private int _inside;
        public int Count => Volatile.Read(ref _count);
        public bool Overlapped { get; private set; }
        public string? Tenant { get; private set; }

        public void Log(in LogEventBuffer buffer) => Take();
        public void Log(LogEvent logEvent) => Take();

        private void Take()
        {
            if (Interlocked.Increment(ref _inside) != 1) Overlapped = true;
            Tenant = HeraldTenantScope.Current;
            Thread.SpinWait(200);
            Interlocked.Increment(ref _count);
            Interlocked.Decrement(ref _inside);
        }
    }

    // Queues blocked work until a new work item no longer gets a worker.
    private sealed class BusyPool : IDisposable
    {
        private readonly ManualResetEventSlim _release = new();
        private readonly int _workers;
        private readonly int _io;

        public BusyPool()
        {
            ThreadPool.GetMaxThreads(out _workers, out _io);
            ThreadPool.SetMaxThreads(Environment.ProcessorCount, _io);
            for (var round = 0; round < 50; round++)
            {
                for (var i = 0; i < Environment.ProcessorCount; i++)
                    ThreadPool.UnsafeQueueUserWorkItem(static gate => ((ManualResetEventSlim)gate!).Wait(), _release);
                var ran = new ManualResetEventSlim();
                ThreadPool.UnsafeQueueUserWorkItem(static done => ((ManualResetEventSlim)done!).Set(), ran);
                if (!ran.Wait(300)) return;
            }
            Dispose();
            throw new InvalidOperationException("The thread pool still had a free worker.");
        }

        public void Dispose()
        {
            _release.Set();
            ThreadPool.SetMaxThreads(_workers, _io);
        }
    }

    private static (QuickLogResult Result, CountingSink Sink) Build(string route)
    {
        var sink = new CountingSink();
        var builder = QuickLogBuilder.Create().WithMinimumLevel("information").WithKernelTestSink(sink);
        builder = route == "async" ? builder.WithAsyncLogging() : builder.WithFastAsyncSink();
        return (builder.BuildAndCommit(), sink);
    }

    private static bool Reaches(CountingSink sink, int count)
    {
        var wait = Stopwatch.StartNew();
        while (sink.Count < count && wait.Elapsed < TimeSpan.FromSeconds(3)) Thread.Sleep(5);
        return sink.Count == count;
    }

    [Theory]
    [InlineData("async")]
    [InlineData("fast async")]
    public void A_close_delivers_the_queue_while_every_worker_is_busy(string route)
    {
        var (result, sink) = Build(route);
        System.Threading.Tasks.Task closing;
        bool delivered;
        using (new BusyPool())
        {
            for (var i = 0; i < 100; i++) result.Logger.Information(LogCategory.App, "line {N}", i);
            closing = result.DisposeAsync().AsTask();
            delivered = Reaches(sink, 100);
        }

        Assert.True(closing.Wait(TimeSpan.FromSeconds(20)));
        Assert.True(delivered, "The lines reached the sink only after a worker was free.");
        Assert.Equal(100, sink.Count);
    }

    [Theory]
    [InlineData("async")]
    [InlineData("fast async")]
    public void A_close_never_writes_two_lines_at_once_or_a_line_twice(string route)
    {
        for (var round = 0; round < 50; round++)
        {
            var (result, sink) = Build(route);
            for (var i = 0; i < 200; i++) result.Logger.Information(LogCategory.App, "line {N}", i);
            Assert.True(result.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(20)));

            Assert.Equal(200, sink.Count);
            Assert.False(sink.Overlapped);
        }
    }

    [Theory]
    [InlineData("async")]
    [InlineData("fast async")]
    public void A_close_inside_a_tenant_scope_does_not_give_that_tenant_to_the_sink(string route)
    {
        var (result, sink) = Build(route);
        var expected = HeraldTenantScope.Current;
        System.Threading.Tasks.Task closing;
        using (new BusyPool())
        {
            result.Logger.Information(LogCategory.App, "line");
            using (HeraldTenantScope.Push("other-tenant")) closing = result.DisposeAsync().AsTask();
            Reaches(sink, 1);
        }

        Assert.True(closing.Wait(TimeSpan.FromSeconds(20)));
        Assert.Equal(1, sink.Count);
        Assert.Equal(expected, sink.Tenant);
    }

    private sealed class StuckSink : ILogger
    {
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new();
        public void Log(LogEvent logEvent)
        {
            Entered.Set();
            Release.Wait(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public void A_queue_is_not_drained_while_its_last_line_is_inside_the_sink()
    {
        var sink = new StuckSink();
        var queue = new FastPathAsyncSink(sink);
        System.Threading.Tasks.Task<bool> draining;
        using (new BusyPool())
        {
            queue.Log(Line("last"));
            draining = queue.DrainAsync(TimeSpan.FromSeconds(20), default).AsTask();
            Assert.True(sink.Entered.Wait(TimeSpan.FromSeconds(5)));
        }

        // Time for the normal consumer to start and to find the queue empty.
        Thread.Sleep(300);
        var drainedTooEarly = queue.IsDrained;
        var secondDrain = queue.DrainAsync(TimeSpan.FromMilliseconds(100), default).AsTask();
        Assert.True(secondDrain.Wait(TimeSpan.FromSeconds(10)));
        sink.Release.Set();

        Assert.False(drainedTooEarly);
        Assert.False(secondDrain.Result);
        Assert.True(draining.Wait(TimeSpan.FromSeconds(10)) && draining.Result);
        Assert.True(queue.IsDrained);
    }

    private sealed class TimesOutOnce : ILogger
    {
        public int Written;
        public void Log(LogEvent logEvent)
        {
            if (logEvent.Message == "first") throw new System.Threading.Tasks.TaskCanceledException("request timed out");
            Interlocked.Increment(ref Written);
        }
    }

    [Fact]
    public void A_sink_that_times_out_does_not_stop_the_async_queue()
    {
        var sink = new TimesOutOnce();
        var logger = new AsyncLogger(sink);
        logger.Log(Line("first"));
        logger.Log(Line("second"));

        var wait = Stopwatch.StartNew();
        while (Volatile.Read(ref sink.Written) == 0 && wait.Elapsed < TimeSpan.FromSeconds(5)) Thread.Sleep(5);
        var beforeClose = Volatile.Read(ref sink.Written);
        Assert.True(logger.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(10)));

        Assert.Equal(1, beforeClose);
    }

    private static LogEvent Line(string text) => new(
        DateTimeOffset.UtcNow, KnownLogLevels.Information, LogCategory.App, text, text,
        LogEvent.EmptyProperties, LogEvent.EmptyContext);
}
