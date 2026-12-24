# Completing a run and skipping a step conditionally — 2026-12-24

2.1 completes a run only while its steps are the ones the engine has read (`IFlowRunStore.TryCompleteRunAsync`), and records a skip
only while the step that caused it still has that status (`IFlowRunRuntimeStore.TryRecordSkippedStepAsync`). Both ask more of the
database than the writes they replace. This is what they cost.

## Setup

- `RunTransitionStoreBenchmarks`, which calls the old and the new store operations in the same process. BenchmarkDotNet in-process
  job: 1 launch, 2 warm-up, 8 measured iterations. Intel Core Ultra 7 255H, .NET 11.0.0, Release.
- PostgreSQL 18 and SQL Server 2022 in Docker on the same machine, default durability. PostgreSQL with `autovacuum = off` on a new
  database, so that the planner has no statistics: the worst case for a query plan, and the state of a table that has just grown.
- The two "complete" rows include the update that opens the run again, on both sides.

```
tests/stress/FlowOrchestrator.StressHarness/scripts/containers-up.sh   # then set FO_PG_CS and FO_MSSQL_CS
dotnet run -c Release --project tests/benchmarks/FlowOrchestrator.Benchmarks -- --filter '*RunTransitionStore*'
```

## Results

| Operation | PostgreSQL before | PostgreSQL after | SQL Server before | SQL Server after |
|---|---:|---:|---:|---:|
| Skip a step | 7.9 ms | **4.4 ms** | 14.8 ms | **7.2 ms** |
| Complete a run of 10 steps | 6.7 ms | 7.7 ms | 14.3 ms | 14.6 ms |
| Complete a run of 1 500 steps | 7.0 ms | 11.3 ms | 14.9 ms | 14.5 ms |

Allocation per call: a skip 11.2 → 10.7 KB (PostgreSQL) and 12.0 → 8.4 KB (SQL Server); a completion 5.2 → 10.5 KB and 8.4 → 12.7 KB.

- **A skip is one transaction instead of two,** and one round trip instead of five on PostgreSQL. It is the frequent one: a failure
  skips every step behind it.
- **A completion is O(steps in the run)**, once per run. The engine reads all of the run's statuses right before it anyway.

## A plan to avoid

The first version looked for queued steps without a status row with a correlated `NOT EXISTS`. On PostgreSQL without statistics that
became a nested loop over every step of the run: **220 ms** for 1 500 steps, and quadratic. `EXCEPT` compares the two key sets by hash
whatever the planner knows. With statistics both take about 5 ms.
