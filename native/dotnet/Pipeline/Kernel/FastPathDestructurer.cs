#nullable enable

using System;
using MMP.Herald.Enrichers;
using MMP.Herald.Events;
using MMP.Herald.Templating;

namespace MMP.Herald.Pipeline.Kernel;

/// <summary>
/// Applies the rules from <c>Destructure&lt;T&gt;</c> and
/// <c>WithDestructuringPolicy</c> where a value enters the pipeline. The object
/// is replaced by the text its rule produced, so no sink, formatter or filter
/// behind this point can print the parts that the rule leaves out.
///
/// <para>
/// The rules used to live in the message renderer of the decorator chain only.
/// The kernel route, the console and the property values in JSON never saw them.
/// </para>
/// </summary>
internal sealed class FastPathDestructurer
{
    private readonly DestructuringPolicyRegistry _policies;
    private readonly MessageTemplateParser _parser = new();
    private const int NoPosition = -1;
    private const int MaxLazyDepth = 8;

    private FastPathDestructurer(DestructuringPolicyRegistry policies) => _policies = policies;

    /// <summary>Null when there is no rule, so a pipeline without rules pays one null check.</summary>
    public static FastPathDestructurer? For(DestructuringPolicyRegistry? policies) =>
        policies is null || policies.IsEmpty ? null : new FastPathDestructurer(policies);

    /// <summary>Applies the rules to <paramref name="input"/> from index <paramref name="start"/>.</summary>
    public ReadOnlySpan<LogProperty> Apply(string template, ReadOnlySpan<LogProperty> input, int start = 0)
    {
        LogProperty[]? rewritten = null;
        for (var i = start; i < input.Length; i++)
        {
            if (!TryProject(template, input[i], i, out var projected)) continue;
            rewritten ??= input.ToArray();
            rewritten[i] = projected;
        }
        return rewritten ?? input;
    }

    /// <inheritdoc cref="Apply(string, ReadOnlySpan{LogProperty}, int)"/>
    public ReadOnlySpan<LogPropertyCompact> Apply(string template, ReadOnlySpan<LogPropertyCompact> input, int start = 0)
    {
        LogPropertyCompact[]? rewritten = null;
        for (var i = start; i < input.Length; i++)
        {
            if (!TryProject(template, input[i].ToLogProperty(), i, out var projected)) continue;
            rewritten ??= input.ToArray();
            rewritten[i] = LogPropertyCompact.From(projected.Name, projected.Value, projected.CaptureMode);
        }
        return rewritten ?? input;
    }

    /// <summary>Returns the property with its rule applied, or the same property.</summary>
    public LogProperty Project(string template, LogProperty property) =>
        TryProject(template, property, NoPosition, out var projected) ? projected : property;

    /// <summary>Makes every property that <paramref name="inner"/> adds go through the rules.</summary>
    public ILogEnricher Guard(ILogEnricher inner) => new GuardedEnricher(inner, this);

    private bool TryProject(string template, LogProperty property, int position, out LogProperty projected)
    {
        projected = property;
        if (property.Value is null || !IsDestructured(template, property, position)) return false;

        // A lazy value is read once and kept. A second read could return an
        // object that no rule has seen.
        var isLazy = property.Value is Func<object?>;
        var value = Read(property);
        if (value is null || !TryApplyRule(property.Name, value, out var text))
        {
            projected = property with { Value = value };
            return isLazy;
        }

        projected = property with { Value = text };
        return true;
    }

    // Either the template ({@Name}) or the property can ask for destructuring.
    // A typed call can rename its values ({@customer} becomes Customer), so a
    // name that is not in the template is matched by its place in the call.
    private bool IsDestructured(string template, LogProperty property, int position)
    {
        if (property.CaptureMode == LogPropertyCaptureMode.Destructure) return true;
        if (!template.Contains('@')) return false;

        MessageTemplate parsed;
        try
        {
            parsed = _parser.Parse(template);
        }
        catch (Exception)
        {
            // Nobody can tell what a broken template asked for, so hide.
            return true;
        }

        var isNamed = false;
        var isAtPosition = false;
        var isRenamed = false;
        var index = 0;
        foreach (var token in parsed.Tokens)
        {
            if (token is not MessageTemplateToken.Property hole) continue;
            var isDestructured = hole.CaptureMode == LogPropertyCaptureMode.Destructure;
            if (string.Equals(hole.Name, property.Name, StringComparison.Ordinal))
            {
                if (isDestructured) return true;
                isNamed = true;
            }
            if (index++ != position || !isDestructured) continue;
            isAtPosition = true;
            isRenamed = IsSameWord(hole.Name, property.Name);
        }
        return isAtPosition && (!isNamed || isRenamed);
    }

    // True for customer_id, customerId and CustomerId.
    private static bool IsSameWord(string left, string right) =>
        string.Equals(
            left.Replace("_", "").Replace("-", ""),
            right.Replace("_", "").Replace("-", ""),
            StringComparison.OrdinalIgnoreCase);

    // A lazy value can return another lazy value. Follow it to the end, or the
    // object behind it comes out later without its rule.
    private static object? Read(LogProperty property)
    {
        for (var depth = 0; depth < MaxLazyDepth; depth++)
        {
            var value = property.ResolvedValue;
            if (value is not Func<object?>) return value;
            property = property with { Value = value };
        }
        return "[Lazy value nested too deep]";
    }

    // A rule that throws must not let the raw object through.
    private bool TryApplyRule(string name, object value, out string text)
    {
        try
        {
            if (!_policies.TryDestructure(value, out var result))
            {
                text = string.Empty;
                return false;
            }
            text = result ?? "null";
        }
        catch (Exception ex)
        {
            text = FallbackText.DestructuringRuleThrew(name, ex);
        }
        return true;
    }

    private sealed class GuardedEnricher(ILogEnricher inner, FastPathDestructurer rules) : ILogEnricher
    {
        public void Enrich(LogEventEnrichmentContext context)
        {
            context.DestructuringRules = rules;
            inner.Enrich(context);
        }
    }
}
