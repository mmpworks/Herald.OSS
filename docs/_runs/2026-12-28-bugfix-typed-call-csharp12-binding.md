# Bugfix run: a typed log call compiled with C# 12 lost its trailing text value

Date: 2026-12-28. Branch: `fix/typed-call-binds-on-csharp-12`. Lane: heavy (shared public surface, generator, seven review rounds).

## Result

A typed `StructuredLogger` call binds to the overload that takes every value on C# 12, 13 and 14. Before: on C# 12, `Information("{A} {B}", "a", "b")` logged `a {B}` with no warning.

## Past finding

`main` has no entries under `docs/_runs/`. The two entries on the open branches for #21 and #22 concern allocation on the async route, and they did not change the diagnosis. One habit came from them: the native AOT comparison (JIT output against native output) ran as the check that shares no code with the test suite.

## Cue

A `net8.0` program with no `LangVersion` line printed a template hole (`{B}`) for a call that passed a value for it. The same source printed the value as a `net10.0` build. A comment in `Herald.OSS.csproj` named the cause for the Serilog-compat overloads ("correct overload binding requires a C# 13 consumer SDK"), and the `HRLD0003` analyzer warns there. No doc and no analyzer named it for the `StructuredLogger` overloads.

## Diagnosis

1. Each typed overload ends with optional `string? name1 … nameN` parameters.
2. For `("{A} {B}", "a", "b")` two overloads apply: two values, or one value with `"b"` as `name1`.
3. `[OverloadResolutionPriority]` selects the two-value overload. C# 12 ignores the attribute, and so does the run-time binder for `dynamic` calls.
4. Falsifier checked: if the cause were the polyfilled attribute or the target framework, a `net8.0` build with `LangVersion` 13 would lose the value too. It logs both values.

## Why the existing checks passed

`Directory.Build.props` compiles the test project for `net8.0` with C# 13, so no test compiled a call site with C# 12. The new tests compile call sites in memory with each language version.

## Scope ledger

| Change | In this branch |
|---|---|
| Guard parameter on all 160 typed overloads (binary breaking) | yes |
| 160 `object?` fallback overloads for an untyped `null` | yes |
| Interceptor: fallback calls intercepted, names taken by parameter, a positional name stays on the run-time path | yes |
| Name cache keyed by the number of values (found in review: one template with two value counts threw) | yes |
| `NameResolverCache.TryGetCached` overload with the number of values; the earlier overload returns the widest entry | yes |
| The widest value count goes up before an entry is stored (found in review: a reader could see a new entry and miss it in the lookup without a value count) | yes |
| Package version | no, the maintainer decides; the change needs a version after 0.14.0 |
| Analyzer for an untyped `default` or `new()` that binds to the guard | no, follow-up |
| Serilog-compat typed overloads | unchanged |
| `Log.Logger` test race seen in full-suite runs | no, it has its own branch (`test/static-log-tests-share-one-collection`) |

No production guard (validation, limit, permission check) was loosened.

Known gap that this branch adds: `("a", default, "c")` was a compile error and now logs only `a`. `CHANGELOG.md` states it with the two ways to write the call.

## Proof

| Check | Result |
|---|---|
| Red commits | `6d9ed78` 56 of 81 fail; `e36a3d8` 2 of 112; `1ccfe9b` 36 of 159; `1a24e70` 13 of 220; `e7b6351` 22 of 259; `a5433b8` 3 of 303; `05cba8c` fails in 3 of 3 runs of 20,000 rounds (a timing test) |
| Test change after a red commit | one, required by a reviewer: the lookup without a value count now returns the widest entry. Fresh revert-check: 3 of 303 fail with the old source, 303 pass with the fix |
| Full suite at `1398391` | net8.0 1832 and net10.0 1837 passed, 0 failed, 1 skipped. net9.0, four runs: three with 1837 passed and 0 failed; one with 1 failed, `Static_Log_facade_redaction_holds_on_native_file_sink`, the `Log.Logger` test race that is also on `main` |
| Build | 0 errors, 9 IL trim warnings, the same as `main` |
| Binding with the real .NET 8 SDK | 480 of 480 calls bind to the correct overload |
| Allocation, steady state | 0 B for typed and reference-value calls; `(1, null)` 24 B (boxed `int`) |
| Allocation, first call of a template with no interceptor | 768 B to 776 B for two values, once for each template and value count |
| Name cache under load | 400,000 parallel calls, 0 exceptions (`main`: 160,332) |
| Lookup without a value count during an insert | before the last fix: 2,181 misses in 1,000,000 runs (reviewer's probe); after: the timing test passes 5 of 5 runs |
| Native AOT, test app with 70 output lines | same lines as the JIT run, plain and with interceptors; 1 IL2026 warning, the same as `main` |
| Assembly size | +122,880 bytes on net8.0 and net10.0 |

## Class sweep

1. Serilog-compat typed overloads: they have no name parameters, so the form cannot occur. Unchanged.
2. `dynamic` callers: the same loss on every C# version. Fixed by the same guard and pinned.
3. Calls after a `LogCategory`: 16 call forms with leading untyped nulls still bind to the `context` and `properties` overload. They did the same before. A test checks 3,905 null and typed mixes against the written rule.

## What logged data would have made this one step

A build-time diagnostic at the call site. The compiler knows which overload it selected; a `StructuredLogger` analyzer that compares the number of template holes with the number of bound values would have named the call on the first build. Candidate seam: extend the analyzer family that `HRLD0003` belongs to.

## Not checked

BenchmarkDotNet before and after. The reviewer's 1,000,000-run probe on the last fix (only the timing test ran). The search of the lookup without a value count does one lookup for each value count up to the widest stored; no production code calls it. F# and Visual Basic callers. Interceptors with the real .NET 8 SDK. A review by a second model vendor.

## Merge of main at 0.14.2 (2026-12-28)

1. Conflict: `CHANGELOG.md` only. Both blocks are kept.
2. Two tests in `tests/Pipeline/TypedArgsGuardTests.cs` failed on net8.0 after the merge and passed on net9.0 and net10.0. Cause: 0.14.2 added `params LogProperty[]` overloads after a `LogCategory` for the net8.0 build. A call such as `Information(LogCategory.App, "t", property)` now binds to that overload on net8.0, as it does on net9.0.
3. Change: the two tests lose their net8.0 branch and expect one result on each target framework. One test has a new name, `Single_LogProperty_after_a_category_is_a_property`. No production file changed.
4. Intent source for the test change: the 0.14.2 Security entry in `CHANGELOG.md` (a `LogProperty` after a category keeps its visibility tag on .NET 8). The earlier net8.0 result was a known limit that the tests recorded. It was not a contract.
5. Full suite after the change: see the pull request.
