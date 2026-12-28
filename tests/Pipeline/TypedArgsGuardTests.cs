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
        var typed = GuardedOverloads().Where(m => m.IsGenericMethodDefinition).ToList();

        typed.Should().HaveCount(160, "5 levels, 16 arities, with and without a category");
        typed.Where(m => !HasGuardAfterValues(m, m.GetGenericArguments().Length)
                || PriorityOf(m) != m.GetGenericArguments().Length)
            .Select(m => m.ToString()).Should().BeEmpty();
    }

    [Fact]
    public void Every_typed_overload_has_an_object_fallback_with_a_lower_priority()
    {
        // The fallback takes a null that has no type. Its priority is below the
        // default of 0, so every other applicable overload wins at C# 13.
        var fallbacks = GuardedOverloads().Where(m => !m.IsGenericMethodDefinition).ToList();

        fallbacks.Should().HaveCount(160, "one for each typed overload");
        fallbacks.Where(m => !HasGuardAfterValues(m, ObjectCount(m)) || PriorityOf(m) != -1)
            .Select(m => m.ToString()).Should().BeEmpty();
        fallbacks.Select(m => (m.Name, HasCategory(m), ObjectCount(m))).Distinct()
            .Should().HaveCount(160, "each level, form and arity has its own fallback");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void One_template_logs_one_value_and_two_values_in_any_order(bool twoFirst)
    {
        // The template is in a variable, so no interceptor replaces the calls
        // and both read the run-time name cache.
        var (log, sink) = BuildPipeline();
        var template = "{X} {Y}";

        if (twoFirst) log.Information(template, "one", "two");
        log.Information(template, "one");
        if (!twoFirst) log.Information(template, "one", "two");

        var expected = new[] { "one {Y}", "one two" };
        sink.Captured.Select(e => e.Message).Should().Equal(twoFirst ? expected.Reverse() : expected);
    }

    private static IEnumerable<MethodInfo> GuardedOverloads()
    {
        var levels = new[] { "Verbose", "Debug", "Information", "Warning", "Error" };
        return typeof(StructuredLogger)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => levels.Contains(m.Name))
            // A generic overload counts without a guard too, so a missing guard fails the test.
            .Where(m => m.IsGenericMethodDefinition || ObjectCount(m) > 0);
    }

    private static int ObjectCount(MethodInfo method) =>
        method.GetParameters().Count(p => p.ParameterType == typeof(object));

    private static bool HasCategory(MethodInfo method) =>
        method.GetParameters()[0].ParameterType == typeof(LogCategory);

    // Read as data: the net8.0 build declares its own internal copy of the attribute.
    private static int? PriorityOf(MethodInfo method) =>
        (int?)method.GetCustomAttributesData()
            .SingleOrDefault(a => a.AttributeType.Name == "OverloadResolutionPriorityAttribute")
            ?.ConstructorArguments[0].Value;

    private static bool HasGuardAfterValues(MethodInfo method, int arity)
    {
        var parameters = method.GetParameters();
        var firstValue = HasCategory(method) ? 2 : 1;
        var guard = firstValue + arity;

        return parameters.Length == guard + 1 + arity
            && parameters.Skip(firstValue).Take(arity).All(p => method.IsGenericMethodDefinition
                ? p.ParameterType.IsGenericMethodParameter
                : p.ParameterType == typeof(object) && !p.IsOptional)
            && parameters[guard].ParameterType == typeof(NameParameterGuard)
            && parameters[guard].IsOptional
            && parameters.Skip(guard + 1).All(p => p.ParameterType == typeof(string) && p.IsOptional);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Dynamic_value_reaches_the_sink(bool isNull)
    {
        var (logger, sink) = BuildPipeline();
        dynamic? value = isNull ? null : "b";

        logger.Information("{A} {B}", "a", value);

        PropertiesOf(sink).Should().Equal(("A", (object?)"a"), ("B", isNull ? null : (object?)"b"));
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
    public void Untyped_null_reaches_the_sink()
    {
        var (logger, sink) = BuildPipeline();

        logger.Information("{A} {B}", "a", null);
        logger.Information(LogCategory.App, "{A} {B}", null, 5);
        logger.Information("{A} {B}", null, null);

        sink.Captured.Select(e => e.Message).Should().Equal("a null", "null 5", "null null");
    }

    [Fact]
    public void Untyped_nulls_after_a_category_need_a_name_or_a_cast()
    {
        var (logger, sink) = BuildPipeline();

        // Known limit: this call binds to the overload with `context`.
        logger.Information(LogCategory.App, "{A} {B}", null, null);
        logger.Information(LogCategory.App, "{A} {B}", arg1: null, arg2: null);
        logger.Information(LogCategory.App, "{A} {B}", (string?)null, null);

        sink.Captured.Select(e => e.Message).Should().Equal("{A} {B}", "null null", "null null");
    }

    [Fact]
    public void Two_untyped_defaults_after_a_category_are_not_logged_as_values()
    {
        var (logger, sink) = BuildPipeline();

        logger.Information(LogCategory.App, "{A} {B}", default, default);

#if NET9_0_OR_GREATER
        // The call binds to the overload that takes LogProperty values.
        sink.Captured.Single().Message.Should().Be("[Template error: ArgumentNullException] {A} {B}");
#else
        sink.Captured.Single().Message.Should().Be("{A} {B}");
#endif
    }

    [Fact]
    public void Trailing_dynamic_string_reaches_the_sink()
    {
        // The run-time binder ignores the overload priority on every C# version.
        var (logger, sink) = BuildPipeline();
        dynamic text = "end";

        logger.Information("{A} {B}", 1, text);
        logger.Information("{A} {B} {C}", 1, 2, text);

        sink.Captured.Select(e => e.Message).Should().Equal("1 end", "1 2 end");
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
