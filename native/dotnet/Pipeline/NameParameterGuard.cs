#nullable enable

using System.ComponentModel;

namespace MMP.Herald.Pipeline;

/// <summary>
/// Separates the values of a typed logging call from the compiler-filled name
/// parameters. Callers never pass it.
///
/// <para>
/// Each typed overload of <see cref="StructuredLogger"/> ends with optional
/// <see cref="string"/> parameters that the compiler fills with the argument
/// text. Without a guard, a C# 12 compiler can bind a trailing string value to
/// the first of those parameters of a lower-arity overload. The value is then
/// lost with no diagnostic. No string converts to this type, so that
/// lower-arity overload does not apply and the call binds to the overload that
/// takes every value.
/// </para>
///
/// <para>
/// To set a property name by hand, use a named argument: <c>name1: "UserId"</c>.
/// </para>
///
/// <para>
/// Two kinds of call still lose a value with no diagnostic:
/// </para>
/// <list type="bullet">
///   <item>An untyped <c>default</c> or <c>new()</c> directly after the values
///   converts to this type. Write the type: <c>default(string)</c>.</item>
///   <item>After a <c>LogCategory</c>, values that fit the overload with
///   <c>context</c> and <c>properties</c> bind to that overload. Examples are
///   one to four untyped <c>null</c> values, and two untyped <c>null</c> values
///   followed by a string. Name the values, <c>arg1: null, arg2: null</c>, or
///   cast the first one, <c>(string?)null</c>.</item>
/// </list>
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct NameParameterGuard
{
}
