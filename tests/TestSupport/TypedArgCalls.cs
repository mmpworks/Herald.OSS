#nullable enable

using System;
using System.Collections.Generic;
using MMP.Herald.Events;
using MMP.Herald.Pipeline;
using Xunit;

namespace MMP.Herald.OSS.Tests.TestSupport;

/// <summary>
/// Typed-args log calls as a consumer writes them, one per argument shape. The
/// allocation tests and the value tests run the same list, so a shape that is
/// checked for bytes is also checked for content.
/// </summary>
public static class TypedArgCalls
{
    public sealed record Call(int Arity, Action<StructuredLogger, int> Send);

    private static readonly DateTime When = new(2026, 5, 15, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTimeOffset WhenOffset = new(2026, 5, 15, 12, 0, 0, TimeSpan.FromHours(-5));
    private static readonly Guid Id = new("6f9619ff-8b86-d011-b42d-00cf4fc964ff");
    private const string? NoText = null;

    private static readonly Dictionary<string, Call> Calls = new()
    {
        ["no args"] = new(0, static (log, i) => log.Information(LogCategory.App, "hello")),

        ["int"] = new(1, static (log, i) => log.Information(LogCategory.App, "a {A}", i)),
        ["long"] = new(1, static (log, i) => log.Information(LogCategory.App, "a {A}", (long)i << 33)),
        ["double"] = new(1, static (log, i) => log.Information(LogCategory.App, "a {A}", i * 0.25)),
        ["bool"] = new(1, static (log, i) => log.Information(LogCategory.App, "a {A}", (i & 1) == 0)),
        ["DateTime"] = new(1, static (log, i) => log.Information(LogCategory.App, "a {A}", When.AddTicks(i))),
        ["TimeSpan"] = new(1, static (log, i) => log.Information(LogCategory.App, "a {A}", TimeSpan.FromTicks(i))),
        ["Guid"] = new(1, static (log, i) => log.Information(LogCategory.App, "a {A}", Id)),
        ["decimal"] = new(1, static (log, i) => log.Information(LogCategory.App, "a {A}", i * 0.01m)),
        ["DateTimeOffset"] = new(1, static (log, i) => log.Information(LogCategory.App, "a {A}", WhenOffset.AddTicks(i))),
        ["string"] = new(1, static (log, i) => log.Information(LogCategory.App, "a {A}", "alpha")),
        ["null string"] = new(1, static (log, i) => log.Information(LogCategory.App, "a {A}", NoText)),

        ["int, double"] = new(2, static (log, i) => log.Information(LogCategory.App, "a {A} b {B}", i, i * 0.25)),
        ["three doubles"] = new(3, static (log, i) => log.Information(LogCategory.App, "at {X} {Y} {Z}", i * 0.5, i * 0.25, 1.5)),
        ["four ints"] = new(4, static (log, i) => log.Information(LogCategory.App, "{A} {B} {C} {D}", i, i + 1, i + 2, i + 3)),
        ["four strings"] = new(4, static (log, i) => log.Information(LogCategory.App, "{A} {B} {C} {D}", "a", "b", "c", "d")),
        ["string, int, decimal, Guid"] = new(4, static (log, i) => log.Information(LogCategory.App, "{A} {B} {C} {D}", "a", i, 9.99m, Id)),
        ["eight ints"] = new(8, static (log, i) => log.Information(LogCategory.App,
            "{A} {B} {C} {D} {E} {F} {G} {H}", i, i + 1, i + 2, i + 3, i + 4, i + 5, i + 6, i + 7)),
        ["eight strings"] = new(8, static (log, i) => log.Information(LogCategory.App,
            "{A} {B} {C} {D} {E} {F} {G} {H}", "a", "b", "c", "d", "e", "f", "g", "h")),
        ["eight mixed"] = new(8, static (log, i) => log.Information(LogCategory.App,
            "{A} {B} {C} {D} {E} {F} {G} {H}", i, 7L, 0.5, true, When, 1.10m, Id, "h")),
    };

    public static TheoryData<string> Names
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (var name in Calls.Keys) data.Add(name);
            return data;
        }
    }

    public static Call Get(string name) => Calls[name];
}
