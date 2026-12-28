#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using MMP.Herald.Events;
using MMP.Herald.Generators;
using MMP.Herald.Pipeline;
using MMP.Herald.Quick;
using Xunit;

namespace MMP.Herald.OSS.Tests.Generators;

/// <summary>
/// Proves that a typed logging call compiled with C# 12 binds to the overload
/// that takes every value the caller wrote.
///
/// <para>
/// The test project compiles at C# 13 or later, where
/// <c>[OverloadResolutionPriority]</c> picks the overload. C# 12 ignores that
/// attribute. These tests therefore compile the caller code themselves, at C# 12,
/// against the built Herald.OSS assembly.
/// </para>
///
/// <para>
/// The failure they catch: a trailing <see cref="string"/> value binds to a
/// caller-name parameter of a lower-arity overload, and the value is lost with no
/// diagnostic.
/// </para>
///
/// <para>
/// Gap: the compiler here is the pinned Roslyn package in C# 12 mode, which is
/// not the compiler of a .NET 8 SDK build. Both apply the C# 12 rules.
/// </para>
/// </summary>
[Collection(MMP.Herald.OSS.Tests.Helpers.NameResolverCacheCollection.Name)]
public sealed class TypedArgsCSharp12BindingTests
{
    // The five levels the generator emits. Fatal has no typed-args family.
    private static readonly string[] Levels =
        { "Verbose", "Debug", "Information", "Warning", "Error" };

    public TypedArgsCSharp12BindingTests()
    {
        // The name cache is process-wide. Other tests fill it under other policies.
        MMP.Herald.Templating.NameResolverCache.Reset();
    }

    // ─── Binding: which overload does the compiler pick? ─────────────────

    [Theory]
    [InlineData("\"{A}\", \"a\"", 1)]
    [InlineData("\"{A} {B}\", \"a\", \"b\"", 2)]
    [InlineData("\"{A} {B}\", 5, \"b\"", 2)]
    [InlineData("\"{A} {B}\", \"a\", 5", 2)]
    [InlineData("\"{A} {B} {C}\", 1, \"b\", \"c\"", 3)]
    [InlineData("\"{A} {B} {C}\", \"a\", \"b\", \"c\"", 3)]
    [InlineData("\"{A} {B}\", \"a\", user", 2)]
    [InlineData("\"{A} {B}\", \"a\", nothing", 2)]
    [InlineData("\"{A} {B}\", 5, (string?)null", 2)]
    [InlineData("\"no holes\", user, user", 2)]
    public void Call_binds_to_the_arity_of_its_value_count(string arguments, int expectedArity)
    {
        AssertBinds($"log.Information({arguments});", expectedArity, expectCategory: false);
        AssertBinds($"log.Information(LogCategory.App, {arguments});", expectedArity, expectCategory: true);
    }

    public static IEnumerable<object[]> LevelAndForm() =>
        from level in Levels
        from withCategory in new[] { false, true }
        select new object[] { level, withCategory };

    [Theory]
    [MemberData(nameof(LevelAndForm))]
    public void Every_level_binds_two_strings_to_arity_2(string level, bool withCategory)
    {
        var category = withCategory ? "LogCategory.App, " : string.Empty;

        AssertBinds($"log.{level}({category}\"{{A}} {{B}}\", \"a\", \"b\");", 2, withCategory);
    }

    public static IEnumerable<object[]> ArityAndForm() =>
        from arity in Enumerable.Range(2, 15)
        from withCategory in new[] { false, true }
        select new object[] { arity, withCategory };

    [Theory]
    [MemberData(nameof(ArityAndForm))]
    public void Every_arity_binds_a_trailing_string_to_its_own_overload(int arity, bool withCategory)
    {
        var category = withCategory ? "LogCategory.App, " : string.Empty;
        var numbers = string.Join(", ", Enumerable.Range(1, arity - 1));

        AssertBinds($"log.Information({category}\"text\", {numbers}, \"last\");", arity, withCategory);
        AssertBinds($"log.Information({category}\"text\", {AllStrings(arity)});", arity, withCategory);
    }

    [Theory]
    [InlineData("log.Information(\"{A} {B}\", \"a\", null);")]
    [InlineData("log.Information(LogCategory.App, \"{A} {B}\", \"a\", null);")]
    public void Untyped_null_value_is_a_compile_error_and_never_a_lost_value(string call)
    {
        // A bare null has no type, so no overload can infer T2 from it. The
        // caller must see an error. Before the guard, the null became name1.
        var compilation = Compile(call);

        Errors(compilation).Should().NotBeEmpty(
            "a bare null cannot supply a value, so the compiler must reject the call");
    }

    // ─── Run: does the sink receive every value? ─────────────────────────

    public static IEnumerable<object[]> RunCases() => new[]
    {
        new object[]
        {
            "log.Information(LogCategory.App, \"{A} {B}\", \"first\", \"second\");",
            new object?[] { "first", "second" }, "first second",
        },
        new object[]
        {
            "log.Information(\"{A} {B}\", 5, \"second\");",
            new object?[] { 5, "second" }, "5 second",
        },
        new object[]
        {
            "log.Information(\"{A} {B} {C}\", 1, \"second\", \"third\");",
            new object?[] { 1, "second", "third" }, "1 second third",
        },
    };

    [Theory]
    [MemberData(nameof(RunCases))]
    public void Compiled_call_delivers_every_value_to_the_sink(
        string call, object?[] expectedValues, string expectedMessage)
    {
        var logged = RunAgainstCapturingSink(call);

        logged.Properties.Select(p => p.Value).Should().Equal(expectedValues);
        logged.Message.Should().Be(expectedMessage);
    }

