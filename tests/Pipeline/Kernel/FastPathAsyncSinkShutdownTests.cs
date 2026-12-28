#nullable enable

using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Events;
using MMP.Herald.Levels;
using MMP.Herald.OSS.Tests.TestSupport;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Templating;
using Xunit;

namespace MMP.Herald.OSS.Tests.Pipeline.Kernel;

/// <summary>
/// How the drain ends, and that each envelope goes back to the pool once.
/// </summary>
public sealed class FastPathAsyncSinkShutdownTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task DrainAsync_flushes_every_queued_event_in_order()
    {
        const int queued = 100;
        using var inner = new GatedSink();
        await using var sink = new FastPathAsyncSink(inner);

        SendBehindGate(sink, inner, queued);
        inner.Open();

        (await sink.DrainAsync(Timeout)).Should().BeTrue();
        Stamps(inner).Should().Equal(Enumerable.Range(0, queued + 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_sleeping_drain_ends_when_the_sink_shuts_down(bool dispose)
    {
        using var inner = new GatedSink();
        inner.Open();
        var sink = new FastPathAsyncSink(inner);
        Send(sink, 0);
        inner.WaitFor(1);
        await Task.Delay(50); // the drain goes back to sleep on the empty queue

        if (dispose) await sink.DisposeAsync().AsTask().WaitAsync(FastPathAsyncSink.DefaultDrainTimeout / 2);
        (await sink.DrainAsync(FastPathAsyncSink.DefaultDrainTimeout / 2)).Should().BeTrue();
    }

    // The cancel in DisposeAsync does not cut a backlog off: the drain delivers
    // what was accepted, and DisposeAsync returns after it.
    [Fact]
    public async Task DisposeAsync_after_a_drain_time_out_delivers_the_backlog_and_returns()
    {
        const int queued = 20;
        using var inner = new GatedSink();
        var sink = new FastPathAsyncSink(inner);
        SendBehindGate(sink, inner, queued);

        var dispose = sink.DisposeAsync().AsTask();
        SpinWait.SpinUntil(() => CancelRequested(sink), Timeout).Should().BeTrue("the drain time-out must have passed");
        dispose.IsCompleted.Should().BeFalse("the inner sink still holds the first event");
        inner.Open();
        await dispose.WaitAsync(Timeout);

        Stamps(inner).Should().Equal(Enumerable.Range(0, queued + 1));
    }

    // An envelope returned twice would carry two queued events at one time, and
    // the later one would overwrite the earlier one.
    [Fact]
    public async Task Envelopes_from_delivered_and_failed_events_go_back_to_the_pool_once()
    {
        const int queued = 20;
        using var inner = new GatedSink();
        await using var sink = new FastPathAsyncSink(inner);

        inner.Throw = true;
        SendBehindGate(sink, inner, queued);
        inner.Open();
        SpinWait.SpinUntil(() => sink.DrainErrorCount == queued + 1, Timeout).Should().BeTrue();

        inner.Throw = false;
        for (var round = 0; round < 2; round++)
        {
            inner.Close();
            SendBehindGate(sink, inner, queued);
            inner.Open();
            inner.WaitFor((round + 1) * (queued + 1));
        }

        Stamps(inner).Should().Equal(Enumerable.Range(0, queued + 1).Concat(Enumerable.Range(0, queued + 1)));
        sink.DrainErrorCount.Should().Be(queued + 1);
    }

    // The first event holds the drain inside the inner sink, so the rest are
    // still in the queue when this returns.
    private static void SendBehindGate(FastPathAsyncSink sink, GatedSink inner, int queued)
    {
        Send(sink, 0);
        inner.WaitUntilEntered();
        for (var i = 1; i <= queued; i++) Send(sink, i);
    }

    private static void Send(FastPathAsyncSink sink, int stamp)
    {
        LogPropertyCompact[] slots = [LogPropertyCompact.From("Stamp", stamp)];
        var buffer = new LogEventBuffer(
            DateTimeOffset.UnixEpoch, KnownLogLevels.Information, LogCategory.App,
            "t", string.Empty, (ReadOnlySpan<LogPropertyCompact>)slots);
        sink.Log(in buffer);
    }

    private static int[] Stamps(GatedSink inner) =>
        inner.Events.Select(static e => (int)e.Properties[0].Value!).ToArray();

    // The sink has no public sign that it cancelled. A fixed delay would let the
    // test open the gate too early on a slow machine and prove nothing.
    private static bool CancelRequested(FastPathAsyncSink sink) =>
        ((CancellationTokenSource)typeof(FastPathAsyncSink)
            .GetField("_cts", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(sink)!).IsCancellationRequested;

    private sealed class GatedSink : RecordingSinkBase, ILogger, IKernelSink, IDisposable
    {
        private readonly ManualResetEventSlim _open = new(false);
        private readonly ManualResetEventSlim _entered = new(false);

        public volatile bool Throw;

        public void Open() => _open.Set();

        public void Close()
        {
            _entered.Reset();
            _open.Reset();
        }

        public void WaitUntilEntered() => _entered.Wait(Timeout).Should().BeTrue("the drain must reach the sink");

        public void Log(in LogEventBuffer buffer)
        {
            _entered.Set();
            _open.Wait(Timeout);
            if (Throw) throw new InvalidOperationException("sink failed");
            Add(buffer.ToLogEvent());
        }

        public void Log(LogEvent logEvent) => throw new InvalidOperationException("Expected the buffer.");

        public void Dispose() => _open.Set();
    }
}
