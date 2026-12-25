# Telling the dispatches of a step apart — 2026-12-25

2.2 gives every dispatch of a step a token, and replaces the ledger row of a waiting step in one write. The ledger is written around every hand-off to the queue, so this is
what both cost there.

## Setup

- `DispatchLedgerBenchmarks`, two runs. BenchmarkDotNet in-process job: 1 launch, 2 warm-up, 8 measured iterations. Intel Core Ultra 7 255H, .NET 11.0.0, Release, on an
  otherwise idle machine.
- PostgreSQL 18 (`autovacuum = off`) and SQL Server 2022 in Docker on the same machine, new databases, default durability.
- "2.1" are the calls that 2.1 made, on the schema of 2.2. Those methods are still there, with the same statements; the insert leaves the new column empty.

```
tests/stress/FlowOrchestrator.StressHarness/scripts/containers-up.sh   # then set FO_PG_CS and FO_MSSQL_CS
dotnet run -c Release --project tests/benchmarks/FlowOrchestrator.Benchmarks -- --filter '*DispatchLedger*'
```

## Results

Mean of each run:

| Hand-off | PostgreSQL, 2.1 | PostgreSQL, 2.2 | SQL Server, 2.1 | SQL Server, 2.2 |
|---|---:|---:|---:|---:|
| First dispatch of a step: record, note | 6.08 / 6.10 ms | 6.20 / 6.09 ms | 11.1 / 11.8 ms | 11.2 / 11.8 ms |
| Next check of a waiting step | 9.56 / 9.60 ms | 6.35 / 6.58 ms | 13.1 / 18.3 ms | 12.2 / 13.2 ms |

- **The token costs nothing that can be measured.** It is one more column of a row that was written anyway; the differences are within the error of 3 to 12 %.
- **The next check of a waiting step has one commit less.** 2.1 deleted the row, wrote a new one and noted the job: three writes. 2.2 reads the status of the step,
  replaces the row and notes the job: one read by key and two writes. That is about a third less time on PostgreSQL. SQL Server varied too much between the two runs
  for a number, but was not slower in either.
- A hand-off allocates 0.3 to 0.4 KB more, and a check 2 to 4 KB more, because of the read.
- None of the calls depends on the number of steps in the run.
