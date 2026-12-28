#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using MMP.Herald.Templating;

namespace MMP.Herald.Events;

/// <summary>
/// The one implementation of the rule that makes a property safe to hand to
/// another thread. Four callers use it: <see cref="LogEventFactory"/>,
/// <see cref="DeferredLogEventFactory"/>, the entry for an injected or
/// bridged event, and the envelope of the kernel async sink. It is a layer of the
/// async-sink cross-tenant PII fix (0.10.2).
///
/// <para>
/// The caller runs it on the producer thread, before the event is queued or
/// frozen. It walks the properties and:
/// </para>
/// <list type="bullet">
///   <item>For any property whose <see cref="LogProperty.Value"/> is a
///         <see cref="Func{T}"/>, invokes the factory on the current
///         (producer) thread and replaces the property with the resolved
///         value.</item>
///   <item>For properties tagged with
///         <see cref="LogPropertyVisibility.PiiSensitive"/> visibility,
///         additionally forces the resolved value through <c>.ToString()</c>
///         so the value rides downstream as a string — closing the
///         transitive-<c>ToString()</c>-at-drain-thread cross-tenant
///         vector.</item>
/// </list>
///
/// <para>
/// Exception fence: a throwing lazy factory produces a descriptive
/// fallback string (mirroring <see cref="LogProperty.ResolvedValue"/>'s
/// internal try-catch) instead of failing the whole event. Logging
/// must never crash on a bad property.
/// </para>
/// </summary>
internal static class LogPropertyEagerResolver
{
    /// <summary>
    /// Resolve every property of a pooled list on the calling (producer) thread.
    /// </summary>
    public static void ResolveInPlace(List<LogProperty> properties)
    {
        if (properties is null) return;
        // By index, not over a span of the list: a factory runs caller code, and
        // a span would go stale if that code made the list grow.
        for (var i = 0; i < properties.Count; i++)
        {
            var property = properties[i];
            if (NeedsResolving(in property)) properties[i] = Resolve(in property);
        }
    }

    /// <summary>
    /// Resolve every property of a span on the calling (producer) thread. A
    /// property that needs no work is not written and costs no allocation.
    /// </summary>
    public static void ResolveInPlace(Span<LogProperty> properties)
    {
        foreach (ref var property in properties)
        {
            if (NeedsResolving(in property)) property = Resolve(in property);
        }
    }

    /// <summary>
    /// Resolve every property of a caller's list on the calling (producer)
    /// thread. The caller's list is never written: the method returns that same
    /// list when no property needs work, with no allocation, and a resolved copy
    /// when one does.
    /// </summary>
    public static IReadOnlyList<LogProperty>? ResolveToCopy(IReadOnlyList<LogProperty>? properties)
    {
        if (properties is null || !AnyNeedsResolving(properties)) return properties;

        var copy = properties.ToArray();
        ResolveInPlace(copy.AsSpan());
        return copy;
    }

    private static bool AnyNeedsResolving(IReadOnlyList<LogProperty> properties)
    {
        // By index: foreach over the interface allocates an enumerator.
        for (var i = 0; i < properties.Count; i++)
        {
            var property = properties[i];
            if (NeedsResolving(in property)) return true;
        }
        return false;
    }

    // Null and a string cannot run code on another thread, so they need no work,
    // tagged or not. A factory that returns a string is still a factory here.
    private static bool NeedsResolving(in LogProperty property) =>
        property.Value is not (null or string)
        && (property.Value is Func<object?> || property.IsPiiSensitive);

    // The contract: no Func crosses the queue, and a PiiSensitive value crosses
    // as a string or as null, whether it was lazy or not.
    private static LogProperty Resolve(in LogProperty property)
    {
        var value = property.Value is Func<object?> factory
            ? InvokeFactory(factory, property.Name)
            : property.Value;

        if (property.IsPiiSensitive && value is not null)
        {
            value = SafeToString(value, property.Name);
        }

        return property with { Value = value };
    }

    // A value's ToString can throw; the caller's logging call must not.
    private static string SafeToString(object value, string propertyName)
    {
        try
        {
            return value.ToString() ?? "";
        }
        catch (Exception ex)
        {
            return FallbackText.ValueToStringThrew(propertyName, ex);
        }
    }

    /// <summary>
    /// Invoke a lazy factory. A factory that throws gives fallback text. The
    /// envelope calls this for a compact slot, which can hold a factory but has
    /// no visibility.
    /// </summary>
    public static object? InvokeFactory(Func<object?> factory, string propertyName)
    {
        try
        {
            return factory();
        }
        catch (Exception ex)
        {
            return FallbackText.LazyPropertyThrew(propertyName, ex);
        }
    }
}
