#nullable enable

using System;

namespace MMP.Herald.Events;

/// <summary>
/// Turns a logged value into text. A value whose <c>ToString</c> throws becomes a
/// short notice, so one bad value never costs the whole line.
/// </summary>
internal static class ValueText
{
    public static string Of(string name, object? value, string whenNull = "null")
    {
        if (value is string text) return text;
        if (value is null) return whenNull;
        try
        {
            return value.ToString() ?? whenNull;
        }
        catch (Exception ex)
        {
            return FallbackText.ValueToStringThrew(name, ex);
        }
    }
}
