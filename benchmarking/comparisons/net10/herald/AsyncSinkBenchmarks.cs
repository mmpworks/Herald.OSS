#nullable enable

using System;
using System.Threading;
using BenchmarkDotNet.Attributes;
using MMP.Herald.Configuration.Runtime;
using MMP.Herald.Events;
using MMP.Herald.Levels;
using MMP.Herald.Output.Rendering;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Quick;
using MMP.Herald.Routing;
using MMP.Herald.Services;

namespace MMP.Herald.OSS.Benchmarks.Comparisons.HeraldRow;

/// <summary>
/// The async sink route (<c>WithFastAsyncSink</c>) next to the sync route, for
/// number arguments as well as strings.
///
/// <para>
/// <b>What one operation is.</b> Each invocation sends a batch of events and then
/// waits until the sink has received all of them. The time per operation is the
/// full trip through the queue divided by the batch size. It is not the latency
/// of one call on the logging thread.
/// </para>
///
/// <para>
/// <b>What the allocation column covers.</b> The memory diagnoser counts the
/// whole process, so the Allocated column has the calling thread and the drain
/// thread in it. The queue holds a whole batch, so no event is dropped; a lost
/// event would leave the wait below unfinished.
/// </para>
///
/// <para>
/// <b>What it leaves out.</b> The drain allocates a little when it runs out of
/// events and waits. Here that is spread over a batch. A process that logs one
/// event at a time pays it per event.
/// </para>
/// </summary>
[MemoryDiagnoser]
public class AsyncSinkBenchmarks
{
    private const int Batch = 1024;

    private static readonly Guid CorrelationId = new("6f9619ff-8b86-d011-b42d-00cf4fc964ff");
    private static readonly DateTimeOffset EventTime = new(2026, 5, 17, 12, 0, 0, TimeSpan.Zero);

    private QuickLogResult _result = null!;
    private CountingSink _sink = null!;
    private long _sent;

    [Params(false, true)]
    public bool Async { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _sink = new CountingSink();
        _sent = 0;
        var builder = QuickLogBuilder.Create()
            .WithCustomSinkProvider(_sink)
            .WithNullSink()
            .WithMinimumLevel("trace");
        if (Async) builder = builder.WithFastAsyncSink(2 * Batch);
        _result = builder.BuildAndCommit();
    }

    [GlobalCleanup]
    public void Cleanup() => _result.DisposeAsync().AsTask().GetAwaiter().GetResult();

    [Benchmark(OperationsPerInvoke = Batch)]
    public void NoArgs()
    {
        for (var i = 0; i < Batch; i++)
            _result.Logger.Information(LogCategory.App, "hello");
        WaitForSink();
    }

    [Benchmark(OperationsPerInvoke = Batch)]
    public void TwoStrings()
    {
        for (var i = 0; i < Batch; i++)
            _result.Logger.Information(LogCategory.App, "User {Name} from {City}", "alice", "London");
        WaitForSink();
    }

    [Benchmark(OperationsPerInvoke = Batch)]
    public void OneInt()
    {
        for (var i = 0; i < Batch; i++)
            _result.Logger.Information(LogCategory.App, "square {X}", i);
        WaitForSink();
    }

    [Benchmark(OperationsPerInvoke = Batch)]
    public void ThreeDoubles()
    {
        for (var i = 0; i < Batch; i++)
            _result.Logger.Information(LogCategory.App, "at {X} {Y} {Z}", i * 0.5, i * 0.25, 1.5);
        WaitForSink();
    }

    [Benchmark(OperationsPerInvoke = Batch)]
    public void AuditShape()
    {
        for (var i = 0; i < Batch; i++)
            _result.Logger.Information(LogCategory.App, "audit {Id} {At} {Actor} {Amount}",
                CorrelationId, EventTime, "alice", 9999.99m);
        WaitForSink();
    }

    [Benchmark(OperationsPerInvoke = Batch)]
    public void EightInts()
    {
        for (var i = 0; i < Batch; i++)
            _result.Logger.Information(LogCategory.App, "{A} {B} {C} {D} {E} {F} {G} {H}",
                i, i + 1, i + 2, i + 3, i + 4, i + 5, i + 6, i + 7);
        WaitForSink();
    }

    private void WaitForSink()
    {
        _sent += Batch;
        var spin = new SpinWait();
        while (_sink.Received < _sent) spin.SpinOnce(sleep1Threshold: -1);
    }

    // Counts events and reads nothing from them, so the numbers are the route's
    // own cost. Registered under the "null" kind, it takes the place of the sink
    // that WithNullSink() adds.
    private sealed class CountingSink : ILogger, IKernelSink, ILogSinkProvider
    {
        private long _received;

        public long Received => Volatile.Read(ref _received);

        public string SinkKind => KnownSinkKinds.Null;

        public ILogger CreateSink(
            LoggingRuntimeSinkDefinition definition,
            ILogLevelRegistry levelRegistry,
            ILogOutputTransformerRegistry transformerRegistry) => this;

        public void Log(in LogEventBuffer buffer) => Volatile.Write(ref _received, _received + 1);

        public void Log(LogEvent logEvent) =>
            throw new InvalidOperationException("The event left the kernel route.");
    }
}
