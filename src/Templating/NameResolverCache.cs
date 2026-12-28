// Copyright (c) 2026 MMPWorks LLC
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.
#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MMP.Herald.Diagnostics;

namespace MMP.Herald.Templating;

/// <summary>
/// Process-static resolved-name cache used by the typed-args runtime dispatch
/// path. Maps a <see cref="NameCacheKey"/> → a Herald-owned frozen
/// <see cref="string"/> array of resolved property names indexed by slot.
///
/// <para>
/// <b>Design choice — frozen-at-cap, not LRU.</b> A true LRU on the hot path
/// needs to update access-order on every cache hit, which means a write lock
/// (or at least a concurrent linked-list update) per dispatch. That destroys
/// the zero-allocation accept-path Herald is built around. Instead, the cache
/// fills up to <see cref="CapacityLimit"/> entries and then stops adding.
/// One-shot warning event fires the first time the cap is hit so an operator
/// can audit template cardinality or raise the cap.
/// </para>
///
/// <para>
/// <b>Cache key — policy identity + template + number of values + optional
/// discriminator.</b>
/// The policy reference is the unique-identity carrier; two custom policies
/// that both report <c>Id = "kebab"</c> are still distinct cache slots because
/// their references differ. <c>Id</c> stays in the public surface for JSON
/// round-trip and display only. A template used with one value and with two
/// values takes two slots, because each array has one name per value. The
/// <c>Discriminator</c> slot is reserved
/// for future per-tenant / per-template overrides; V1 always passes null.
/// </para>
///
/// <para>
/// <b>Cold-miss validation.</b> When a policy's <c>ResolveAll</c> returns a
/// new array, the cache validates length and non-null entries before caching.
/// A contract violation is loud — it throws — so a buggy custom policy
/// surfaces at first call rather than silently corrupting events.
/// </para>
/// </summary>
public static class NameResolverCache
{
    /// <summary>
    /// Maximum number of <see cref="NameCacheKey"/> entries the cache will
    /// hold. Once full, further unique templates fall through to a per-call
    /// <c>ResolveAll</c> invocation (paying the cold-miss cost on every
    /// dispatch for that template). 8192 covers the closed-set expectation
    /// for app-code templates by a comfortable margin while keeping the
    /// worst-case memory bound to ~256 KB of references plus the string
    /// heap they point into.
    /// </summary>
    public const int CapacityLimit = 8192;

    private static readonly ConcurrentDictionary<NameCacheKey, string[]> _entries = new();

    // Largest number of values any entry was stored for. An insert raises it
    // after the entry is stored, and Reset clears it before the entries. In
    // that order, an entry that survives a concurrent Reset is still in range.
    private static int _widestArity;

    private static int _onCapHitFired; // 0/1, set via Interlocked.Exchange.

    // Throttle window for the repeating RuntimeNotice surfacing. The cap-hit
    // event fires exactly once (back-compat), but the runtime-notice channel
    // gets a fresh Warning every CapHitNoticeThrottleTicks so a multi-tenant
    // host that crossed the cap weeks ago keeps seeing the signal — closes
    // the "silent cliff" the principal review flagged. Bound to once-per-
    // second so a burst of cold-miss dispatches cannot flood the channel.
    private static long _lastCapHitNoticeTicks; // Environment.TickCount64.
    private const long CapHitNoticeThrottleMs = 1000;

    // Single MessageTemplateParser instance reused across the process.
    // Parsing is stateless aside from configuration; the default options
    // (LiteralFirst strategy, empty destructuring registry) are what the
    // generator-emitted dispatch path needs — destructuring only affects
    // rendering, not the property-name tokens we extract here.
    private static readonly MessageTemplateParser _parser = new();

    /// <summary>
    /// Fires exactly once, the first time an insert is dropped because the
    /// cache reached <see cref="CapacityLimit"/>. Carries the policy id and
    /// the offending template so an operator can audit cardinality. Re-arms
    /// only when <see cref="Reset"/> is called (tests / hot-reload).
    ///
    /// <para>
    /// Subscribers that want a recurring signal (multi-tenant hosts where
    /// the cap is crossed once and the silent-cliff regression persists)
    /// should listen on <see cref="HeraldRuntimeMessages.OnNotice"/> for
    /// notices with source <c>NameResolverCache</c> and severity
    /// <see cref="NoticeSeverity.Warning"/> instead. The runtime-notice
    /// channel re-fires per cap-hit (throttled to once per second so a
    /// burst of dispatches cannot flood the channel).
    /// </para>
    /// </summary>
    public static event Action<string, string>? OnCapacityHit;

