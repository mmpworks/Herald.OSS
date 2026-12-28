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
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct NameParameterGuard
{
}
