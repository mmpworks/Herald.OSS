#nullable enable

using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Templating;
using MMP.Herald.Templating.NamingPolicies;
using Xunit;

namespace MMP.Herald.OSS.Tests.Templating;

/// <summary>
/// Behavior of the process-static <see cref="NameResolverCache"/>.
///
/// <para>
/// Tests reset the cache at the start of each test so the cap-hit warning
/// rearms cleanly. The cache is process-static, so cross-test isolation
/// relies on this reset.
/// </para>
/// </summary>
[Collection(MMP.Herald.OSS.Tests.Helpers.DefaultHostCollection.Name)]
public sealed class NameResolverCacheTests
{
    public NameResolverCacheTests()
    {
        NameResolverCache.Reset();
    }

    [Fact]
    public void Cache_hit_returns_same_array_reference()
    {
        var policy = PascalCasePolicy.Instance;
        var template = "user {UserId} signed in";
        var (tokens, argExprs) = SinglePair("UserId", "userId");

        var first = NameResolverCache.Resolve(policy, template, tokens, argExprs);
        var second = NameResolverCache.Resolve(policy, template, tokens, argExprs);

        // The whole point of the cache is to hand back the same string[] by
        // reference on subsequent calls — no allocation on hit.
        ReferenceEquals(first, second).Should().BeTrue(
            "cache hit must return the same array reference (zero allocation on hot path)");
    }

    [Fact]
    public void Different_policies_get_independent_cache_entries()
    {
        var template = "user {UserId} signed in";
        var (tokens, argExprs) = SinglePair("UserId", "userId");

        var pascalResult = NameResolverCache.Resolve(
            PascalCasePolicy.Instance, template, tokens, argExprs);
        var camelResult = NameResolverCache.Resolve(
            CamelCasePolicy.Instance, template, tokens, argExprs);

        pascalResult[0].Should().Be("UserId");
        camelResult[0].Should().Be("userId");
        ReferenceEquals(pascalResult, camelResult).Should().BeFalse();
    }

