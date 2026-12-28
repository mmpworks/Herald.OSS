#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Events;
using MMP.Herald.Failures;
using MMP.Herald.Levels;
using MMP.Herald.Pipeline;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Templating;
using Xunit;

namespace MMP.Herald.OSS.Tests.Pipeline.Kernel;

/// <summary>
/// The async sink reuses its envelopes. These tests cover what reuse can break:
/// data left over from an earlier event, and an envelope that goes back too early.
/// </summary>
public class FastPathAsyncSinkReuseTests
{
    private static readonly DateTimeOffset At = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private static LogEventBuffer Compact(string source, params LogPropertyCompact[] properties) =>
        new(At, KnownLogLevels.Information, LogCategory.App, "t", "", properties, null, source);

    private static LogEventBuffer Full(string source, params LogProperty[] properties) =>
        new(At, KnownLogLevels.Information, LogCategory.App, "t", "", properties, null, source);

    [Fact]
    public async Task Each_shape_and_width_arrives_alone_when_one_envelope_carries_them_in_turn()
    {
        var inner = new Recorder();
        await using var sink = new FastPathAsyncSink(inner);

        // One event in flight at a time, so every event uses the same envelope.
        foreach (var width in new[] { 3, 0, 40, 1, 9, 8, 16, 17, 2 })
        {
            var compact = Enumerable.Range(0, width).Select(i => LogPropertyCompact.From("c" + i, i)).ToArray();
            var c = Compact("compact", compact);
            sink.Log(in c);
            inner.Next().Should().Equal(compact.Select(p => $"{p.Name}={p.Value}"), "compact, width {0}", width);

            var full = Enumerable.Range(0, width).Select(i => new LogProperty("f" + i, "v" + i, null, "F2")).ToArray();
            var f = Full("full", full);
            sink.Log(in f);
            inner.Next().Should().Equal(full.Select(p => $"{p.Name}={p.Value}:F2"), "full, width {0}", width);
        }
    }

    [Fact]
    public async Task A_failed_forward_reports_its_own_event_and_the_next_event_is_intact()
    {
        var inner = new Recorder { ThrowOnce = true };
        var failures = new Failures();
        await using var sink = new FastPathAsyncSink(inner, failureSink: failures);

        var bad = Compact("first", LogPropertyCompact.From("A", 1));
        sink.Log(in bad);
        var good = Compact("second", LogPropertyCompact.From("B", 2));
        sink.Log(in good);

        inner.Next().Should().Equal("B=2");
        failures.Sources.Should().Equal("first");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(40)]
    public async Task An_idle_sink_keeps_no_object_from_a_delivered_event(int width)
    {
        var inner = new Recorder();
        await using var sink = new FastPathAsyncSink(inner);

        var compact = SendCompact(sink, width);
        inner.Next();
        var full = SendFull(sink, width);
        inner.Next();

        // Next() returns inside the sink call; the envelope is cleared after it.
        SpinWait.SpinUntil(() =>
        {
            GC.Collect();
            return !compact.IsAlive && !full.IsAlive;
        }, TimeSpan.FromSeconds(5)).Should().BeTrue("the pool must not hold a caller's object");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference SendCompact(FastPathAsyncSink sink, int width)
    {
        var value = new object();
        var buffer = Compact("c", Enumerable.Range(0, width).Select(i => LogPropertyCompact.From("p" + i, value)).ToArray());
        sink.Log(in buffer);
        return new WeakReference(value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference SendFull(FastPathAsyncSink sink, int width)
    {
        var value = new object();
        var buffer = Full("f", Enumerable.Range(0, width).Select(i => new LogProperty("p" + i, value)).ToArray());
        sink.Log(in buffer);
        return new WeakReference(value);
    }

    [Fact]
    public async Task A_lazy_factory_that_logs_to_the_same_sink_does_not_mix_the_two_events()
    {
        var inner = new Recorder();
        await using var sink = new FastPathAsyncSink(inner);

        Func<object?> logsInside = () =>
        {
            var nested = Compact("nested", LogPropertyCompact.From("N", 1), LogPropertyCompact.From("M", 2));
            sink.Log(in nested);
            return "outer";
        };
        var buffer = Compact("outer", LogPropertyCompact.From("L", logsInside), LogPropertyCompact.From("Z", 9));
        sink.Log(in buffer);

        inner.Next().Should().Equal("N=1", "M=2");
        inner.Next().Should().Equal("L=outer", "Z=9");
    }

    private sealed class Recorder : ILogger, IKernelSink
    {
        private readonly System.Collections.Concurrent.BlockingCollection<string[]> _events = new();
        public bool ThrowOnce { get; set; }

        public string[] Next() => _events.TryTake(out var e, TimeSpan.FromSeconds(10))
            ? e : throw new TimeoutException("No event reached the sink.");

        public void Log(in LogEventBuffer buffer)
        {
            if (ThrowOnce)
            {
                ThrowOnce = false;
                throw new InvalidOperationException("sink failed");
            }
            var seen = new List<string>();
            foreach (ref readonly var p in buffer.CompactProperties) seen.Add($"{p.Name}={p.Value}");
            foreach (ref readonly var p in buffer.Properties) seen.Add($"{p.Name}={p.Value}:{p.Format}");
            _events.Add(seen.ToArray());
        }

        public void Log(LogEvent logEvent) => throw new InvalidOperationException("Expected the buffer.");
    }

    private sealed class Failures : ILogFailureSink
    {
        public List<string?> Sources { get; } = new();
        public void ReportFailure(LogEvent logEvent, Exception exception, string source) => Sources.Add(logEvent.GenSource);
    }
}
