#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Events;
using MMP.Herald.Formatting;
using MMP.Herald.Levels;
using MMP.Herald.Pipeline.Kernel;
using Xunit;

namespace MMP.Herald.OSS.Tests.Pipeline.Kernel;

/// <summary>
/// DESIGN DECISION, kept apart from the other async-sink tests on purpose.
///
/// <para>
/// These two tests ask for more than equal values. They say a kernel sink cannot
/// tell the async route from the sync route: it sees the same
/// <see cref="LogPropertyKind"/> tags, and <see cref="Utf8JsonFormatter"/> writes
/// the same bytes. That holds only if the drain hands over compact slots. If the
/// drain is meant to hand over full records, these tests describe a contract the
/// library does not offer, and they should be removed with that reason given.
/// </para>
/// </summary>
public sealed class FastPathAsyncSinkRouteParityTests
{
    private static readonly LogPropertyCompact[] OneOfEachInlineKind =
    [
        LogPropertyCompact.From("Int32", 42),
        LogPropertyCompact.From("Int64", 42L),
        LogPropertyCompact.From("Double", 4.25),
        LogPropertyCompact.From("Boolean", true),
        LogPropertyCompact.From("DateTime", DateTime.UnixEpoch),
        LogPropertyCompact.From("TimeSpan", TimeSpan.FromSeconds(90)),
        LogPropertyCompact.From("Guid", new Guid("6f9619ff-8b86-d011-b42d-00cf4fc964ff")),
        LogPropertyCompact.From("Decimal", 1.10m),
        LogPropertyCompact.From("DateTimeOffset", DateTimeOffset.UnixEpoch),
        LogPropertyCompact.From("String", "text"),
        LogPropertyCompact.From<object?>("Null", null),
    ];

    [Fact]
    public async Task Kernel_sink_sees_the_same_kind_tags_on_both_routes()
    {
        foreach (var slot in OneOfEachInlineKind)
        {
            var (sync, async) = await BothRoutes(slot);
            async.Kinds.Should().Equal(sync.Kinds, "slot {0}", slot.Name);
        }
    }

    [Fact]
    public async Task Json_formatter_writes_the_same_bytes_on_both_routes()
    {
        foreach (var slot in OneOfEachInlineKind)
        {
            var (sync, async) = await BothRoutes(slot);
            async.Json.Should().Be(sync.Json, "slot {0}", slot.Name);
        }
    }

    private static async Task<(FormattingSink Sync, FormattingSink Async)> BothRoutes(LogPropertyCompact slot)
    {
        var sync = new FormattingSink();
        Send(sync, slot);

        var viaAsync = new FormattingSink();
        await using var wrapper = new FastPathAsyncSink(viaAsync);
        Send(wrapper, slot);
        (await wrapper.DrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();
        return (sync, viaAsync);
    }

    private static void Send(IKernelSink sink, LogPropertyCompact slot)
    {
        var slots = new[] { slot };
        var buffer = new LogEventBuffer(
            DateTimeOffset.UnixEpoch, KnownLogLevels.Information, LogCategory.App,
            "t", string.Empty, (ReadOnlySpan<LogPropertyCompact>)slots);
        sink.Log(in buffer);
    }

    private sealed class FormattingSink : ILogger, IKernelSink
    {
        private static readonly Utf8JsonFormatter Formatter = new(LogLevelRegistry.CreateDefault());

        public List<LogPropertyKind> Kinds { get; } = [];
        public string? Json { get; private set; }

        public void Log(in LogEventBuffer buffer)
        {
            foreach (ref readonly var slot in buffer.CompactProperties) Kinds.Add(slot.Kind);
            var output = new ArrayBufferWriter<byte>();
            Formatter.Format(in buffer, output);
            Json = Encoding.UTF8.GetString(output.WrittenSpan);
        }

        public void Log(LogEvent logEvent) => throw new InvalidOperationException("Expected the buffer.");
    }
}
