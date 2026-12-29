#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MMP.Herald.Events;
using MMP.Herald.OSS.Tests.TestSupport;
using MMP.Herald.Pipeline;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Quick;
using Xunit;

namespace MMP.Herald.OSS.Tests.Pipeline;

/// <summary>
/// The rule: once the engine has started, Herald adds no memory per line. The
/// recorder used to add 640 bytes for a held line and 744 for a written one.
/// </summary>
public sealed class FlightRecorderMemoryTests
{
    // Copies what it needs and allocates nothing for the lines it only counts.
    private sealed class Sink : ILogger, IKernelSink
    {
        public int Count;
        public bool Keep;
        public Action<LogEventCopy>? OnLine;
        public List<string> Lines { get; } = [];
        public List<LogEvent> Events { get; } = [];

        public void Log(in LogEventBuffer buffer)
        {
            Interlocked.Increment(ref Count);
            if (!Keep) return;
            var text = KernelBufferAdapter.MaterializeAndRender(in buffer).Message;
            lock (Lines) Lines.Add(text);
            OnLine?.Invoke(new LogEventCopy(text));
        }

        public void Log(LogEvent logEvent)
        {
            Interlocked.Increment(ref Count);
            if (!Keep) return;
            lock (Lines)
            {
                Lines.Add(logEvent.Message);
                Events.Add(logEvent);
            }
        }

        public ValueTask LogAsync(LogEvent logEvent, CancellationToken cancellationToken = default)
        {
            Log(logEvent);
            return default;
        }
    }

    private readonly record struct LogEventCopy(string Text);

    private static (StructuredLogger Log, Sink Sink) Build(int size = 200, bool keep = false)
    {
        var sink = new Sink { Keep = keep };
        var log = QuickLogBuilder.Create().WithKernelTestSink(sink).WithMinimumLevel("information")
            .WithFlightRecorder(bufferSize: size).BuildAndCommit().Logger;
        return (log, sink);
    }

    [Fact]
    public void Held_lines_add_no_memory()
    {
        var (log, sink) = Build();

        Assert.Equal(0, AllocationProbe.BytesPerIteration(() => log.Debug(LogCategory.App, "none")));
        Assert.Equal(0, AllocationProbe.BytesPerIteration(() => log.Debug(LogCategory.App, "one {A}", 1)));
        Assert.Equal(0, AllocationProbe.BytesPerIteration(() => log.Debug(LogCategory.App, "two {A} {B}", 1, "x")));
        Assert.Equal(0, AllocationProbe.BytesPerIteration(() => log.Debug(LogCategory.App, "six {A} {B} {C} {D} {E} {F}", 1, 2, 3, 4, 5, 6)));
        Assert.Equal(0, sink.Count);
    }

    [Fact]
    public void Written_lines_add_no_memory_while_the_recorder_is_on()
    {
        var (log, sink) = Build();

        Assert.Equal(0, AllocationProbe.BytesPerIteration(() => log.Information(LogCategory.App, "two {A} {B}", 1, 2)));
        Assert.True(sink.Count > 0);
    }