    /// <summary>
    /// Cache-only lookup for a template, whatever the number of values. When
    /// the template is cached for more than one number of values, the result
    /// is the array with the most names, so it is not shorter than the array
    /// of an earlier call. Code that knows the number of values uses
    /// <see cref="TryGetCached(IPropertyNamingPolicy,string,int,out string[])"/>,
    /// which does one dictionary lookup; this overload does one per number of
    /// values until it finds an entry.
    /// </summary>
    public static bool TryGetCached(
        IPropertyNamingPolicy policy,
        string template,
        out string[]? cached)
    {
        if (policy is null) throw new ArgumentNullException(nameof(policy));
        if (template is null) throw new ArgumentNullException(nameof(template));

        for (var arity = Volatile.Read(ref _widestArity); arity >= 0; arity--)
        {
            if (TryGetCached(policy, template, arity, out cached)) return true;
        }
        cached = null;
        return false;
    }

    /// <summary>
    /// Cache-only lookup for a call with <paramref name="arity"/> values. On
    /// a hit, <paramref name="cached"/> has one name per value. The generated
    /// typed-args overloads call this first and build the array of argument
    /// texts only when it returns <c>false</c>, so a hit allocates nothing.
    /// </summary>
    public static bool TryGetCached(
        IPropertyNamingPolicy policy,
        string template,
        int arity,
        out string[]? cached)
    {
        if (policy is null) throw new ArgumentNullException(nameof(policy));
        if (template is null) throw new ArgumentNullException(nameof(template));

        return _entries.TryGetValue(new NameCacheKey(policy, template, arity), out cached);
    }

    /// <summary>
    /// Resolve property names for one template and number of values, one name
    /// per entry in <paramref name="argExprs"/>. On cache hit
    /// returns the cached array by reference, zero allocation. On miss, parses
    /// the template, calls <see cref="IPropertyNamingPolicy.ResolveAll"/>,
    /// validates the result, freezes it into a Herald-owned array, and caches
    /// it (when below the cap). When the cap is hit, the resolution still runs
    /// but the result is not cached.
    /// </summary>
    /// <remarks>
    /// This is the entry point the source-generated typed-args dispatchers
    /// call: they pass the raw template string + the caller-argument-
    /// expression names. Parsing happens once per unique template on the
    /// cold miss path, then never again for that template.
    /// </remarks>
    public static string[] Resolve(
        IPropertyNamingPolicy policy,
        string template,
        ReadOnlySpan<string> argExprs)
        => Resolve(policy, template, argExprs, out _);

    /// <summary>
    /// Diagnostics-aware no-token overload. Same parsing + caching semantics
    /// as <see cref="Resolve(IPropertyNamingPolicy,string,ReadOnlySpan{string})"/>;
    /// also reports whether the result came from the cache.
    /// </summary>
    public static string[] Resolve(
        IPropertyNamingPolicy policy,
        string template,
        ReadOnlySpan<string> argExprs,
        out bool wasCacheHit)
    {
        if (policy is null) throw new ArgumentNullException(nameof(policy));
        if (template is null) throw new ArgumentNullException(nameof(template));

        var key = new NameCacheKey(policy, template, argExprs.Length);

        if (_entries.TryGetValue(key, out var cached))
        {
            wasCacheHit = true;
            return cached;
        }

        wasCacheHit = false;

        // Parse + extract property tokens once per unique template. The
        // resulting array is stack-friendly for typical arities (1-4) but
        // fall through to a heap array for longer templates; either way
        // the parse cost amortises to zero on every subsequent call.
        var parsed = _parser.Parse(template);
        var propertyTokens = ExtractPropertyTokens(parsed.Tokens);

        var resolved = ResolveAndValidate(policy, propertyTokens, argExprs);
        return CacheOrPassThrough(key, template, policy, resolved);
    }

    /// <summary>
    /// Tokens-supplied overload. Used by tests that want to drive the cache
    /// with explicit token lists (e.g. exercising a policy against
    /// hand-constructed inputs without round-tripping through the parser).
    /// </summary>
    public static string[] Resolve(
        IPropertyNamingPolicy policy,
        string template,
        ReadOnlySpan<MessageTemplateToken.Property> tokens,
        ReadOnlySpan<string> argExprs)
        => Resolve(policy, template, tokens, argExprs, out _);

