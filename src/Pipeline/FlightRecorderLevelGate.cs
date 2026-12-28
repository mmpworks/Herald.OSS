#nullable enable

using MMP.Herald.Configuration;
using MMP.Herald.Events;
using MMP.Herald.Filters;
using MMP.Herald.Levels;

namespace MMP.Herald.Pipeline;

/// <summary>
/// Sorts an event into one of three outcomes for a pipeline that has a flight
/// recorder: show it now, hold it for the next trigger, or discard it.
///
/// <para>
/// The recorder owns the level decision because replayed events are, by
/// definition, below the level that normally passes. A level filter after the
/// recorder would discard them a second time. Every other filter (sampling,
/// custom predicates) stays in the filtering step and still sees replayed events.
/// </para>
/// </summary>
internal sealed class FlightRecorderLevelGate
{
    private readonly ILogLevelRegistry _registry;
    private readonly ILogFilter _levelFilter;
    private readonly LogLevel? _shownFrom;
    private readonly LogLevel _triggerLevel;
    private Kernel.FastPathDynamicLevel? _liveLevel;

    private FlightRecorderLevelGate(
        ILogLevelRegistry registry, ILogFilter levelFilter, LogLevel? shownFrom, LogLevel captureFloor,
        FlightRecorderPolicy recorder)
    {
        _registry = registry;
        _levelFilter = levelFilter;
        _shownFrom = shownFrom;
        CaptureFloor = captureFloor;
        _triggerLevel = recorder.TriggerLevel;
        Ring = new Addons.GamePerformance.FlightRecorderRing(recorder.BufferSize);
    }

    /// <summary>The held lines. Shared by the kernel route and the decorator chain.</summary>
    public Addons.GamePerformance.FlightRecorderRing Ring { get; }

    /// <summary>Lowest level the recorder holds. The logger's entry gate opens to this level.</summary>
    public LogLevel CaptureFloor { get; }

    /// <summary>
    /// The runtime switch from WithFastDynamicLevel. Without a recorder it
    /// rejects events at the logger's entry. With one it lives here, so an event
    /// it rejects is held instead of lost.
    /// </summary>
    public Kernel.FastPathDynamicLevel? LiveLevel
    {
        get => System.Threading.Volatile.Read(ref _liveLevel);
        set => System.Threading.Volatile.Write(ref _liveLevel, value);
    }

    /// <summary>
    /// The recorder for the kernel route: the same three outcomes as
    /// FlightRecorderLogger, without building a heap event.
    /// </summary>
    public Kernel.LogKernel Wrap(Kernel.LogKernel next)
    {
        Ring.SendLinesTo(next);
        return (in Kernel.LogEventBuffer line) =>
        {
            if (NeedsFullEvent(in line))
            {
                _chain!.Log(BuildFullEvent(in line));
            }
            else if (_registry.IsAtOrAbove(line.Level, _triggerLevel))
            {
                Ring.Replay();
                next(in line);
            }
            else if (Shows(line.Level, line.Category))
            {
                next(in line);
            }
            else if (_registry.IsAtOrAbove(line.Level, CaptureFloor))
            {
                Ring.Hold(in line);
            }
        };
    }

    private ILogger? _chain;
    private ILogEventFactory? _eventFactory;
    private ILogScopeProvider? _scopes;

    /// <summary>
    /// The complete route for lines the kernel cannot describe in full. It uses
    /// the pipeline's own event factory, so scopes, the tenant, destructuring
    /// rules and the fallback for a throwing ToString all apply.
    /// </summary>
    public void SendFullEventsTo(ILogger chain, ILogEventFactory eventFactory, ILogScopeProvider scopes)
    {
        _chain = chain;
        _eventFactory = eventFactory;
        _scopes = scopes;
    }

    // A line that arrives with its text already made (HotPathLogger) has no
    // values, and that logger skips scopes by design.
    private bool NeedsFullEvent(in Kernel.LogEventBuffer line) =>
        line.Message.Length == 0
        && (!Addons.GamePerformance.FlightRecorderRing.CanCopy(in line)
            || _scopes!.GetMergedContext().Count > 0
            || !string.Equals(Quick.HeraldTenantScope.Current, Quick.HeraldTenant.Default, System.StringComparison.Ordinal));

