#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Configuration.Runtime;
using MMP.Herald.Events;
using MMP.Herald.Failures;
using MMP.Herald.Levels;
using MMP.Herald.Output.Rendering;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Quick;
using MMP.Herald.Routing;

namespace MMP.Herald.OSS.Tests.Quick;

/// <summary>
/// Shared parts of the fast async sink shutdown tests. The sink holds the
/// consumer on a gate the test owns, so the queue is known to be full when
/// dispose starts.
/// </summary>
internal static class FastAsyncSinkTestRig
{
    public const int EventCount = 9;

    // Budget for a thread to be scheduled while the suite runs in parallel.
    // Not a measure of the code under test.
    public static readonly TimeSpan SchedulingBudget = TimeSpan.FromSeconds(30);

    // How long a dispose must stay pending behind the closed gate. Well under
    // FastPathAsyncSink.DefaultDrainTimeout, so the time-out cannot end it.
    public static readonly TimeSpan PendingWindow = TimeSpan.FromMilliseconds(250);

    public static QuickLogBuilder NewBuilder(GatedSink sink) => NewBuilder(() => sink);

    // A reload keeps the first builder's provider and asks it for a new sink.
    public static QuickLogBuilder NewBuilder(Func<GatedSink> nextSink) =>
        QuickLogBuilder.Create()
            .WithCustomSinkProvider(new GatedSinkProvider(nextSink))
            .WithNetworkSink(GatedSinkProvider.Kind, "memory://gated")
            .WithMinimumLevel("info");

    public static IEnumerable<string> Lines(int count) =>
        Enumerable.Range(1, count).Select(i => $"line {i}");

    public static void LogBehindClosedGate(QuickLogResult result, GatedSink sink, int count = EventCount) =>
        FillBehindClosedGate(sink, count, i => result.Logger.Information(LogCategory.App, "line {N}", i));

    // The first event is in the sink before the second is logged, so the
    // number of queued events does not depend on the scheduler.
    public static void FillBehindClosedGate(GatedSink sink, int count, Action<int> log)
    {
        log(1);
        sink.WaitUntilEntered(SchedulingBudget).Should().BeTrue(
            "the consumer must hold the first event, with the rest queued behind it");
        for (var i = 2; i <= count; i++) log(i);
    }

    public const string LateDropLine =
        "Async sink shutdown: the drain timed out, so this event was dropped. Later events are dropped without a report";

    /// <summary>The shutdown lines this pipeline wrote to its failure sink.</summary>
    public static string[] ShutdownFailures(QuickLogResult result) =>
        ((DiagnosticLogFailureSink)result.FailureSink).GetEntries()
            .Where(e => e.Source == "FastPathAsyncSink.Shutdown")
            .Select(e => e.Message)
            .ToArray();

    // A dedicated thread, because a busy pool can delay Task.Run past the
    // pending window and make a missing drain look like a wait. The returned
    // task exists only once the thread runs.
    public static Task RunOnOwnThread(Action action) =>
        RunOnOwnThread(() => { action(); return true; });

    /// <summary>
    /// Wait for the pending window, take <paramref name="look"/>, then open the
    /// gate. All three run on one thread of their own. A continuation after
    /// Task.Delay needs a pool worker, and a busy pool can give it one only
    /// after FastPathAsyncSink.DefaultDrainTimeout has ended the dispose.
    /// </summary>
    public static Task<T> LookThenOpenGate<T>(GatedSink sink, Func<T> look) => RunOnOwnThread(() =>
    {
        try
        {
            Thread.Sleep(PendingWindow);
            return look();
        }
        finally { sink.OpenGate(); }
    });

    private static Task<T> RunOnOwnThread<T>(Func<T> action)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new ManualResetEventSlim(false);
        new Thread(() =>
        {
            started.Set();
            try { completion.SetResult(action()); }
            catch (Exception exception) { completion.SetException(exception); }
        })
        { IsBackground = true }.Start();
        started.Wait(SchedulingBudget).Should().BeTrue("the thread must be running before the test looks at it");
        return completion.Task;
    }

    public static async Task CompletesWithin(this Task task, TimeSpan limit, string because)
    {
        (await Task.WhenAny(task, Task.Delay(limit))).Should().BeSameAs(task, because);
        await task;
    }

    private sealed class GatedSinkProvider(Func<GatedSink> nextSink) : ILogSinkProvider
    {
        public const string Kind = "gated-disposal-test";
        public string SinkKind => Kind;

        public MMP.Herald.ILogger CreateSink(
            LoggingRuntimeSinkDefinition definition,
            ILogLevelRegistry levelRegistry,
            ILogOutputTransformerRegistry transformerRegistry) => nextSink();
    }
}

internal sealed class GatedSink : MMP.Herald.ILogger, IKernelSink, IDisposable
{
    private readonly ManualResetEventSlim _gate = new(false);
    private readonly ManualResetEventSlim _entered = new(false);
    private readonly List<(string Line, int ThreadId)> _delivered = new();
    private int _deliveredWhenDisposed = -1;

    /// <summary>The line the sink rejects with an exception.</summary>
    public string? ThrowOn { get; init; }

    /// <summary>Throw as an audit sink does, so the failure passes through the composite.</summary>
    public bool IsAudit { get; init; }

    public IReadOnlyList<string> Delivered
    {
        get { lock (_delivered) return _delivered.Select(d => d.Line).ToArray(); }
    }

    public int DeliveredWhenDisposed => Volatile.Read(ref _deliveredWhenDisposed);
    public bool IsDisposed => DeliveredWhenDisposed >= 0;

    public int ThreadThatDelivered(string line)
    {
        lock (_delivered) return _delivered.Single(d => d.Line == line).ThreadId;
    }

    public bool WaitUntilEntered(TimeSpan timeout) => _entered.Wait(timeout);
    public void OpenGate() => _gate.Set();

    public void Log(in LogEventBuffer buffer) => Accept(buffer.ToLogEvent());
    public void Log(LogEvent logEvent) => Accept(logEvent);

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
        if (!_gate.Wait(FastAsyncSinkTestRig.SchedulingBudget)) return;
        // The kernel path leaves Message empty and lets the sink render.
        var line = logEvent.MessageTemplate.Replace("{N}", logEvent.GetProperty("N")?.Value?.ToString());
        if (line == ThrowOn) throw Rejection(logEvent);
        lock (_delivered) _delivered.Add((line, Environment.CurrentManagedThreadId));
    }

    private Exception Rejection(LogEvent logEvent)
    {
        var cause = new InvalidOperationException("sink rejected the line");
        return IsAudit ? new AuditLogFailureException(nameof(GatedSink), logEvent, cause) : cause;
    }

    // Records state and leaves the gate usable: a sink that is disposed
    // too early must show up as a failed assertion, not as an exception.
    public void Dispose() =>
        Interlocked.CompareExchange(ref _deliveredWhenDisposed, Delivered.Count, -1);
}
