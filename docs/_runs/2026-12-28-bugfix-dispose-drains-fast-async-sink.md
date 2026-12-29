# Bugfix run: dispose of a `WithFastAsyncSink` pipeline lost the queued events

Date: 2026-12-28. Branch: `fix/dispose-drains-fast-async-sink`. Lane: heavy (kernel path, shutdown contract, three review rounds).

## Result

`QuickLogResult.DisposeAsync`, the adapters' dispose and a direct dispose of `AsyncResource` now drain the `WithFastAsyncSink` queue before they dispose the sinks. Dispose writes one line with the events queued, delivered, failed, dropped and abandoned. Before: dispose released the sinks at once, and the events in the queue were lost with no message.

## Past finding

`main` has no entries under `docs/_runs/`. The entries on the open branches for #21, #22 and #24 gave two habits that this run used. The first is the native AOT comparison (JIT output against native output). The second is a proof in a real consumer (a game that builds Herald from source). Neither changed the diagnosis.

## Cue

A test program logged 9 events through `WithFastAsyncSink`, disposed the result and returned. It printed fewer than 9 lines in 30 of 30 runs. The same program printed 9 lines on the sync route. No document named the cause. The operations guide said that a dispose of `AsyncResource` drains async events, and for this sink `AsyncResource` was null.

## Diagnosis

1. `WithFastAsyncSink` installs its queue on the logger after the pipeline factory has built the list of resources to dispose.
2. No object owned the queue at shutdown. `AsyncResource` was null for this sink.
3. Dispose released the sinks at once. The consumer thread still held events, and the process ended.
4. Falsifier checked: if dispose already waited for the queue, a test that holds the sink on a gate would see every event after dispose returns. Commit `ee2e383` holds the sink on a gate: 9 of 10 cases fail on `main`.

## Why the existing checks passed

INFERRED from the test list: the existing tests for this sink waited until the sink had every event, and then disposed. No test disposed a pipeline while its queue held events.

## Scope ledger

| Change | In this branch |
|---|---|
| An owner in `AsyncResource` drains the installed queue, then disposes the pipeline's resources | yes |
| Dispose also drains the queues that a hot reload replaced or removed (found in review: those events were lost) | yes |
| A reload that arrives after dispose started applies with no async queue | yes |
| One report line at the first dispose of a used queue: queued, delivered, failed, dropped by a full queue, dropped during the drain, abandoned at the time-out | yes |
| The report counts an event a full queue refused, and an event a sink threw on, as a loss (found in review: 95 of 100 lost was reported as a clean run) | yes |
| After a drain that timed out, the first later event writes one line to the failure sink | yes |
| The five-second drain limit | unchanged; the owner enforces it, and `FastPathAsyncSink.DisposeAsync` keeps its published behaviour |
| Operations guide: "Drain on shutdown" states the contract | yes |
| A process-exit hook | no; the guide says that a program must dispose |
| A reload during dispose can deliver an event to a sink that is already disposed | no; the same happens on `main` |
| A second dispose, and a sink whose own `Dispose` blocks | no, follow-up |
| Two reload defects on `main` (the sinks of a new build are never disposed; a reload that changes only the sinks skips the queue) | no, follow-up |
| `AsyncLogger` and the batching sink at dispose | unchanged; the exit check below shows no loss on those routes |

No production guard (validation, limit, permission check) was loosened.

Contract decisions in this branch (the maintainer can reverse each one):

1. Dispose is a shutdown. It is not a flush, and the queue stays closed.
2. An event logged while the queue drains is dropped and counted.
3. An event logged after a clean dispose runs on the caller's thread.
4. An event logged after a drain that timed out is dropped.
5. A full-queue drop and a sink failure count as losses in the report.

## Proof

| Check | Result |
|---|---|
| Red commits | `ee2e383` 9 of 10 fail; `61bc74a` 4 cases fail; `780a675` 3 cases fail; `31aca30` 8 cases fail; `fd9ff24` 2 cases fail. Each fails on net8.0, net9.0 and net10.0 |
| Full suite at `44cff3b` | net8.0 1578, net9.0 1583, net10.0 1583 passed, 0 failed, 1 skipped |
| Full suite at `bafb92d` (after the merge of `main` at 0.14.1) | net8.0 1600, net9.0 1605, net10.0 1605 passed, 0 failed, 1 skipped |
| Build | 0 errors, 9 IL trim warnings, the same as `main` |
| Exit right after dispose, 9 events, 30 runs for each of 5 routes | `main` at `584867c`: 30 of 30 runs with fewer than 9 lines on the `WithFastAsyncSink` route, 0 on the other four. This branch: 0 runs with fewer than 9 lines on each route |
| Reload, then dispose | 9 of 9 events in 12 runs; 5,000 of 5,000 console lines in 10 of 10 runs |
| Stress | 200 runs, 0 hangs, 0 exceptions, 0 events outside the report counts |
| Report, queue capacity 4, 100 events, slow sink | `5 queued, 5 delivered, 0 failed, 95 dropped by a full queue, 0 dropped during the drain, 0 abandoned at the time-out`; the counts add to 100 |
| Allocation on the calling thread | 0 B in 10 of 10 rounds |
| Time for one call, reviewer's probe, 8 pairs | this branch 407 ns to 471 ns; `main` 357 ns to 436 ns; this branch was higher in 6 of 8 pairs (about 33 ns in the mean), inside the run-to-run spread of the probe. BenchmarkDotNet was not run |
| Reviewer mutations | 7 of 7 from round 1 fail a test; of 5 from round 2, 3 now fail a test (1, 2 and 2 tests), 1 failed before, and 1 survives |
| Native AOT, test app with 66 output lines | the same lines as the JIT run, plain and with interceptors; 1 IL2026 warning, the same as `main` |
| A game that builds Herald from source, 400 events and then dispose, sink takes 2 ms for each event | before: 1 of 400 in the log file; after: 400 of 400 |
| The same game, 45 s walk with 20 events in each frame | 0.0 KB of garbage for each frame in the log path; about 89,000 events in the file |

Review: three rounds. Round 2 was a block (the report left out the full-queue drops). Round 3 passed with no blockers. A separate test review passed. All reviewers were same-vendor models with fresh context.

## Class sweep

1. `AsyncLogger` (`WithAsync`), deferred async and batching: the exit check shows 0 short runs on each route, before and after.
2. Hot reload: the same loss existed for a queue that a reload replaced or removed. Fixed in this branch and pinned by `FastAsyncSinkReloadDisposalTests`.
3. The Microsoft.Extensions.Logging adapter and the other adapters: they dispose through the same owner. Pinned.
4. Open: reload during dispose, a second dispose, a blocking sink `Dispose`, and the two reload defects on `main`. See the scope ledger.

## What logged data would have made this one step

A line at dispose with the number of events queued and the number delivered. This branch adds that line.

## Friction

1. A helper's `rm` with a variable path was refused by a local hook. Cost: one retry with a literal path.
2. `main` moved to 0.14.1 during the run. Cost: one merge and one more full gate.