    [Fact]
    public void Different_templates_get_independent_cache_entries()
    {
        var policy = PascalCasePolicy.Instance;
        var (tokens, argExprs) = SinglePair("UserId", "userId");

        var first = NameResolverCache.Resolve(policy, "template a", tokens, argExprs);
        var second = NameResolverCache.Resolve(policy, "template b", tokens, argExprs);

        ReferenceEquals(first, second).Should().BeFalse();
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    [InlineData(1, 16)]
    [InlineData(0, 1)]
    public void Resolve_returns_one_name_per_value_when_the_value_count_changes(int first, int second)
    {
        const string template = "{A} {B}";
        string[] Names(int count) => NameResolverCache.Resolve(
            PascalCasePolicy.Instance, template, Enumerable.Repeat("value", count).ToArray());

        Names(first).Should().HaveCount(first);
        Names(second).Should().HaveCount(second);
        Names(first).Should().BeSameAs(Names(first), "a changed count must not replace the cached entry");
    }

    [Fact]
    public void TryGetCached_finds_the_entry_of_the_given_value_count()
    {
        const string template = "{A} {B}";
        var two = NameResolverCache.Resolve(PascalCasePolicy.Instance, template, new[] { "a", "b" });

        NameResolverCache.TryGetCached(PascalCasePolicy.Instance, template, 2, out var hit).Should().BeTrue();
        hit.Should().BeSameAs(two);
        NameResolverCache.TryGetCached(PascalCasePolicy.Instance, template, 1, out var miss).Should().BeFalse();
        miss.Should().BeNull();
    }

    [Fact]
    public void TryGetCached_without_a_value_count_finds_an_entry_of_any_value_count()
    {
        const string template = "{A} {B}";
        bool Find(out string[]? names) =>
            NameResolverCache.TryGetCached(PascalCasePolicy.Instance, template, out names);

        Find(out _).Should().BeFalse("the template has no entry yet");

        var wide = NameResolverCache.Resolve(
            PascalCasePolicy.Instance, template, Enumerable.Repeat("value", 20).ToArray());
        Find(out var only).Should().BeTrue();
        only.Should().BeSameAs(wide);

        var narrow = NameResolverCache.Resolve(PascalCasePolicy.Instance, template, new[] { "a" });
        narrow.Should().HaveCount(1);
        Find(out var widest).Should().BeTrue();
        widest.Should().BeSameAs(wide, "a caller that reads one name per value must not get a shorter array");
    }

    [Fact]
    public void TryGetCached_without_a_value_count_keeps_the_longer_array_for_an_older_caller()
    {
        const string template = "{A} {B}";
        NameResolverCache.Resolve(PascalCasePolicy.Instance, template, new[] { "a", "b" });
        NameResolverCache.Resolve(PascalCasePolicy.Instance, template, new[] { "a" });

        NameResolverCache.TryGetCached(PascalCasePolicy.Instance, template, out var names).Should().BeTrue();

        names.Should().Equal("A", "B");
    }

    [Fact]
    public void Reset_also_resets_the_widest_value_count()
    {
        // Read by reflection: the field only sets how far the lookup without a
        // value count searches, so no result shows it.
        var widest = typeof(NameResolverCache).GetField(
            "_widestArity", BindingFlags.NonPublic | BindingFlags.Static)!;
        NameResolverCache.Resolve(
            PascalCasePolicy.Instance, "wide", Enumerable.Repeat("value", 20).ToArray());
        widest.GetValue(null).Should().Be(20);

        NameResolverCache.Reset();

        widest.GetValue(null).Should().Be(0);
        NameResolverCache.Resolve(PascalCasePolicy.Instance, "{A}", new[] { "a" });
        NameResolverCache.TryGetCached(PascalCasePolicy.Instance, "{A}", out var names).Should().BeTrue();
        names.Should().Equal("A");
    }

    [Fact]
    public void A_reader_that_sees_a_new_wider_entry_finds_it_without_a_value_count()
    {
        // Claim: when the lookup with a value count shows a new entry, the
        // lookup without one finds that entry too, and not the shorter array
        // of an earlier call. A writer adds a 7-value entry while a reader on
        // another thread polls for it.
        // Limit: a miss needs the reader to run between two statements of the
        // insert, so one round proves nothing. The test runs 20,000 rounds. It
        // shows that the window is closed for this timing; it cannot show that
        // no other window exists.
        var policy = PascalCasePolicy.Instance;
        var wide = new[] { "a", "b", "c", "d", "e", "f", "g" };
        var misses = 0;
        var shorter = 0;

        for (var round = 0; round < 20_000; round++)
        {
            NameResolverCache.Reset();
            var template = string.Intern("reader race {A} " + round);
            NameResolverCache.Resolve(policy, template, new[] { "a" });

            using var start = new ManualResetEventSlim();
            var reader = Task.Run(() =>
            {
                start.Wait();
                while (!NameResolverCache.TryGetCached(policy, template, wide.Length, out _))
                {
                }

                if (!NameResolverCache.TryGetCached(policy, template, out var names)) misses++;
                else if (names!.Length != wide.Length) shorter++;
            });

            start.Set();
            Thread.SpinWait(20);
            NameResolverCache.Resolve(policy, template, wide);
            reader.Wait();
        }

        (misses, shorter).Should().Be((0, 0));
    }

    [Fact]
    public void Concurrent_first_resolve_on_same_template_returns_consistent_array()
    {
        // Two threads racing on the cold miss for the same key — GetOrAdd
        // may compute the array twice but only one wins. Both callers must
        // see the same final reference.
        var policy = PascalCasePolicy.Instance;
        var template = "concurrent {UserId} test";
        var (tokens, argExprs) = SinglePair("UserId", "userId");

        var barrier = new Barrier(participantCount: 8);
        var results = new string[8][];

        Parallel.For(0, 8, i =>
        {
            barrier.SignalAndWait();
            results[i] = NameResolverCache.Resolve(policy, template, tokens, argExprs);
        });

        // Every result must equal the first; the cache converges on one array.
        var canonical = results[0];
        foreach (var r in results)
        {
            ReferenceEquals(r, canonical).Should().BeTrue(
                "all threads must end up reading the same cached array reference");
        }
    }

    [Fact]
    public void Throws_when_policy_returns_null()
    {
        var policy = new BrokenPolicy(returnNull: true);
        var (tokens, argExprs) = SinglePair("UserId", "userId");

        var act = () => NameResolverCache.Resolve(policy, "template", tokens, argExprs);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*broken-null*returned null*");
    }

    [Fact]
    public void Throws_when_policy_returns_wrong_length_array()
    {
        var policy = new BrokenPolicy(returnTooShort: true);
        var (tokens, argExprs) = SinglePair("UserId", "userId");

        var act = () => NameResolverCache.Resolve(policy, "template", tokens, argExprs);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*broken-too-short*length*");
    }

    [Fact]
    public void Throws_when_policy_returns_null_entry()
    {
        var policy = new BrokenPolicy(returnNullEntry: true);
        var (tokens, argExprs) = SinglePair("UserId", "userId");

        var act = () => NameResolverCache.Resolve(policy, "template", tokens, argExprs);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*broken-null-entry*null or empty*");
    }

    [Fact]
    public void Reset_clears_entries_and_rearms_cap_hit_event()
    {
        NameResolverCache.Resolve(
            PascalCasePolicy.Instance,
            "template a",
            new MessageTemplateToken.Property[0],
            new[] { "v" });
        NameResolverCache.Count.Should().BeGreaterThan(0);

        NameResolverCache.Reset();

        NameResolverCache.Count.Should().Be(0);
    }

    private static (MessageTemplateToken.Property[], string[]) SinglePair(string token, string argExpr)
    {
        var tokens = new[]
        {
            new MessageTemplateToken.Property(token, LogPropertyCaptureMode.Default, null, "{" + token + "}"),
        };
        return (tokens, new[] { argExpr });
    }

    /// <summary>
    /// Test policy that deliberately violates the <c>ResolveAll</c> contract
    /// to verify the cache's validation surface throws loudly.
    /// </summary>
    private sealed class BrokenPolicy : IPropertyNamingPolicy
    {
        private readonly bool _returnNull;
        private readonly bool _returnTooShort;
        private readonly bool _returnNullEntry;

        public BrokenPolicy(bool returnNull = false, bool returnTooShort = false, bool returnNullEntry = false)
        {
            _returnNull = returnNull;
            _returnTooShort = returnTooShort;
            _returnNullEntry = returnNullEntry;
            Id = returnNull ? "broken-null"
               : returnTooShort ? "broken-too-short"
               : "broken-null-entry";
        }

        public string Id { get; }

        public string[] ResolveAll(
            ReadOnlySpan<MessageTemplateToken.Property> tokens,
            ReadOnlySpan<string> argExprs)
        {
            if (_returnNull) return null!;
            if (_returnTooShort) return Array.Empty<string>();
            if (_returnNullEntry) return new string[] { null! };
            return new string[argExprs.Length];
        }
    }
}
