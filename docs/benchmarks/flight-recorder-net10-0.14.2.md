# Flight recorder on .NET 10, Herald 0.14.2

Date: 2026-12-28

A held debug event costs approximately 180 ns and adds no memory in this test
environment. In 0.14.1 it cost approximately 490 ns and 728 B.

| Benchmark | Mean | Error | Allocated |
|---|---:|---:|---:|
| Recorder_BufferWrite_DebugBelowFloor | 177.2 ns | 33.3 ns | 0 B |
| Baseline_RejectedAtFilter_DebugBelowFloor | 2.3 ns | 1.4 ns | 0 B |
| Recorder_TriggerDump_ErrorFlushes | 53.6 ns | 23.8 ns | 0 B |

## Method

1. Host: BenchmarkDotNet v0.14.0, Windows 11, .NET 10, short job, in-process.
2. A short job has 3 iterations, so the error is wide. Treat the values as a
   size estimate.
3. The setup logs 5 debug events and 1 error, and stops the run unless 0
   events arrive before the error and 6 after it.
4. The trigger row logs repeated errors, so its buffer is empty. It does not
   include the cost of writing held events to a sink.
5. The slots are reserved when the logger is built. A logger with 200 slots
   reserves approximately 120 KB at that time.
6. A line that carries an object, a scope or a tenant builds a full event and
   does add memory.

Command, from `benchmarking/comparisons/net10/herald`:

```
dotnet bin/Release/net10.0/HeraldOSS.Bench.Herald.dll --filter "*FlightRecorder*" -i --job short
```

This run replaces `flight-recorder-net10-2026-12-28.md`, which measured 0.14.1.
