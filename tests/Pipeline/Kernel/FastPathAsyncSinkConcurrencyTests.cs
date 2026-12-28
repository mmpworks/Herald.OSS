#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Events;
using MMP.Herald.Levels;
using MMP.Herald.OSS.Tests.TestSupport;
using MMP.Herald.Pipeline.Kernel;
using Xunit;

namespace MMP.Herald.OSS.Tests.Pipeline.Kernel;

/// <summary>
/// Several producers on one async sink: no event mixes values from two calls,
/// no accepted event is lost or doubled, and accepted plus dropped equals sent.
/// </summary>
public sealed class FastPathAsyncSinkConcurrencyTests
{
    private const int Producers = 4;
    private const int PerProducer = 5_000;
    private const int Total = Producers * PerProducer;

    // Capacity 16 keeps the queue full most of the time, so accepts and drops
    // interleave. The run does not require drops: a fast drain may take them all.
    // Capacity Total leaves room for every event.
    [Theory]
    [InlineData(16, 4)]
    [InlineData(16, 12)]
    [InlineData(Total, 4)]
    [InlineData(Total, 12)]
    public async Task Concurrent_events_arrive_whole_and_are_all_accounted_for(int capacity, int arity)
    {
        var inner = new RecordingKernelSink();
        await using var async = new FastPathAsyncSink(inner, capacity);

        using var start = new Barrier(Producers);
        var threads = Enumerable.Range(0, Producers).Select(producer => new Thread(() =>
        {
            start.SignalAndWait();
            for (var i = 0; i < PerProducer; i++) Send(async, Stamp(producer * PerProducer + i, arity));
        })).ToArray();
        foreach (var thread in threads) thread.Start();
        foreach (var thread in threads) thread.Join();
        (await async.DrainAsync(TimeSpan.FromSeconds(60))).Should().BeTrue();

        (async.WrittenCount + async.DroppedCount).Should().Be(Total);
        inner.Events.Should().HaveCount((int)async.WrittenCount, "an accepted event reaches the sink once");
        async.DrainErrorCount.Should().Be(0);
        if (capacity == Total) async.DroppedCount.Should().Be(0, "the queue had room for every event");

        var seen = new HashSet<int>();
        foreach (var received in inner.Events)
        {
            var stamp = (int)received.Properties[0].Value!;
            if (!seen.Add(stamp)) Assert.Fail($"Event {stamp} arrived twice.");
            if (!Matches(received, Stamp(stamp, arity)))
                Assert.Fail($"Event {stamp} arrived with values from another event: {string.Join("; ", received.Properties)}");
        }
    }

    // A parked drain makes the split between accepted and dropped exact.
    [Fact]
    public async Task Events_dropped_on_a_full_queue_leave_the_queued_events_intact()
    {
        const int capacity = 4, sent = 20;
        using var release = new ManualResetEventSlim(false);
        using var parked = new ManualResetEventSlim(false);
        var inner = new ParkedRecordingSink(parked, release);
        await using var async = new FastPathAsyncSink(inner, capacity);

        Send(async, Stamp(0, 4));
        parked.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
        for (var i = 1; i < sent; i++) Send(async, Stamp(i, 4));
        release.Set();
        (await async.DrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();

        async.WrittenCount.Should().Be(1 + capacity);
        async.DroppedCount.Should().Be(sent - 1 - capacity);
        inner.Events.Should().HaveCount(1 + capacity);
        for (var i = 0; i < inner.Events.Count; i++)
            Matches(inner.Events[i], Stamp(i, 4)).Should().BeTrue("event {0} was queued before the drops began", i);
    }

    // Every value derives from one number, across 8-byte, 16-byte, and
    // reference slots, so a slot from another event cannot go unnoticed.
    private static LogPropertyCompact[] Stamp(int stamp, int arity)
    {
        var slots = new LogPropertyCompact[arity];
        for (var i = 0; i < arity; i++)
        {
            slots[i] = (i % 4) switch
            {
                0 => LogPropertyCompact.From("p" + i, stamp + i),
                1 => LogPropertyCompact.From("p" + i, new Guid(stamp, 0, 0, 0, 0, 0, 0, (byte)(stamp >> 24), (byte)(stamp >> 16), (byte)(stamp >> 8), (byte)stamp)),
                2 => LogPropertyCompact.From("p" + i, stamp * 0.5),
                _ => LogPropertyCompact.From("p" + i, "s" + stamp),
            };
        }
        return slots;
    }

    private static bool Matches(LogEvent received, LogPropertyCompact[] sent)
    {
        if (received.Properties.Count != sent.Length) return false;
        for (var i = 0; i < sent.Length; i++)
        {
            if (received.Properties[i].Name != sent[i].Name) return false;
            if (!Equals(received.Properties[i].Value, sent[i].Value)) return false;
        }
        return true;
    }

    private static void Send(FastPathAsyncSink sink, LogPropertyCompact[] slots)
    {
        var buffer = new LogEventBuffer(
            DateTimeOffset.UnixEpoch, KnownLogLevels.Information, LogCategory.App,
            "t", string.Empty, (ReadOnlySpan<LogPropertyCompact>)slots);
        sink.Log(in buffer);
    }

    private sealed class ParkedRecordingSink(ManualResetEventSlim parked, ManualResetEventSlim release)
        : RecordingSinkBase, ILogger, IKernelSink
    {
        public void Log(in LogEventBuffer buffer)
        {
            parked.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            Add(buffer.ToLogEvent());
        }

        public void Log(LogEvent logEvent) => throw new InvalidOperationException("Expected the buffer.");
    }
}