    private LogEvent BuildFullEvent(in Kernel.LogEventBuffer line)
    {
        var properties = line.ToLogEvent().Properties;
        var full = _eventFactory!.Create(line.Level, line.Category, line.MessageTemplate, properties, eventId: line.EventId);
        return line.GenSource is null ? full : full with { GenSource = line.GenSource };
    }

    // Kernel lines carry no context, so the audit and per-context rules of the
    // level filters cannot apply to them. Those events take the chain.
    private bool Shows(LogLevel level, LogCategory category)
    {
        if (_shownFrom is not null && !_registry.IsAtOrAbove(level, _shownFrom)) return false;
        if (LiveLevel is { } live && !live.ShouldAccept(category, level)) return false;
        return _levelFilter switch
        {
            LevelFilter fixedLevel => _registry.IsAtOrAbove(level, fixedLevel.MinimumLevel),
            SwitchableLevelFilter switched => _registry.IsAtOrAbove(level, switched.CurrentMinimum(category)),
            _ => true,
        };
    }

    public bool Shows(LogEvent logEvent)
    {
        if (_shownFrom is not null && !_registry.IsAtOrAbove(logEvent.Level, _shownFrom)) return false;
        if (LiveLevel is { } live && !live.ShouldAccept(logEvent.Category, logEvent.Level)) return false;
        return _levelFilter.Allow(logEvent);
    }

    public bool Holds(LogEvent logEvent) => _registry.IsAtOrAbove(logEvent.Level, CaptureFloor);

    /// <summary>
    /// Returns the gate, or <c>null</c> when no recorder is configured or the
    /// strategy places it after filtering. In that second case the recorder
    /// cannot see below-minimum events and PipelineStrategy.Validate warns.
    /// </summary>
    public static FlightRecorderLevelGate? TryCreate(
        ILogLevelRegistry registry, LogPipelinePolicy policy, ILogFilter levelFilter)
    {
        if (policy.FlightRecorderPolicy is not { } recorder || !RecorderSeesEventsFirst(policy.Strategy)) return null;

        // A recorder level ABOVE the pipeline minimum means: show from the
        // recorder level, hold down to the pipeline minimum. Otherwise the
        // pipeline minimum is what shows, and everything below it is held.
        var pipelineMinimumIsFloor = !registry.IsAtOrAbove(policy.MinimumLevel, recorder.MinimumLevel);
        var captureFloor = pipelineMinimumIsFloor ? policy.MinimumLevel : LowestLevel(registry, policy.MinimumLevel);

        // Null when the level filter alone decides. A fixed level here would
        // override a filter that a runtime switch has lowered.
        var shownFrom = pipelineMinimumIsFloor ? recorder.MinimumLevel : null;

        return new FlightRecorderLevelGate(registry, levelFilter, shownFrom, captureFloor, recorder);
    }

    /// <summary>
    /// Adds the recorder step to the strategy when a recorder is configured and
    /// the strategy omits it. Returns the same policy when nothing changes.
    /// </summary>
    public static LogPipelinePolicy EnsureStep(LogPipelinePolicy policy)
    {
        if (policy.FlightRecorderPolicy is null) return policy;

        var strategy = policy.Strategy ?? PipelineStrategy.Default();
        foreach (var step in strategy.Steps)
        {
            if (step == PipelineStep.FlightRecorder) return policy;
        }

        return policy with { Strategy = strategy.WithStepBefore(PipelineStep.FlightRecorder, PipelineStep.Filtering) };
    }

    internal static bool RecorderSeesEventsFirst(PipelineStrategy? strategy)
    {
        if (strategy is null) return false;
        foreach (var step in strategy.Steps)
        {
            if (step == PipelineStep.FlightRecorder) return true;
            if (step == PipelineStep.Filtering) return false;
        }
        return false;
    }

    private static LogLevel LowestLevel(ILogLevelRegistry registry, LogLevel fallback)
    {
        var lowest = fallback;
        foreach (var registered in registry.GetRegisteredLevels())
        {
            if (registry.IsBelow(registered.Level, lowest)) lowest = registered.Level;
        }
        return lowest;
    }
}
