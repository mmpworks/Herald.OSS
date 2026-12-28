# Flight recorder, net10, 2026-12-28

Holding one debug event costs approximately 0.5 microseconds and 728 bytes
in this test environment. Rejecting the same event with no recorder costs
approximately 5 nanoseconds and 0 bytes.

| Method | Mean | Error | Allocated |
|---|---:|---:|---:|
| Recorder_BufferWrite_DebugBelowFloor | 490.0 ns | 329.6 ns | 728 B |
| Baseline_RejectedAtFilter_DebugBelowFloor | 4.8 ns | 0.9 ns | 0 B |
| Recorder_TriggerDump_ErrorFlushes | 451.9 ns | 224.2 ns | 704 B |

## Method

1. Host: BenchmarkDotNet v0.14.0, Windows 11, .NET 10, short job, in-process.
2. A short job has 3 iterations, so the error is wide. Treat the values as a
   size estimate.
3. The setup logs 5 debug events and 1 error, and stops the run unless 0
   events arrive before the error and 6 after it.
4. The trigger row logs repeated errors, so its buffer is empty. It does not
   include the cost of writing held events to a sink.

Command, from `benchmarking/comparisons/net10/herald`:

```
dotnet bin/Release/net10.0/HeraldOSS.Bench.Herald.dll --filter "*FlightRecorder*" -i --job short
```

This run replaces `flight-recorder-net10-2026-05-14T23-10Z.md`.
