# Bugfix run: the async sink's drain allocated on each wake-up

Date: 2026-12-28. Branch: `fix/async-drain-wake-allocates-nothing`. Lane: light (one production method, one cause). The branch sits on top of `fix/async-handoff-keeps-numbers-unboxed`, because both edit the same drain loop.

## Result

A `FastPathAsyncSink` whose drain goes to sleep and wakes for the next event allocates 0 bytes for that wake-up. Before: 104 bytes on .NET 8 and .NET 9, 96 bytes on .NET 10.

## Past finding

`2026-12-28-bugfix-async-handoff-boxing.md` listed this cost in its scope ledger as a follow-up ("the drain's wait allocation, about 100 bytes for each wake-up") and attributed the 5 to 18 B that its benchmark still showed to it. This run confirms that attribution: the same benchmark rows read 0 B now.

## Cue

After the handoff fix, the async rows of `AsyncSinkBenchmarks` still showed 5 to 26 B for each call, also for a call with no arguments. A cost that does not depend on the arguments belongs to the drain side. No doc named it.

## Diagnosis

1. The drain loop was `await foreach (var envelope in _channel.Reader.ReadAllAsync(_cts.Token))`.
2. A bounded channel keeps one reusable waiter for a wait with no cancellable token. With a cancellable token it allocates a new waiter each time the reader has to park.
3. Falsifier checked: if the bytes came from the async state machine or from `ReadAllAsync` itself, a wait with no token would allocate too. A stand-alone program measured three loop shapes, one item for each wake-up:

| Loop shape | .NET 8 | .NET 10 |
|---|---|---|
| `ReadAllAsync(token)` | 104.0 B | 96.0 B |
| `ReadAllAsync()` | 0.0 B | 0.0 B |
| `WaitToReadAsync()` + `TryRead`, token checked between waits | 0.0 B | 0.0 B |

## Why the existing checks passed

The zero-allocation tests for the async route measure the calling thread only. The benchmark showed the bytes, but as a small remainder on every row, and nothing asserted on it.

## Scope ledger

| Change | In this branch |
|---|---|
| Drain loop waits with no token and checks the token between waits | yes |
| `catch (OperationCanceledException)` removed (nothing can throw it now) | yes |
| Two comments corrected: a drain time-out gives no hard cutoff | yes (comments only, found in review) |
| Shutdown behaviour | unchanged, now pinned by tests |
| Public API | unchanged |
| `AsyncLogger` drain loop (same pattern, 96 to 104 B for each wake-up) | no, follow-up |
| `DisposeAsync` waits without limit for an inner sink that never returns | no, older behaviour, follow-up |

No production guard (validation, limit, permission check) was changed.

One reading of the task asked for a backlog cutoff after a drain time-out. The parent does not cut the backlog off: `ReadAllAsync(token)` checks the token only when it has to wait. The builder kept that behaviour and pinned it, because a cutoff would drop accepted events.

## Proof

| Check | Result |
|---|---|
| Red commit | `d359143`: the new allocation test fails on net8.0, net9.0, net10.0 |
| Bytes for each wake-up, before to after | net8.0 104 to 0, net9.0 104 to 0, net10.0 96 to 0 |
| Revert-check | parent source file restored: 1 failed, 176 passed; fix restored: 177 passed |
| Full suite with the fix | net8.0 1709, net9.0 1714, net10.0 1714 passed; 0 failed; 1 skipped on each |
| Build | 0 errors, 9 IL trim warnings, the same as the parent |
| Benchmark, .NET 10, async rows, Allocated | NoArgs 12 B to 0, TwoStrings 26 B to 0, OneInt 24 B to 0, ThreeDoubles 19 B to 0, AuditShape 22 B to 0, EightInts 26 B to 0 |
| Application run, 20 log lines for each frame on the async route | 0.7 to 0.8 KB to 0.6 to 0.7 KB for each frame, whole application |
| Native AOT, test app with 66 output lines | same lines as the JIT run, 1 IL2026 warning, the same as `main` |

The benchmark is a short job. Its time error (26 to 559 ns on means of 326 to 506 ns) is too large for a claim about speed.

## Review

Second reviewer, fresh session of a same-vendor model: PASS, no blockers. It confirmed the byte figures with its own probe (median of 7 rounds of 1,000 wake-ups), ran the new test class 20 times on net10.0 and 5 times each on net8.0 and net9.0 with no failure, and showed that an added 24, 32 or 40 B for each wake-up fails the test. Its one finding in this branch's scope (two comments that promised a hard cutoff) is fixed in `352ddec`.

One difference from the parent exists and production code cannot reach it: if the private token is cancelled while the drain is parked and the writer is still open, the parent's drain ends at once and this drain delivers the next batch first. Only `DisposeAsync` cancels, and it completes the writer first.

## What logged data would have made this one step

A count of bytes allocated on the drain thread for each wake-up, beside the calling-thread figure the tests already assert. The new test is that measurement.

## Not checked

- A review by a model from another vendor.
- Linux and ARM64.
- The revert-check as a test run on net8.0 and net9.0 by the reviewer (the builder ran it on all three).
