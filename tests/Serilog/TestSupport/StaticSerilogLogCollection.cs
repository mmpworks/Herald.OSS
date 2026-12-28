#nullable enable

using Xunit;

namespace MMP.Herald.OSS.Tests.Serilog.TestSupport;

/// <summary>
/// Tests that set or close the process-wide <c>Log.Logger</c>. Side by side, one
/// test can close the logger that another test is writing to.
/// </summary>
[CollectionDefinition(Name)]
public sealed class StaticSerilogLogCollection
{
    public const string Name = "StaticSerilogLog";
}