    [Fact]
    public void Compiled_call_still_names_values_from_the_argument_text()
    {
        // The template has no holes, so the names can only come from the
        // caller-argument-expression parameters that follow the values.
        var logged = RunAgainstCapturingSink(
            "var city = \"Oslo\"; log.Information(\"no holes\", user, city);");

        logged.Properties.Select(p => (p.Name, p.Value)).Should().Equal(
            ("user", (object?)"ann"), ("city", (object?)"Oslo"));
    }

    // ─── Interceptor: does the generated method mirror the overload? ─────

    [Theory]
    [InlineData("log.Information(\"{A} {B}\", \"a\", \"b\");")]
    [InlineData("log.Information(LogCategory.App, \"{A} {B}\", \"a\", \"b\");")]
    public void Generated_interceptor_has_the_parameter_list_of_the_bound_overload(string call)
    {
        // The compiler requires equal parameter types. The generator skips a
        // call whose parameter count it does not know, so a mismatch there is
        // silent. The pinned Roslyn cannot emit a generic interceptor (CS9148),
        // so this test compares signatures. Interceptor.SmokeTests runs one.
        var caller = Compile(call);
        var bound = BoundOverload(caller, call).OriginalDefinition;

        CSharpGeneratorDriver
            .Create(new[] { new InterceptorGenerator().AsSourceGenerator() }, parseOptions: ParseOptions)
            .RunGeneratorsAndUpdateCompilation(caller, out var updated, out _);

        Errors(updated).Should().BeEmpty("the generated interceptor must compile at C# 12");
        var interceptor = updated
            .GetSymbolsWithName("Intercepted_0", SymbolFilter.Member)
            .OfType<IMethodSymbol>()
            .Should().ContainSingle("the generator must intercept the call").Subject;

        interceptor.Arity.Should().Be(2);
        interceptor.Parameters.Skip(1).Select(p => p.Type.ToDisplayString())
            .Should().Equal(bound.Parameters.Select(p => p.Type.ToDisplayString()));
    }

    // ─── Harness ─────────────────────────────────────────────────────────

    private static string AllStrings(int count) =>
        string.Join(", ", Enumerable.Range(1, count).Select(i => $"\"v{i}\""));

    private static void AssertBinds(string call, int expectedArity, bool expectCategory)
    {
        var compilation = Compile(call);
        Errors(compilation).Should().BeEmpty($"`{call}` must compile at C# 12");

        var bound = BoundOverload(compilation, call);

        bound.TypeArguments.Length.Should().Be(expectedArity,
            $"`{call}` passes {expectedArity} value(s), and a lower arity loses one");
        (bound.Parameters[0].Type.Name == nameof(LogCategory)).Should().Be(expectCategory);
    }

    private static IMethodSymbol BoundOverload(CSharpCompilation compilation, string call)
    {
        var tree = compilation.SyntaxTrees.Single();
        var invocation = tree.GetRoot().DescendantNodes()
            .OfType<InvocationExpressionSyntax>().Single();
        var bound = compilation.GetSemanticModel(tree).GetSymbolInfo(invocation).Symbol as IMethodSymbol;

        bound.Should().NotBeNull($"`{call}` must bind to one overload");
        return bound!;
    }

    private static LogEvent RunAgainstCapturingSink(string body)
    {
        var compilation = Compile(body);
        Errors(compilation).Should().BeEmpty($"`{body}` must compile at C# 12");

        using var image = new MemoryStream();
        compilation.Emit(image).Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty("the caller assembly must emit");
        var run = Assembly.Load(image.ToArray())
            .GetType("Caller")!.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;

        var sink = new CapturingBridge();
        var logger = QuickLogBuilder.Create()
            .WithBridge(sink)
            .WithMinimumLevel("trace")
            .WithNamingPolicy(MMP.Herald.Templating.PropertyNamingPolicy.Camel)
            .SuppressNamingPolicyAnnouncement()
            .BuildAndCommit()
            .Logger;
        run.Invoke(null, new object[] { logger });

        return sink.Captured.Should().ContainSingle().Subject;
    }

    private static readonly CSharpParseOptions ParseOptions =
        new CSharpParseOptions(LanguageVersion.CSharp12).WithFeatures(new[]
        {
            KeyValuePair.Create("InterceptorsPreviewNamespaces", "MMP.Herald.Generated"),
        });

    private static CSharpCompilation Compile(string body)
    {
        var source = $$"""
            #nullable enable
            using MMP.Herald.Events;
            using MMP.Herald.Pipeline;

            public static class Caller
            {
                public static void Run(StructuredLogger log)
                {
                    string user = "ann";
                    string? nothing = null;
                    {{body}}
                }
            }
            """;

        return CSharpCompilation.Create(
            assemblyName: "Herald.OSS.CSharp12Caller." + Guid.NewGuid().ToString("N"),
            syntaxTrees: new[] { CSharpSyntaxTree.ParseText(source, ParseOptions, path: "Caller.cs") },
            references: References.Value,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static IEnumerable<string> Errors(Compilation compilation) =>
        compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString());

    // Loaded once: this class compiles about 100 small snippets.
    private static readonly Lazy<ImmutableArray<MetadataReference>> References = new(() =>
    {
        var trusted = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty;
        return trusted.Split(Path.PathSeparator)
            .Append(typeof(StructuredLogger).Assembly.Location)
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToImmutableArray();
    });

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
