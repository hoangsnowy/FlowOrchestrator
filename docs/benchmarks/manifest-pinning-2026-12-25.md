# Pinning runs to their manifest — 2026-12-25

2.2 can pin a run to the manifest it started on ([article](../articles/manifest-pinning.md)). Every step that is delivered then has to find out which version its run is
on. 2.2 also records the start of a step only for the worker that still holds its lease, pinned or not. This is what both cost.

## Setup

- `ManifestPinningRunBenchmarks`, `ManifestSnapshotBenchmarks` and `StepStartStoreBenchmarks`. BenchmarkDotNet in-process job: 1 launch, 2 warm-up, 8 measured iterations.
  Intel Core Ultra 7 255H, .NET 11.0.0, Release, one benchmark at a time on an otherwise idle machine.
- PostgreSQL 18 (`autovacuum = off`, new database) and SQL Server 2022 in Docker on the same machine, default durability.
- "2.1.0" is `ForEachContinuationBenchmarks` built from the tag `v2.1.0`: the same driver with the same runs.

```
tests/stress/FlowOrchestrator.StressHarness/scripts/containers-up.sh   # then set FO_PG_CS and FO_MSSQL_CS
dotnet run -c Release --project tests/benchmarks/FlowOrchestrator.Benchmarks -- --filter '*ManifestPinningRun*' '*ManifestSnapshot*' '*StepStartStore*'
```

## A whole run in the engine (in-memory store)

`prepare → ForEach(items, limit 16){ c0 → c1 } → done`, from the trigger to `Succeeded`:

| Items | 2.1.0 | 2.2, pinning off | 2.2, honours pins, run not pinned | 2.2, run pinned |
|---:|---:|---:|---:|---:|
| 100 | 5.46 ms, 6.61 MB | 5.39 ms, 6.64 MB | 5.49 ms, 6.73 MB | 5.63 ms, 6.80 MB |
| 1 000 | 374 ms, 487 MB | 371 ms, 487 MB | 376 ms, 488 MB | 368 ms, 488 MB |

The differences are within the error of the measurement (3 to 10 %). The additional allocation, about 1 KB per iteration, is the read of the run's pin. The cost per
iteration grows with the loop as in 2.1.0; pinning adds a constant.

## Database calls

| Operation | PostgreSQL | SQL Server |
|---|---:|---:|
| Record a start, 2.1.0 | 4.81 ms | 5.70 ms |
| Record a start, only for the lease holder (2.2, always) | 4.92 ms | 5.6 to 6.2 ms |
| Read the run's pin (2.2, on a host that honours pins, once per delivered step) | 0.48 ms | 0.46 ms |

- **The conditional start needs no round trip of its own.** The first version checked the lease in a separate statement on PostgreSQL and cost 13 % (4.66 → 5.26 ms); it is
  now part of the statement that reads the number of the attempt. On SQL Server two measurements gave −1 % and +9 %, each with an error of 4 to 12 %.
- **The pin is one read by primary key.** A step makes about ten calls to the database, so a host that honours pins adds one tenth to their number and less
  than that to the time.
- Starting a pinned run is one insert, as before; its version is stored once per process.

## Snapshots

| Steps in the flow | Make a snapshot (startup) | Check and read one (first run of a version in a process) |
|---:|---:|---:|
| 10 | 33 µs, 55 KB | 11 µs, 15 KB |
| 200 | 661 µs, 1.2 MB | 217 µs, 304 KB |

Both happen once per version and process. The steps are then shared by every run on that version.
