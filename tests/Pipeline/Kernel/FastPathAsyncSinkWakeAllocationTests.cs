#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Events;
using MMP.Herald.Levels;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Templating;
using Xunit;

namespace MMP.Herald.OSS.Tests.Pipeline.Kernel;

/// <summary>
/// Pins the cost of putting the drain to sleep and waking it for one event. An
/// application that logs a few lines at a time pays it on almost every line.
///
/// <para>
/// The drain resumes on any pool thread, so the reading is the process-wide
/// counter. The collection runs alone for that reason, and the result is the
/// median of several rounds.
/// </para>
/// </summary>
[Collection(nameof(FastPathAsyncSinkWakeAllocationTests))]
[CollectionDefinition(nameof(FastPathAsyncSinkWakeAllocationTests), DisableParallelization = true)]
public sealed class FastPathAsyncSinkWakeAllocationTests
{
    private const int WakesPerRound = 1_000;
    private const int Rounds = 5;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    // The smallest .NET object is 3 pointers. A reading under that is less than
    // one object per wake-up, and leaves room for a stray background allocation.
    private static int SmallestObjectBytes => 3 * IntPtr.Size;

    [Fact]
    public async Task A_drain_that_sleeps_between_events_allocates_less_than_one_object_per_wake_up()
    {
        var inner = new CountingSink();
        await using var sink = new FastPathAsyncSink(inner);
        for (var i = 0; i < WakesPerRound; i++) WakeOnce(sink, inner);

        var perWake = new double[Rounds];
        for (var round = 0; round < Rounds; round++)
        {
            var before = GC.GetTotalAllocatedBytes(precise: true);
            for (var i = 0; i < WakesPerRound; i++) WakeOnce(sink, inner);
            perWake[round] = (double)(GC.GetTotalAllocatedBytes(precise: true) - before) / WakesPerRound;
        }
        Array.Sort(perWake);

        inner.Count.Should().Be((Rounds + 1) * WakesPerRound, "a reading only counts when every event arrived");
        perWake[Rounds / 2].Should().BeLessThan(SmallestObjectBytes,
            "a wake-up must not allocate; the rounds read {0} B", string.Join(", ", perWake));
    }

    // Returns only when the drain is asleep again. Each wake-up is one pool work
    // item, and that item completes when the drain gives its thread back, so the
    // next event cannot reach a drain that is still awake.
    private static void WakeOnce(FastPathAsyncSink sink, CountingSink inner)
    {
        var delivered = inner.Count + 1;
        var completed = ThreadPool.CompletedWorkItemCount;
        var buffer = new LogEventBuffer(
            DateTimeOffset.UnixEpoch, KnownLogLevels.Information, LogCategory.App,
            "t", string.Empty, ReadOnlySpan<LogPropertyCompact>.Empty);
        sink.Log(in buffer);

        var deadline = Environment.TickCount64 + (long)Timeout.TotalMilliseconds;
        var spin = new SpinWait();
        while (inner.Count < delivered || ThreadPool.CompletedWorkItemCount == completed)
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException("The drain did not deliver the event and go back to sleep.");
            spin.SpinOnce(sleep1Threshold: -1);
        }
    }

    private sealed class CountingSink : ILogger, IKernelSink
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public void Log(in LogEventBuffer buffer) => Interlocked.Increment(ref _count);
        public void Log(LogEvent logEvent) => throw new InvalidOperationException("Expected the buffer.");
    }
}
