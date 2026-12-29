#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MMP.Herald.Configuration.Runtime;
using MMP.Herald.Events;
using MMP.Herald.Levels;
using MMP.Herald.Output.Rendering;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Routing;
using MMP.Herald.Services;
using MMP.Herald.Templating;

namespace MMP.Herald.OSS.Tests.TestSupport;

/// <summary>Thread-safe store of received events with a bounded wait.</summary>
public abstract class RecordingSinkBase
{
    private readonly List<LogEvent> _events = new();

    public IReadOnlyList<LogEvent> Events
    {
        get { lock (_events) return _events.ToArray(); }
    }

    protected void Add(LogEvent logEvent)
    {
        lock (_events)
        {
            _events.Add(logEvent);
            Monitor.PulseAll(_events);
        }
    }

    public IReadOnlyList<LogEvent> WaitFor(int count)
    {
        var deadline = Environment.TickCount64 + 30_000;
        lock (_events)
        {
            while (_events.Count < count)
            {
                var left = deadline - Environment.TickCount64;
                if (left <= 0 || !Monitor.Wait(_events, (int)left))
                    throw new TimeoutException($"{_events.Count} of {count} events reached the sink.");
            }
            return _events.ToArray();
        }
    }
}

/// <summary>
/// Kernel sink that keeps each event. It copies through
/// <see cref="LogEventBuffer.ToLogEvent"/>, the public call that reads whichever
/// property span the event carries, so a test built on it does not depend on
/// which span the async route fills.
/// </summary>
public sealed class RecordingKernelSink : RecordingSinkBase, ILogger, IKernelSink, ILogSinkProvider
{
    public string SinkKind => KnownSinkKinds.Null;

    public ILogger CreateSink(
        LoggingRuntimeSinkDefinition definition,
        ILogLevelRegistry levelRegistry,
        ILogOutputTransformerRegistry transformerRegistry) => this;

    public void Log(in LogEventBuffer buffer) => Add(buffer.ToLogEvent());

    public void Log(LogEvent logEvent) =>
        throw new InvalidOperationException("A kernel sink must get the buffer, not a heap event.");
}

/// <summary>Sink without the kernel interface: it gets a heap event from the drain.</summary>
public sealed class RecordingLegacySink : RecordingSinkBase, ILogger
{
    public void Log(LogEvent logEvent) => Add(logEvent);
}

/// <summary>
/// One property reduced to text that keeps what plain equality hides: the CLR
/// type, the bits of a double, the scale of a decimal, the kind of a DateTime,
/// and the offset of a DateTimeOffset.
/// </summary>
public sealed record ExactProperty(string Name, string Value, string CaptureMode, string? Format, bool IsSilent)
{
    public static ExactProperty From(LogProperty p) =>
        new(p.Name, Describe(p.Value), p.CaptureModeOrDefault.Value, p.Format, p.IsSilent);

    public static ExactProperty[] From(LogEvent e) => e.Properties.Select(From).ToArray();

    public static string Describe(object? value) => value switch
    {
        null => "null",
        double d => $"Double:{BitConverter.DoubleToInt64Bits(d):X16}",
        float f => $"Single:{BitConverter.SingleToInt32Bits(f):X8}",
        decimal m => $"Decimal:{string.Join(",", decimal.GetBits(m).Select(static b => b.ToString("X8")))}",
        DateTime t => $"DateTime:{t.Ticks}:{t.Kind}",
        DateTimeOffset o => $"DateTimeOffset:{o.Ticks}:{o.Offset.Ticks}",
        TimeSpan s => $"TimeSpan:{s.Ticks}",
        _ => $"{value.GetType().Name}:{value}",
    };
}