    [Fact]
    public void Replaying_adds_no_memory()
    {
        var (log, sink) = Build(size: 20);

        var bytes = AllocationProbe.BytesPerIteration(() =>
        {
            for (var i = 0; i < 20; i++) log.Debug(LogCategory.App, "held {A} {B}", i, "x");
            log.Error(LogCategory.App, "boom {A}", 1);
        }, warmupIterations: 2_000, measuredIterations: 5_000);

        Assert.Equal(0, bytes);
        Assert.Equal(7_000 * 21, sink.Count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(500)]
    public void The_number_of_slots_can_be_changed(int size)
    {
        var (log, sink) = Build(size, keep: true);

        for (var i = 0; i < 600; i++) log.Debug(LogCategory.App, "d {N}", i);
        log.Error(LogCategory.App, "boom");

        var expected = Enumerable.Range(600 - size, size).Select(i => $"d {i}").Append("boom");
        Assert.Equal(expected, sink.Lines);
    }

    [Fact]
    public void A_reused_slot_shows_only_its_newest_line()
    {
        var (log, sink) = Build(size: 1, keep: true);

        log.Debug(LogCategory.App, "six {A} {B} {C} {D} {E} {F}", 1, 2, 3, 4, 5, 6);
        log.Debug(LogCategory.App, "one {A}", 7);
        log.Error(LogCategory.App, "boom");

        Assert.Equal(["one 7", "boom"], sink.Lines);
    }

    private sealed class Cart
    {
        public int Items;
        public override string ToString() => $"{Items} items";
    }

    [Fact]
    public void An_object_that_changes_later_replays_as_it_was()
    {
        var (log, sink) = Build(keep: true);
        var cart = new Cart { Items = 1 };

        log.Debug(LogCategory.App, "cart {Cart}", cart);
        cart.Items = 99;
        log.Error(LogCategory.App, "boom");

        Assert.Equal(["cart 1 items", "boom"], sink.Lines);
    }

    [Fact]
    public void One_error_replays_lines_from_both_routes_in_order()
    {
        var (log, sink) = Build(keep: true);
        var child = log.ForContext(new Dictionary<string, object?> { ["Order"] = "7" });

        log.Debug(LogCategory.App, "first");
        child.Debug(LogCategory.App, "second");
        log.Debug(LogCategory.App, "third");
        log.Error(LogCategory.App, "boom");
        child.Debug(LogCategory.App, "fourth");
        log.Debug(LogCategory.App, "fifth");
        child.Error(LogCategory.App, "again");

        Assert.Equal(["first", "second", "third", "boom", "fourth", "fifth", "again"], sink.Lines);
    }

    [Fact]
    public void A_sink_that_logs_an_error_during_a_replay_does_not_hang_or_lose_lines()
    {
        var (log, sink) = Build(keep: true);
        sink.OnLine = line => { if (line.Text == "a") log.Error(LogCategory.App, "from sink"); };

        log.Debug(LogCategory.App, "a");
        log.Debug(LogCategory.App, "b");
        log.Error(LogCategory.App, "boom");

        Assert.Equal(["a", "from sink", "b", "boom"], sink.Lines);
    }

    private sealed class Customer
    {
        public string Name = "Ann";
        public string Password = "hunter2";
        public override string ToString() => $"{Name}/{Password}";
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_destructuring_rule_still_hides_what_it_hides(bool shownAtOnce)
    {
        var sink = new Sink { Keep = true };
        var log = QuickLogBuilder.Create().WithKernelTestSink(sink).WithMinimumLevel("information")
            .Destructure<Customer>(c => new { c.Name }).WithFlightRecorder().BuildAndCommit().Logger;

        if (shownAtOnce) log.Information(LogCategory.App, "who {@C}", new Customer());
        else log.Debug(LogCategory.App, "who {@C}", new Customer());
        log.Error(LogCategory.App, "boom");

        Assert.Equal(2, sink.Lines.Count);
        Assert.Contains("Ann", sink.Lines[0], StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", sink.Lines[0], StringComparison.Ordinal);
    }

    private sealed class Broken
    {
        public override string ToString() => throw new InvalidOperationException("no text");
    }

    [Fact]
    public void A_value_that_cannot_make_its_text_does_not_break_the_caller()
    {
        var (log, sink) = Build(keep: true);

        log.Debug(LogCategory.App, "bad {B}", new Broken());
        log.Error(LogCategory.App, "boom");

        Assert.Equal(2, sink.Lines.Count);
    }

    private struct Box(List<int> items)
    {
        public override readonly string ToString() => string.Join(",", items);
    }

    [Fact]
    public void A_struct_around_a_list_replays_as_it_was()
    {
        var (log, sink) = Build(keep: true);
        var items = new List<int> { 1 };

        log.Debug(LogCategory.App, "list {L}", new Box(items));
        items.Add(2);
        log.Error(LogCategory.App, "boom");

        Assert.Equal("list 1", sink.Lines[0]);
    }

    [Fact]
    public void Held_lines_keep_their_tenant_and_scope()
    {
        var (log, sink) = Build(keep: true);

        using (HeraldTenantScope.Push("acme"))
        using (log.BeginScope(new Dictionary<string, object?> { ["Order"] = "7" }))
        {
            log.Debug(LogCategory.App, "held {A}", 1);
        }
        log.Error(LogCategory.App, "boom");

        var held = Assert.Single(sink.Events, e => e.Message == "held 1");
        Assert.Equal("acme", held.TenantId, ignoreCase: true);
        Assert.Equal("7", held.Context["Order"]);
    }

    [Fact]
    public void An_audit_line_is_written_at_once()
    {
        var (log, sink) = Build(keep: true);

        using (log.BeginScope(new Dictionary<string, object?> { ["audit"] = "true" }))
        {
            log.Debug(LogCategory.App, "audited");
        }

        Assert.Equal(["audited"], sink.Lines);
    }

    [Fact]
    public void Fast_sampling_never_discards_the_error_that_triggers_a_replay()
    {
        var sink = new Sink { Keep = true };
        var log = QuickLogBuilder.Create().WithKernelTestSink(sink).WithMinimumLevel("information")
            .WithFastSampling(2).WithFlightRecorder().BuildAndCommit().Logger;

        log.Debug(LogCategory.App, "a");
        log.Debug(LogCategory.App, "b");
        log.Error(LogCategory.App, "boom");

        Assert.Equal(["a", "b", "boom"], sink.Lines);
    }

    [Fact]
    public void An_emptied_ring_keeps_nothing_reachable()
    {
        var (log, _) = Build(size: 4);
        var category = HoldAndTrigger(log);

        for (var i = 0; i < 10 && category.IsAlive; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }

        Assert.False(category.IsAlive);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference HoldAndTrigger(StructuredLogger log)
    {
        var name = new string('c', 5000);
        log.Debug(new LogCategory(name), "held");
        log.Error(LogCategory.App, "boom");
        return new WeakReference(name);
    }

    [Fact]
    public async Task Fast_async_output_keeps_the_recorder()
    {
        var sink = new Sink { Keep = true };
        var result = QuickLogBuilder.Create().WithKernelTestSink(sink).WithMinimumLevel("information")
            .WithFlightRecorder().WithFastAsyncSink().BuildAndCommit();

        result.Logger.Debug(LogCategory.App, "held");
        await Task.Delay(150);
        Assert.Empty(sink.Lines);
        result.Logger.Error(LogCategory.App, "boom");

        for (var i = 0; i < 100 && Volatile.Read(ref sink.Count) < 2; i++) await Task.Delay(20);
        lock (sink.Lines) Assert.Equal(["held", "boom"], sink.Lines);
    }

    [Fact]
    public void Many_threads_lose_and_repeat_nothing()
    {
        const int threads = 8, perThread = 20_000;
        var (log, sink) = Build(size: threads * perThread, keep: true);

        // Own threads, never pool workers: this runs for seconds, and the tests
        // beside it need the pool to empty their queues before a close gives up.
        Exception? failure = null;
        var writers = Enumerable.Range(0, threads).Select(t => new Thread(() =>
        {
            try
            {
                for (var i = 0; i < perThread; i++)
                {
                    log.Debug(LogCategory.App, "{T}-{I}", t, i);
                    if (i % 1000 == 999) log.Error(LogCategory.App, "boom");
                }
            }
            catch (Exception exception) { Volatile.Write(ref failure, exception); }
        })).ToArray();
        foreach (var writer in writers) writer.Start();
        foreach (var writer in writers) writer.Join();
        Assert.Null(failure);
        log.Error(LogCategory.App, "boom");

        var held = sink.Lines.Where(l => l != "boom").ToArray();
        Assert.Equal(threads * perThread, held.Length);
        Assert.Equal(held.Length, held.Distinct().Count());
    }
}