    /// <summary>
    /// Diagnostics-aware overload. Same resolution semantics as
    /// <see cref="Resolve(IPropertyNamingPolicy,string,ReadOnlySpan{MessageTemplateToken.Property},ReadOnlySpan{string})"/>;
    /// also reports whether the result came from the cache. Callers that
    /// track hit/miss diagnostics use this variant to avoid a second
    /// dictionary lookup.
    /// </summary>
    public static string[] Resolve(
        IPropertyNamingPolicy policy,
        string template,
        ReadOnlySpan<MessageTemplateToken.Property> tokens,
        ReadOnlySpan<string> argExprs,
        out bool wasCacheHit)
    {
        if (policy is null) throw new ArgumentNullException(nameof(policy));
        if (template is null) throw new ArgumentNullException(nameof(template));

        var key = new NameCacheKey(policy, template, argExprs.Length);

        if (_entries.TryGetValue(key, out var cached))
        {
            wasCacheHit = true;
            return cached;
        }

        wasCacheHit = false;
        var resolved = ResolveAndValidate(policy, tokens, argExprs);
        return CacheOrPassThrough(key, template, policy, resolved);
    }

    /// <summary>
    /// Cache-insert decision shared by every <c>Resolve</c> miss path. The
    /// caller has already resolved + validated the names; this method decides
    /// whether the result is durable enough to cache, then inserts under the
    /// frozen-at-cap and race-safety rules.
    ///
    /// <para>
    /// <b>Interned-only insert.</b> Because <see cref="NameCacheKey"/> keys the
    /// template by reference identity, only interned strings produce a stable
    /// reference that future calls can match. Typed-args templates are
    /// compile-time literals (interned) and take the cached fast path.
    /// Runtime-built / interpolated / concatenated templates get a fresh
    /// reference per call: caching them would (a) never hit again and (b) add a
    /// new slot on every dispatch, marching the cache toward the cap with dead
    /// entries. So when the template is not interned we resolve-and-return
    /// without inserting — identical cost to an uncached template today, and a
    /// rare shape on the typed-args path.
    /// </para>
    /// </summary>
    private static string[] CacheOrPassThrough(
        NameCacheKey key,
        string template,
        IPropertyNamingPolicy policy,
        string[] resolved)
    {
        // Non-interned template → reference key is unstable; skip the insert.
        if (string.IsInterned(template) is null)
        {
            return resolved;
        }

        // Frozen-at-cap: if the cache is already full, skip the insert and fire
        // the warning. The caller still gets a correct result; the only
        // consequence is paying the cold cost again next time.
        if (_entries.Count >= CapacityLimit)
        {
            FireCapHitOnce(policy.Id, template);
            return resolved;
        }

        // GetOrAdd handles the race where two threads miss simultaneously —
        // the loser's array is discarded, the winner's stays in the cache.
        //
        // The widest value count goes up BEFORE the entry is stored, so a
        // reader that can see the entry also searches that far. It goes up
        // again AFTER, for an insert that a concurrent Reset() crossed: Reset
        // clears the count first and the entries second.
        RaiseWidestArity(key.Arity);
        var stored = _entries.GetOrAdd(key, resolved);
        RaiseWidestArity(key.Arity);
        return stored;
    }

    private static void RaiseWidestArity(int arity)
    {
        var widest = Volatile.Read(ref _widestArity);
        while (arity > widest)
        {
            var seen = Interlocked.CompareExchange(ref _widestArity, arity, widest);
            if (seen == widest) return;
            widest = seen;
        }
    }

    /// <summary>
    /// Test / hot-reload helper. Clears all cached entries and rearms the
    /// capacity-hit warning. Not for production hot-path use.
    /// </summary>
    public static void Reset()
    {
        Volatile.Write(ref _widestArity, 0);
        _entries.Clear();
        Interlocked.Exchange(ref _onCapHitFired, 0);
        Interlocked.Exchange(ref _lastCapHitNoticeTicks, 0);
    }

    /// <summary>Current number of cached entries. Test-visibility only.</summary>
    public static int Count => _entries.Count;

