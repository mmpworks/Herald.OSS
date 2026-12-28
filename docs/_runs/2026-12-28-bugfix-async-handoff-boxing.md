# Bugfix run: numbers boxed at the async handoff

Date: 2026-12-28. Branch: `fix/async-handoff-keeps-numbers-unboxed`. Lane: heavy (shared kernel path, more than one file).

## Result

A warm `FastPathAsyncSink` with a kernel inner sink allocates 0 bytes on both threads for an event of up to 16 properties. Before, each number cost 24 or 32 bytes on the calling thread.

## Past finding

No past entries. `docs/_runs/` did not exist.

## Cue

An application's allocation probe showed 6.5 KB for each frame on the async route and 0.5 KB on the sync route, for the same 20 log lines. The difference was a multiple of 24 bytes for each number argument. No doc named this cost.

## Diagnosis

1. The kernel hands the sink unboxed `LogPropertyCompact` slots.
2. `AsyncEnvelope` converted each slot with `ToLogProperty()` and stored the value as `object?`. That boxes each number.
3. Falsifier checked: if the boxes came from the caller's typed overloads, the sync route would show them too. The sync route measured 0 bytes for every shape.

## Why the existing checks passed

The benchmark and the zero-allocation tests for the async route used string arguments only. A string is a reference already, so they measured 0. Class sweep: eight more test classes make a zero-allocation claim with strings only or on the sync route only. They are listed for follow-up work and are unchanged here.

## Scope ledger

| Change | In this branch |
|---|---|
| `AsyncEnvelope` is a reused object that keeps the producer's shape | yes |
| `FastPathAsyncSink` pools envelopes and queues references | yes |
| `SafeCompositeLogger` kernel path uses an indexed loop | yes |
| Inner kernel sink receives `CompactProperties` on the async route | yes (behaviour change, in CHANGELOG) |
| JSON output on the async route matches the sync route | yes (behaviour change, in CHANGELOG) |
| `float`, `uint`, enum slots | no, follow-up |
| The drain's wait allocation (about 100 bytes for each wake-up) | no, follow-up |
| Version number | no, maintainer's decision |

No production guard (validation, limit, permission check) was changed.

## Proof

| Check | Result |
|---|---|
| Red commit | `b16bc51`: 55 failed, 1643 passed (net8, 4 runs) |
| Full suite with the fix | net8 1703, net9 1708, net10 1708 passed; 0 failed; 1 skipped on each |
| Revert-check, composite fix removed | 22 failed of 181 |
| Revert-check, envelope fix removed | 49 failed of 176 |
| Benchmark, .NET 10, ThreeDoubles async | 72 B to 6 B |
| Application run, async route | 6.5 KB to 0.6 KB for each frame |

One net8 run of five had a file-in-use failure in `NativeSinkRedactionRegressionTests`. It ran while two other suites ran. That test does not use the async sink.

## Attempts

1. A larger value-type envelope. The first review measured it slower on the producer call for three of four shapes and rejected it.
2. The reused envelope with a pool. Both reviews passed it.

## Repeated friction (system defects)

1. A `--no-build` test run after a failed build used old binaries and reported a false pass. The build result must be read before a `--no-build` run is trusted.
2. The out-of-process benchmark run stops at "Building". The in-process short job (`--job short -i`) works.

## What logged data would have made this one step

A per-route allocation figure for a typed call with numbers, published beside the string figure. The gap between the two routes would have pointed at the handoff.

## Disposition

Fixed on the branch. The pull request waits for the maintainer's review and merge.
