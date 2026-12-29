#nullable enable

using Xunit;

namespace MMP.Herald.OSS.Tests.Serilog;

/// <summary>
/// Collection for every test class that sets or closes the static
/// <c>Log.Logger</c>.
///
/// <para>
/// <c>Log.Logger</c> is one slot for the whole process. xUnit runs test
/// classes of different collections in parallel. A class that calls
/// <c>Log.CloseAndFlush()</c> could then close the logger that a test of
/// another class set a moment before, and that test lost its event.
/// xUnit runs the classes of one collection one after another, so the
/// classes in this collection cannot do that to each other. The other
/// collections still run in parallel with it.
/// </para>
///
/// <para>
/// A new test class that assigns <c>Log.Logger</c> or calls
/// <c>Log.CloseAndFlush()</c> joins this collection.
/// </para>
/// </summary>
[CollectionDefinition(Name)]
public sealed class StaticLogCollection
{
    public const string Name = "StaticLog";
}
