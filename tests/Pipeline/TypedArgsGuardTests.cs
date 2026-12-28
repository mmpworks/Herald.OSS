#nullable enable

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Events;
using MMP.Herald.Pipeline;
using MMP.Herald.Quick;
using MMP.Herald.Templating;
using Xunit;

namespace MMP.Herald.OSS.Tests.Pipeline;

/// <summary>
/// Checks the guard parameter on the built <see cref="StructuredLogger"/>, and
/// the binding of direct calls compiled by the project compiler (C# 13 on
/// net8.0 and net9.0, C# 14 on net10.0). C# 12 callers are covered by
/// <c>TypedArgsCSharp12BindingTests</c>.
/// </summary>
[Collection(MMP.Herald.OSS.Tests.Helpers.NameResolverCacheCollection.Name)]
public sealed class TypedArgsGuardTests
{
    public TypedArgsGuardTests() => NameResolverCache.Reset();

    [Fact]
    public void Every_typed_overload_has_the_guard_directly_after_its_values()
    {
        var levels = new[] { "Verbose", "Debug", "Information", "Warning", "Error" };
        var typed = typeof(StructuredLogger)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.IsGenericMethodDefinition && levels.Contains(m.Name))
            .ToList();

        typed.Should().HaveCount(160, "5 levels, 16 arities, with and without a category");
        typed.Where(m => !HasGuardAfterValues(m)).Select(m => m.ToString()).Should().BeEmpty();
    }

    private static bool HasGuardAfterValues(MethodInfo method)
    {
        var parameters = method.GetParameters();
        var firstValue = parameters[0].ParameterType == typeof(LogCategory) ? 2 : 1;
        var arity = method.GetGenericArguments().Length;
        var guard = firstValue + arity;

        return parameters.Length == guard + 1 + arity
            && parameters.Skip(firstValue).Take(arity).All(p => p.ParameterType.IsGenericMethodParameter)
            && parameters[guard].ParameterType == typeof(NameParameterGuard)
            && parameters[guard].IsOptional
            && parameters.Skip(guard + 1).All(p => p.ParameterType == typeof(string) && p.IsOptional);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Two_strings_reach_the_sink(bool literalTemplate)
    {
        var (logger, sink) = BuildPipeline();

        // A literal template goes through the interceptor. A variable does not.
        var template = "{A} {B}";
        if (literalTemplate) logger.Information("{A} {B}", "a", "b");
        else logger.Information(template, "a", "b");

        PropertiesOf(sink).Should().Equal(("A", (object?)"a"), ("B", (object?)"b"));
    }

    [Fact]
    public void Single_LogProperty_is_a_property_where_the_span_overload_exists()
    {
        var (logger, sink) = BuildPipeline();
        var property = new LogProperty("k", 1);

        logger.Information(LogCategory.App, "t", property);

#if NET9_0_OR_GREATER
        PropertiesOf(sink).Should().Equal(("k", (object?)1));
#else
        // The net8.0 build has no span overload, so the call is a typed call
        // with one value. This is older than the guard.
        PropertiesOf(sink).Should().Equal(("Property", (object?)property));
#endif
    }

    private static IEnumerable<(string, object?)> PropertiesOf(CapturingBridge sink) =>
        sink.Captured.Should().ContainSingle().Subject.Properties.Select(p => (p.Name, p.Value));

    private static (StructuredLogger Logger, CapturingBridge Sink) BuildPipeline()
    {
        var sink = new CapturingBridge();
        var logger = QuickLogBuilder.Create()
            .WithBridge(sink)
            .WithMinimumLevel("trace")
            .SuppressNamingPolicyAnnouncement()
            .BuildAndCommit()
            .Logger;
        return (logger, sink);
    }

    private sealed class CapturingBridge : MMP.Herald.ILogger
    {
        public ConcurrentQueue<LogEvent> Captured { get; } = new();

        public void Log(LogEvent logEvent) => Captured.Enqueue(logEvent);

        public ValueTask LogAsync(LogEvent logEvent, CancellationToken cancellationToken = default)
        {
            Captured.Enqueue(logEvent);
            return ValueTask.CompletedTask;
        }
    }
}
