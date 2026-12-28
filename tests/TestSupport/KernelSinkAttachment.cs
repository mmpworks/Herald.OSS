#nullable enable

using System;
using MMP.Herald.Configuration.Runtime;
using MMP.Herald.Levels;
using MMP.Herald.Output.Rendering;
using MMP.Herald.Quick;
using MMP.Herald.Routing;

namespace MMP.Herald.OSS.Tests.TestSupport;

/// <summary>
/// Attaches a test sink as a real sink. WithBridge wraps its target in a type
/// that is not a kernel sink, so a bridged test always runs on the decorator chain.
/// </summary>
internal static class KernelSinkAttachment
{
    private const string Kind = "kernel-test-sink";

    public static QuickLogBuilder WithKernelTestSink(this QuickLogBuilder builder, ILogger sink) =>
        builder.WithCustomSinkProvider(new Provider(sink)).WithNetworkSink(Kind, "memory://test");

    private sealed class Provider(ILogger sink) : ILogSinkProvider
    {
        public string SinkKind => Kind;

        public ILogger CreateSink(
            LoggingRuntimeSinkDefinition definition,
            ILogLevelRegistry levelRegistry,
            ILogOutputTransformerRegistry transformerRegistry) => sink;
    }
}
