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
    [InlineData("\"{A} {B}\", other, other", 2, false)]
    [InlineData("\"{A} {B}\", other, other", 2, true)]
    [InlineData("\"{A}\", other", 1, false)]
    [InlineData("\"{A}\", other", 1, true)]
    [InlineData("\"{A} {B}\", \"a\", null", 2, false)]
    [InlineData("\"{A} {B}\", \"a\", null", 2, true)]
    [InlineData("\"{A} {B}\", null, \"b\"", 2, false)]
    [InlineData("\"{A} {B}\", null, null", 2, false)]
    [InlineData("\"{A}\", null", 1, false)]
    public void Call_binds_to_the_object_fallback(string arguments, int expectedArity, bool withCategory)
    {
        // Two groups reach the fallback at C# 12: a call with an untyped null,
        // and a call whose values all have the static type object. For the
        // second group C# prefers the method that is not generic.
        var call = $"log.Information({(withCategory ? "LogCategory.App, " : string.Empty)}{arguments});";
        var compilation = Compile("object other = 1; " + call);
        Errors(compilation).Should().BeEmpty($"`{call}` must compile at C# 12");

        var bound = BoundOverload(compilation, call);

        bound.IsGenericMethod.Should().BeFalse();
        bound.Parameters.Count(p => p.Type.SpecialType == SpecialType.System_Object)
            .Should().Be(expectedArity);
        bound.Parameters.Should().Contain(p => p.Type.Name == nameof(NameParameterGuard));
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
        new object[]
        {
            "log.Warning(\"{A} {B}\", \"first\", \"second\");",
            new object?[] { "first", "second" }, "first second",
        },
        new object[]
        {
            "log.Information(\"{A} {B}\", \"first\", default(string));",
            new object?[] { "first", null }, "first null",
        },
        new object[]
        {
            "log.Information(\"{A} {B}\", \"first\", (object?)null);",
            new object?[] { "first", null }, "first null",
        },
        NumbersThenString(5),
        NumbersThenString(9),
        NumbersThenString(16),
    };

    private static object[] NumbersThenString(int arity)
    {
        var numbers = Enumerable.Range(1, arity - 1).ToArray();
        var template = string.Join(" ", Enumerable.Range(1, arity).Select(i => $"{{P{i}}}"));
        return new object[]
        {
            $"log.Information(\"{template}\", {string.Join(", ", numbers)}, \"last\");",
            numbers.Cast<object?>().Append("last").ToArray(),
            string.Join(" ", numbers) + " last",
        };
    }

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
        // caller-argument-expression parameters that follow the values. The
        // default Pascal policy raises the first letter.
        var logged = RunAgainstCapturingSink(
            "var city = \"Oslo\"; log.Information(\"no holes\", user, city);");

        logged.Properties.Select(p => (p.Name, p.Value)).Should().Equal(
            ("User", (object?)"ann"), ("City", (object?)"Oslo"));
    }

    [Fact]
    public void Compiled_call_delivers_every_value_under_the_camel_case_policy()
    {
        // No assertion on Message: under this policy a bridge sink receives the
        // message with its holes unfilled. That defect is older than the guard.
        var logged = RunAgainstCapturingSink(
            "log.Information(\"{UserId} {CityName}\", \"ann\", \"Oslo\");",
            MMP.Herald.Templating.PropertyNamingPolicy.Camel);

        logged.Properties.Select(p => (p.Name, p.Value)).Should().Equal(
            ("userId", (object?)"ann"), ("cityName", (object?)"Oslo"));
    }

    // ─── Declared behaviour: the calls the CHANGELOG lists ───────────────

    [Theory]
    [InlineData("log.Information(\"{A} {B}\", \"a\", (object?)user);", 2)]
    [InlineData("object other = 1; log.Information(\"{A} {B}\", \"a\", other);", 2)]
    [InlineData("var p = new MMP.Herald.Templating.LogProperty(\"P\", 1); log.Information(\"{A} {B}\", p, \"b\");", 2)]
    [InlineData("log.Information<string, string>(\"{A} {B}\", \"a\", \"b\");", 2)]
    [InlineData("log.Information(\"{A} {B}\", \"a\", \"b\", name1: \"First\");", 2)]
    [InlineData("log.Information<string>(\"{A}\", \"a\", name1: \"UserId\");", 1)]
    public void Call_forms_that_must_compile_bind_every_value(string call, int expectedArity)
    {
        AssertBinds(call, expectedArity, expectCategory: false);
    }

    [Theory]
    // A name passed by position. The replacement is name1: "UserId".
    [InlineData("log.Information<string>(\"{A}\", \"a\", \"UserId\");", "CS1503")]
    [InlineData("log.Information<string, int>(\"{A} {B}\", \"a\", 1, \"UserId\");", "CS1503")]
    // One value more than the largest overload takes.
    [InlineData("log.Information(\"t\", 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, \"x\");", "CS1503")]
    [InlineData("log.Information(\"t\", \"1\", \"2\", \"3\", \"4\", \"5\", \"6\", \"7\", \"8\", \"9\", \"10\", \"11\", \"12\", \"13\", \"14\", \"15\", \"16\", \"17\");", "CS1503")]
    // An expression tree cannot omit an optional argument.
    [InlineData("System.Linq.Expressions.Expression<System.Action> e = () => log.Information(\"t\", \"a\", \"b\");", "CS0854")]
    [InlineData("System.Action<string, int, string?> d = log.Information<int>;", "CS0123")]
    public void Call_forms_that_no_longer_compile_give_an_error(string call, string expectedError)
    {
        Compile(call).GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.Id).Should().Contain(expectedError);
    }

    [Theory]
    [InlineData("log.Information(\"{A} {B}\", \"a\", default);")]
    [InlineData("log.Information(\"{A} {B}\", \"a\", new());")]
    public void Untyped_default_or_new_binds_to_the_guard_and_the_value_is_lost(string call)
    {
        // Known gap, pinned so that a change is visible. Both expressions take
        // the type of the parameter, and the guard is the next parameter.
        AssertBinds(call, expectedArity: 1, expectCategory: false);
    }

    [Theory]
    [InlineData("null, default")]
    [InlineData("default, default")]
    [InlineData("null, new()")]
    public void Untyped_default_or_new_after_an_untyped_value_is_lost(string values)
    {
        // Known limit, pinned so that a change is visible. The last expression
        // converts to the guard of the one-value fallback. Without the fallback
        // these calls do not compile.
        var logged = RunAgainstCapturingSink($"log.Information(\"{{Kept}} {{Gone}}\", {values});");

        logged.Properties.Should().ContainSingle().Which.Value.Should().BeNull();
        logged.Message.Should().Be("null {Gone}");
    }

    [Fact]
    public void Untyped_default_value_does_not_reach_the_sink()
    {
        // The run-time side of the same known gap.
        var logged = RunAgainstCapturingSink(
            "log.Information(\"{OnlyHere} {Lost}\", \"a\", default);");

        logged.Properties.Should().ContainSingle().Which.Value.Should().Be("a");
        logged.Message.Should().Be("a {Lost}");
    }

    [Theory]
    [InlineData("\"{A} {B}\", \"a\", v", "a", null)]
    [InlineData("LogCategory.App, \"{A} {B}\", \"a\", v", "a", null)]
    [InlineData("\"{A} {B}\", v, \"b\"", null, "b")]
    [InlineData("\"{A} {B}\", v, v", null, null)]
    [InlineData("\"{A} {B}\", 5, v", 5, null)]
    [InlineData("\"{A} {B}\", \"a\", null", "a", null)]
    [InlineData("LogCategory.App, \"{A} {B}\", \"a\", null", "a", null)]
    [InlineData("\"{A} {B}\", null, \"b\"", null, "b")]
    [InlineData("\"{A} {B}\", null, null", null, null)]
    public void Null_without_a_static_type_reaches_the_sink(string arguments, object? first, object? second)
    {
        // The run-time binder and the compiler cannot infer a type argument
        // from null. The object overloads need no type argument.
        var logged = RunAgainstCapturingSink($"dynamic? v = null; log.Information({arguments});");

        logged.Properties.Select(p => (p.Name, p.Value)).Should().Equal(("A", first), ("B", second));
        logged.Message.Should().Be($"{first ?? "null"} {second ?? "null"}");
    }

    // With a category, these values fit (context, properties, callerMember,
    // callerFile, callerLine) of the overload with `context`.
    [Theory]
    [InlineData("null")]
    [InlineData("null, null")]
    [InlineData("null, null, null")]
    [InlineData("null, null, null, null")]
    [InlineData("null, null, \"x\"")]
    [InlineData("null, null, \"x\", \"y\"")]
    [InlineData("null, null, \"x\", \"y\", 5")]
    [InlineData("null, null, \"x\", \"y\", (byte)3")]
    [InlineData("null, null, null, null, 5")]
    [InlineData("null, null, null, null, (byte)3")]
    [InlineData("null, null, null, \"y\"")]
    [InlineData("null, null, null, \"y\", 5")]
    [InlineData("null, null, null, \"y\", (byte)3")]
    [InlineData("null, null, \"x\", null")]
    [InlineData("null, null, \"x\", null, 5")]
    [InlineData("null, null, \"x\", null, (byte)3")]
    [InlineData("null, null, default, default, default")]
    [InlineData("v, v, \"x\", v, 5")]
    [InlineData("default")]
    [InlineData("null, default")]
    [InlineData("default, null")]
    [InlineData("v")]
    [InlineData("null, v")]
    public void Values_after_a_category_that_fit_the_context_overload_are_lost(string values)
    {
        // Known limit, pinned so that a change is visible.
        var logged = RunAgainstCapturingSink(
            $"dynamic? v = null; log.Information(LogCategory.App, \"{{A}}\", {values});");

        logged.Properties.Should().BeEmpty();
        logged.Message.Should().Be("{A}");
    }

    [Fact]
    public void Only_values_that_fit_the_context_overload_are_lost_after_a_category()
    {
        // The rule in the CHANGELOG, checked for every mix of these values up to
        // five: null (N), string (s), int (i), byte (b) and bool (t). A call that
        // does not bind to a typed overload loses its values. On .NET 9 and later
        // a single null binds to the LogProperty overload, with the same result.
        var text = new Dictionary<char, string>
        {
            ['N'] = "null", ['s'] = "\"x\"", ['i'] = "7", ['b'] = "(byte)3", ['t'] = "true",
        };
        var shapes = new List<string>();
        IEnumerable<string> longest = new[] { string.Empty };
        for (var count = 1; count <= 5; count++)
        {
            longest = longest.SelectMany(s => text.Keys.Select(k => s + k)).ToList();
            shapes.AddRange(longest);
        }

        static bool FitsContextOverload(string s) =>
            s[0] == 'N'
            && (s.Length < 2 || s[1] == 'N')
            && s.Skip(2).Take(2).All(v => v is 'N' or 's')
            && (s.Length < 5 || s[4] is 'i' or 'b');

        var compilation = Compile(string.Join("\n", shapes.Select(s =>
            $"log.Information(LogCategory.App, \"t\", {string.Join(", ", s.Select(v => text[v]))});")));
        Errors(compilation).Should().BeEmpty();
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var lost = tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(call => ((IMethodSymbol)model.GetSymbolInfo(call).Symbol!).Parameters)
            .Zip(shapes, (parameters, shape) => (parameters, shape))
            .Where(c => c.parameters.All(p => p.Name != "arg1"))
            .Select(c => c.shape).ToList();

        lost.Should().Equal(shapes.Where(FitsContextOverload));
        lost.Should().HaveCount(16);
    }

    [Theory]
    [InlineData("\"t\", \"a\", default, \"c\"", new object?[] { "a" })]
    [InlineData("\"t\", \"a\", default, null", new object?[] { "a" })]
    [InlineData("LogCategory.App, \"t\", \"a\", default, \"c\"", new object?[] { "a" })]
    [InlineData("LogCategory.App, \"t\", (string?)null, default", new object?[] { null })]
    [InlineData("LogCategory.App, \"t\", (string?)null, null, default", new object?[] { null, null })]
    public void Untyped_default_loses_itself_and_the_nulls_and_strings_after_it(
        string arguments, object?[] expected)
    {
        // Known limit: the default takes the place of the guard, and a string or
        // null after it becomes a property name.
        RunAgainstCapturingSink($"log.Information({arguments});")
            .Properties.Select(p => p.Value).Should().Equal(expected);
    }

    [Fact]
    public void Two_untyped_defaults_after_a_category_are_lost()
    {
        // Known limit. The build for .NET 9 and later has an overload that takes
        // LogProperty values, and this call can bind to it. The event then
        // has two properties without a name.
        const string call = "log.Information(LogCategory.App, \"{A} {B}\", default, default);";

        BoundOverload(Compile(call), call).Parameters.Select(p => p.Name)
            .Should().NotContain("arg1", "the call does not bind to a typed overload");
    }

    // The ways to log these values. The CHANGELOG names both.
    [Theory]
    [InlineData("arg1: null", new object?[] { null })]
    [InlineData("arg1: v", new object?[] { null })]
    [InlineData("arg1: null, arg2: null", new object?[] { null, null })]
    [InlineData("arg1: null, arg2: null, arg3: \"x\"", new object?[] { null, null, "x" })]
    [InlineData("arg1: default, arg2: default", new object?[] { null, null })]
    [InlineData("arg1: null, arg2: null, arg3: default", new object?[] { null, null, null })]
    [InlineData("(string?)null, default(string)", new object?[] { null, null })]
    [InlineData("(string?)null, null, default(string)", new object?[] { null, null, null })]
    [InlineData("(string?)null", new object?[] { null })]
    [InlineData("(string?)null, null", new object?[] { null, null })]
    [InlineData("(string?)null, null, \"x\"", new object?[] { null, null, "x" })]
    [InlineData("(object?)v, v", new object?[] { null, null })]
    [InlineData("null, null, null, null, null", new object?[] { null, null, null, null, null })]
    public void Null_values_after_a_category_reach_the_sink_when_named_or_cast(string values, object?[] expected)
    {
        RunAgainstCapturingSink($"dynamic? v = null; log.Information(LogCategory.App, \"{{A}}\", {values});")
            .Properties.Select(p => p.Value).Should().Equal(expected);
    }

    [Theory]
    [MemberData(nameof(LevelAndForm))]
    public void Dynamic_null_reaches_the_sink_on_every_level(string level, bool withCategory)
    {
        var category = withCategory ? "LogCategory.App, " : string.Empty;

        RunAgainstCapturingSink($"dynamic? v = null; log.{level}({category}\"{{A}} {{B}}\", \"a\", v);")
            .Properties.Select(p => p.Value).Should().Equal(new object?[] { "a", null });
    }

    [Fact]
    public void Untyped_null_is_named_from_the_argument_text_of_its_neighbours()
    {
        RunAgainstCapturingSink("log.Information(\"no holes\", user, null, 7);")
            .Properties.First().Name.Should().Be("User");
    }

    [Theory]
    [InlineData("dynamic? v = null; log.Information(\"{A} {B}\", \"a\", (object?)v);", null)]
    [InlineData("dynamic? v = \"b\"; log.Information(\"{A} {B}\", \"a\", v);", "b")]
    public void Dynamic_value_reaches_the_sink_when_it_has_a_type(string body, string? expected)
    {
        RunAgainstCapturingSink(body).Properties.Select(p => p.Value)
            .Should().Equal("a", expected);
    }

    public static IEnumerable<object[]> LevelNames() => Levels.Select(l => new object[] { l });

    [Theory]
    [MemberData(nameof(LevelNames))]
    public void Dictionary_followed_by_null_binds_to_the_context_overload(string level)
    {
        // Before the guard this bound to arity 1 and the dictionary was a value.
        const string dictionary =
            "new System.Collections.Generic.Dictionary<string, object?> { [\"k\"] = 1 }";
        var call = $"log.{level}(LogCategory.App, \"t\", {dictionary}, null);";
        var compilation = Compile(call);
        Errors(compilation).Should().BeEmpty();

        var bound = BoundOverload(compilation, call);

        bound.IsGenericMethod.Should().BeFalse();
        bound.Parameters[2].Name.Should().Be("context");

        var logged = RunAgainstCapturingSink(call);
        logged.Properties.Should().BeEmpty();
        logged.Context.Should().ContainKey("k");

        AssertBinds($"log.{level}(LogCategory.App, \"t\", arg1: {dictionary});", 1, expectCategory: true);
    }

    // ─── Interceptor: does the generated method mirror the overload? ─────

    public static IEnumerable<object[]> InterceptedArityAndForm() =>
        from arity in new[] { 1, 2, 8, 16 }
        from withCategory in new[] { false, true }
        select new object[] { arity, withCategory };

    [Theory]
    [MemberData(nameof(InterceptedArityAndForm))]
    public void Generated_interceptor_has_the_parameter_list_of_the_bound_overload(int arity, bool withCategory)
    {
        // The compiler requires equal parameter types. The generator skips a
        // call whose parameter count it does not know, so a mismatch there is
        // silent. The pinned Roslyn cannot emit a generic interceptor (CS9148),
        // so this test compares signatures. Interceptor.SmokeTests runs one.
        var category = withCategory ? "LogCategory.App, " : string.Empty;
        var call = $"log.Information({category}\"text\", {AllStrings(arity)});";
        var caller = Compile(call);
        var bound = BoundOverload(caller, call).OriginalDefinition;

        var updated = RunInterceptorGenerator(caller);

        Errors(updated).Should().BeEmpty("the generated interceptor must compile at C# 12");
        var interceptor = InterceptorsIn(updated)
            .Should().ContainSingle("the generator must intercept the call").Subject;

        interceptor.Arity.Should().Be(arity);
        interceptor.Parameters.Skip(1).Select(p => p.Type.ToDisplayString())
            .Should().Equal(bound.Parameters.Select(p => p.Type.ToDisplayString()));
    }

    [Theory]
    [InlineData("log.Information(\"no holes\", user, default, \"UserId\");")]
    [InlineData("log.Information(LogCategory.App, \"no holes\", user, default, \"UserId\");")]
    [InlineData("log.Information(\"no holes\", user, name1: \"UserId\");")]
    public void Call_with_an_explicit_name_is_not_intercepted(string call)
    {
        // An interceptor bakes the names in at compile time and ignores an
        // explicit name. Such a call must stay on the run-time path.
        InterceptorsIn(RunInterceptorGenerator(Compile(call))).Should().BeEmpty();

        RunAgainstCapturingSink(call).Properties.Single().Name.Should().Be("UserId");
    }

    [Theory]
    [InlineData("dynamic? v = null; log.Information(\"{A} {B}\", \"a\", v);")]
    [InlineData("dynamic v = \"b\"; log.Information(\"{A} {B}\", \"a\", v);")]
    [InlineData("dynamic v = \"b\"; log.Information(\"{A}\", v);")]
    [InlineData("dynamic v = \"b\"; log.Information(LogCategory.App, \"{A}\", v);")]
    public void Dynamic_call_is_not_intercepted(string body)
    {
        // A dynamic call has no overload at compile time.
        var updated = RunInterceptorGenerator(Compile(body));

        Errors(updated).Should().BeEmpty();
        InterceptorsIn(updated).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(InterceptedArityAndForm))]
    public void Interceptor_of_a_fallback_call_mirrors_the_object_overload(int arity, bool withCategory)
    {
        // At C# 12 a call whose values are all of type object binds to the
        // fallback. A generic interceptor has the wrong signature for it (CS9144).
        var category = withCategory ? "LogCategory.App, " : string.Empty;
        var values = string.Join(", ", Enumerable.Repeat("other", arity));
        var call = $"log.Information({category}\"text\", {values});";
        var caller = Compile("object other = 1; " + call);
        var bound = BoundOverload(caller, call);
        bound.IsGenericMethod.Should().BeFalse();

        var updated = RunInterceptorGenerator(caller);

        Errors(updated).Should().BeEmpty();
        var interceptor = InterceptorsIn(updated)
            .Should().ContainSingle("the generator must intercept the call").Subject;
        interceptor.IsGenericMethod.Should().BeFalse();
        interceptor.Parameters.Skip(1).Select(p => p.Type.ToDisplayString())
            .Should().Equal(bound.Parameters.Select(p => p.Type.ToDisplayString()));
        EmitCaller(updated);
    }

    [Fact]
    public void First_intercepted_fallback_call_of_a_template_allocates_nothing()
    {
        BytesOf("log.Information(\"first {A} {B}\", other, other);").Should().Be(0);
        BytesOf("log.Information(LogCategory.App, \"first16\", "
            + string.Join(", ", Enumerable.Repeat("other", 16)) + ");").Should().Be(0);
    }

    [Fact]
    public void Intercepted_fallback_call_allocates_nothing_when_the_name_cache_is_full()
    {
        var policy = MMP.Herald.Templating.PropertyNamingPolicy.Pascal;
        for (var i = 0; MMP.Herald.Templating.NameResolverCache.Count < MMP.Herald.Templating.NameResolverCache.CapacityLimit; i++)
        {
            // Only interned templates enter the cache.
            MMP.Herald.Templating.NameResolverCache.Resolve(
                policy, string.Intern($"fill {i}"), ReadOnlySpan<string>.Empty);
        }

        try
        {
            BytesOf("log.Information(\"late {A} {B}\", other, other);").Should().Be(0);
        }
        finally
        {
            MMP.Herald.Templating.NameResolverCache.Reset();
        }
    }

    [Fact]
    public void One_template_with_one_then_two_object_values_logs_both_events()
    {
        // These two calls are intercepted and do not use the run-time name
        // cache. The tests below cover the calls that use it.
        var sink = new CapturingBridge();

        RunIntercepted("object other = 1; log.Information(\"{X} {Y}\", other); log.Information(\"{X} {Y}\", other, other);",
            BuildLogger(sink, policy: null));

        sink.Captured.Select(e => e.Message).Should().Equal("1 {Y}", "1 1");
    }

    // Two calls that share one template and differ in the number of values.
    // {0} is the template expression.
    public static IEnumerable<object[]> CallsOfTwoArities() =>
        from calls in new[]
        {
            ("{0}, \"one\"", "{0}, \"one\", \"two\""),
            ("{0}, \"x\"", "{0}, \"x\", null"),
            ("{0}, 1", "{0}, 1, null"),
            ("{0}, \"x\"", "{0}, \"x\", late"),
            ("LogCategory.App, {0}, \"x\"", "LogCategory.App, {0}, \"x\", null"),
            ("{0}, \"x\"", "{0}, null, null"),
            ("{0}, null", "{0}, null, null"),
        }
        from longFirst in new[] { false, true }
        from template in new[] { "Hi {A}", "{X} {Y}" }
        select new object[] { template, calls.Item1, calls.Item2, longFirst };

    [Theory]
    [MemberData(nameof(CallsOfTwoArities))]
    public void One_template_with_two_value_counts_logs_both_events(
        string template, string shortCall, string longCall, bool longFirst)
    {
        AssertOrderDoesNotChangeTheEvents(
            Run, "\"" + template + "\"", shortCall, longCall, longFirst, policy: null);
    }

    [Theory]
    [InlineData("\"no holes\", city, 5", "\"no holes\", user", "User")]
    [InlineData("\"no holes\", city, zip, 5", "\"no holes\", user, town", "User", "Town")]
    [InlineData("LogCategory.App, \"no holes\", city, 5", "LogCategory.App, \"no holes\", user", "User")]
    [InlineData("\"no holes\", city, null", "\"no holes\", user", "User")]
    public void Short_call_after_a_longer_call_uses_the_names_of_its_own_arguments(
        string longCall, string shortCall, params string[] expected)
    {
        // Without holes, each name comes from the argument text. A name from the
        // cached array of the longer call would start with "City".
        var sink = new CapturingBridge();

        Run("var city = \"Oslo\"; var zip = 150; var town = \"Bergen\"; "
            + $"log.Information({longCall}); log.Information({shortCall});", BuildLogger(sink, policy: null));

        sink.Captured.Should().HaveCount(2);
        sink.Captured.First().Properties.First().Name.Should().Be("City");
        sink.Captured.Last().Properties.Select(p => p.Name).Should().Equal(expected);
    }

    // The routes that use the run-time name cache when the caller has interceptors.
    [Theory]
    [InlineData("dynamic value", "\"Hi {A}\"", "{0}, text", "{0}, text, null")]
    [InlineData("template in a variable", "held", "{0}, \"x\"", "{0}, \"x\", \"extra\"")]
    [InlineData("custom policy", "\"Hi {A}\"", "{0}, other", "{0}, other, other")]
    public void One_template_with_two_value_counts_logs_both_events_with_interceptors_on(
        string route, string template, string shortCall, string longCall)
    {
        var policy = route == "custom policy" ? new BracketPolicy() : null;

        foreach (var longFirst in new[] { false, true })
        {
            AssertOrderDoesNotChangeTheEvents(
                (body, logger) => RunIntercepted(body, logger),
                template, shortCall, longCall, longFirst, policy);
        }
    }

    // Each call must log the same event after the other call as it logs alone.
    private static void AssertOrderDoesNotChangeTheEvents(
        Action<string, StructuredLogger> run, string template,
        string shortCall, string longCall, bool longFirst, BracketPolicy? policy)
    {
        List<(string Message, string Properties)> LoggedBy(params string[] calls)
        {
            MMP.Herald.Templating.NameResolverCache.Reset();
            var sink = new CapturingBridge();
            var statements = calls.Select(c => $"log.Information({c.Replace("{0}", template)});");
            run("dynamic? late = null; dynamic text = \"x\"; object other = 1; "
                + "var held = \"Hi {A}\"; " + string.Concat(statements), BuildLogger(sink, policy));
            return sink.Captured
                .Select(e => (e.Message, string.Join("; ", e.Properties.Select(p => $"{p.Name}={p.Value}"))))
                .ToList();
        }

        var (first, second) = longFirst ? (longCall, shortCall) : (shortCall, longCall);

        LoggedBy(first, second).Should().Equal(LoggedBy(first).Concat(LoggedBy(second)));
    }

    public static IEnumerable<object[]> FallbackBodies() =>
        from policy in new[] { "pascal", "camel", "snake", "custom" }
        from arguments in new[]
        {
            "\"no holes\", other, other",
            "LogCategory.App, \"no holes\", other",
            "\"no holes\", user, null",
            "\"no holes\", null, \"UserId\"",
            "\"no holes\", null",
            "\"{UserId} {CityName}\", user, null",
            "\"no holes\", arg2: null, arg1: user",
            "LogCategory.App, \"no holes\", arg2: other, arg1: null",
            "arg1: null, template: \"{UserId}\"",
            "\"no holes\", other, other, name1: \"First\"",
            "\"no holes\", other, default, \"First\"",
            "\"no holes\", null, default",
        }
        select new object[] { policy, arguments };

    [Theory]
    [MemberData(nameof(FallbackBodies))]
    public void Fallback_call_logs_the_same_with_and_without_the_interceptor(string policy, string arguments)
    {
        var body = $"object other = 1; log.Information({arguments});";
        MMP.Herald.Templating.IPropertyNamingPolicy active = policy switch
        {
            "pascal" => MMP.Herald.Templating.PropertyNamingPolicy.Pascal,
            "camel" => MMP.Herald.Templating.PropertyNamingPolicy.Camel,
            "snake" => MMP.Herald.Templating.PropertyNamingPolicy.Snake,
            _ => new BracketPolicy(),
        };
        var intercepted = new CapturingBridge();

        var plain = RunAgainstCapturingSink(body, active);
        // The plain run cached its names, and the custom-policy branch reads that cache.
        MMP.Herald.Templating.NameResolverCache.Reset();
        RunIntercepted(body, BuildLogger(intercepted, active));

        var logged = intercepted.Captured.Should().ContainSingle().Subject;
        logged.Properties.Select(p => (p.Name, p.Value))
            .Should().Equal(plain.Properties.Select(p => (p.Name, p.Value)));
        logged.Message.Should().Be(plain.Message);
    }

    [Fact]
    public void Generated_names_follow_the_parameter_and_not_the_argument_position()
    {
        // The pinned Roslyn cannot emit a generic interceptor, so this reads the text.
        var updated = RunInterceptorGenerator(Compile(
            "var city = \"Oslo\"; log.Information(\"no holes\", arg2: city, arg1: user);"));

        updated.SyntaxTrees.Select(t => t.ToString()).Should().ContainSingle(t => t.Contains("Lane_Pascal_0"))
            .Which.Should().Contain("LogPropertyCompact.From(\"User\", arg1)")
            .And.Contain("LogPropertyCompact.From(\"City\", arg2)");
    }

    // A policy that is not built in, so the interceptor takes its last branch.
    private sealed class BracketPolicy : MMP.Herald.Templating.IPropertyNamingPolicy
    {
        public string Id => "bracket";

        public string[] ResolveAll(
            ReadOnlySpan<MMP.Herald.Templating.MessageTemplateToken.Property> tokens,
            ReadOnlySpan<string> argExprs)
        {
            var names = new string[argExprs.Length];
            for (var i = 0; i < names.Length; i++)
            {
                names[i] = $"[{(i < tokens.Length ? tokens[i].Name : argExprs[i])}]";
            }
            return names;
        }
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

    private static Compilation RunInterceptorGenerator(CSharpCompilation caller)
    {
        CSharpGeneratorDriver
            .Create(new[] { new InterceptorGenerator().AsSourceGenerator() }, parseOptions: ParseOptions)
            .RunGeneratorsAndUpdateCompilation(caller, out var updated, out _);
        return updated;
    }

    private static IEnumerable<IMethodSymbol> InterceptorsIn(Compilation compilation) =>
        compilation
            .GetSymbolsWithName(n => n.StartsWith("Intercepted_", StringComparison.Ordinal), SymbolFilter.Member)
            .OfType<IMethodSymbol>();

    private static LogEvent RunAgainstCapturingSink(
        string body, MMP.Herald.Templating.IPropertyNamingPolicy? policy = null)
    {
        var sink = new CapturingBridge();
        Run(body, BuildLogger(sink, policy));

        return sink.Captured.Should().ContainSingle().Subject;
    }

    private static void Run(string body, StructuredLogger logger)
    {
        var compilation = Compile(body);
        Errors(compilation).Should().BeEmpty($"`{body}` must compile at C# 12");
        Run(EmitCaller(compilation), logger);
    }

    private static Type RunIntercepted(string body, StructuredLogger logger)
    {
        var updated = RunInterceptorGenerator(Compile(body));
        Errors(updated).Should().BeEmpty($"`{body}` must compile with its interceptors");
        var caller = EmitCaller(updated);
        Run(caller, logger);
        return caller;
    }

    // Bytes that one call allocates the first time it runs. A call before it
    // with another template warms the path.
    private static long BytesOf(string call)
    {
        var logger = QuickLogBuilder.Create()
            .WithNullSink()
            .WithMinimumLevel("trace")
            .SuppressNamingPolicyAnnouncement()
            .BuildAndCommit()
            .Logger;
        var caller = RunIntercepted($$"""
            object other = "o";
            log.Information("warm {A} {B}", other, other);
            Bytes = System.GC.GetAllocatedBytesForCurrentThread();
            {{call}}
            Bytes = System.GC.GetAllocatedBytesForCurrentThread() - Bytes;
            """, logger);
        return (long)caller.GetField("Bytes")!.GetValue(null)!;
    }

    private static StructuredLogger BuildLogger(
        CapturingBridge sink, MMP.Herald.Templating.IPropertyNamingPolicy? policy)
    {
        var builder = QuickLogBuilder.Create()
            .WithBridge(sink)
            .WithMinimumLevel("trace")
            .SuppressNamingPolicyAnnouncement();
        if (policy is not null) builder = builder.WithNamingPolicy(policy);
        return builder.BuildAndCommit().Logger;
    }

    private static Type EmitCaller(Compilation compilation)
    {
        using var image = new MemoryStream();
        compilation.Emit(image).Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty("the caller assembly must emit");
        return Assembly.Load(image.ToArray()).GetType("Caller")!;
    }

    private static void Run(Type caller, StructuredLogger logger) =>
        caller.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, new object[] { logger });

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
                public static long Bytes;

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

    // Loaded once: this class compiles more than 100 small snippets.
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