    /// <summary>Snapshot of cached policy types. Diagnostic-only.</summary>
    public static IReadOnlyCollection<Type> CachedPolicyTypes =>
        _entries.Keys.Select(k => k.Policy.GetType()).Distinct().ToArray();

    /// <summary>
    /// Filter the mixed token list down to just the property placeholders.
    /// Text tokens drive rendering (the human-readable message string) but
    /// have no role in property naming. Most templates have 0-16 property
    /// tokens; we accept the small allocation here rather than streaming
    /// because the result lands in the long-lived cache slot.
    /// </summary>
    private static MessageTemplateToken.Property[] ExtractPropertyTokens(
        IReadOnlyList<MessageTemplateToken> tokens)
    {
        // First count to size the array exactly — avoids a List<T> grow
        // sequence in the typical case. Cognitive Complexity note: the
        // single-pass form below would be cleaner with LINQ.OfType<>().
        // We avoid LINQ here because the cache populator is called once
        // per unique template and the allocation pattern matters at
        // process startup when N templates miss in a burst.
        var count = 0;
        foreach (var t in tokens)
        {
            if (t is MessageTemplateToken.Property) count++;
        }

        var result = new MessageTemplateToken.Property[count];
        var i = 0;
        foreach (var t in tokens)
        {
            if (t is MessageTemplateToken.Property p)
            {
                result[i++] = p;
            }
        }
        return result;
    }

    private static string[] ResolveAndValidate(
        IPropertyNamingPolicy policy,
        ReadOnlySpan<MessageTemplateToken.Property> tokens,
        ReadOnlySpan<string> argExprs)
    {
        var result = policy.ResolveAll(tokens, argExprs);

        if (result is null)
        {
            throw new InvalidOperationException(
                $"Naming policy '{policy.Id}' ({policy.GetType().FullName}) " +
                "returned null from ResolveAll. Policies must return a non-null array.");
        }

        if (result.Length != argExprs.Length)
        {
            throw new InvalidOperationException(
                $"Naming policy '{policy.Id}' ({policy.GetType().FullName}) " +
                $"returned an array of length {result.Length} for {argExprs.Length} " +
                "slots. Returned array length must equal argExprs length.");
        }

        for (var i = 0; i < result.Length; i++)
        {
            if (string.IsNullOrEmpty(result[i]))
            {
                throw new InvalidOperationException(
                    $"Naming policy '{policy.Id}' ({policy.GetType().FullName}) " +
                    $"returned a null or empty name at slot {i}. Names must be " +
                    "non-null and non-empty.");
            }
        }

        return result;
    }

    private static void FireCapHitOnce(string policyId, string template)
    {
        // CompareExchange so the OnCapacityHit event fires exactly once
        // across all concurrent threads racing on a cap-hit. The repeating
        // RuntimeNotice path below covers the "silent cliff after the first
        // hit" regression the principal review flagged — the legacy event
        // stays one-shot so existing subscribers are not flooded.
        if (Interlocked.CompareExchange(ref _onCapHitFired, 1, 0) == 0)
        {
            OnCapacityHit?.Invoke(policyId, template);
        }

        PublishCapHitNotice(policyId, template);
    }

    // Throttled re-fire on the runtime-notice channel. Multi-tenant hosts
    // that crossed the cap weeks ago keep seeing the warning every second
    // so an operator can still surface the cardinality issue from a
    // dashboard poll — closes the "fires once per process lifetime, then
    // silent forever" cliff the review called out. Allocation is bounded:
    // one notice per second per cap-hit burst.
    private static void PublishCapHitNotice(string policyId, string template)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastCapHitNoticeTicks);

        // First miss after a Reset (last == 0) always fires. Subsequent
        // misses fire only after the throttle window has elapsed.
        if (last != 0 && (now - last) < CapHitNoticeThrottleMs)
        {
            return;
        }

        // CAS so a burst of concurrent cap-hits inside the same window
        // produces at most one notice. The loser threads observe the
        // updated last-fired tick on the next call and stay quiet.
        if (Interlocked.CompareExchange(ref _lastCapHitNoticeTicks, now, last) != last)
        {
            return;
        }

        HeraldRuntimeMessages.Publish(
            source: nameof(NameResolverCache),
            message: $"NameResolverCache reached its {CapacityLimit}-entry cap; subsequent unique templates will re-run ResolveAll on every dispatch (most recent miss: policy='{policyId}', template='{template}').",
            severity: NoticeSeverity.Warning);
    }
}
