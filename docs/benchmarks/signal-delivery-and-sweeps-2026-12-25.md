# What a signal costs, and what the sweeps read — 2026-12-25

2.2 stores a signal together with the step's dispatch record, so that the step is woken even when everything after the delivery fails. This is what that costs. The second part is
about the sweeps that wake it: on SQL Server they read far more than they had to, since 2.0.

## Setup

- Intel Core Ultra 7 255H, .NET 11.0.0, Release. PostgreSQL 18 and SQL Server 2022 in Docker on the same machine, default durability.
- `SignalDeliveryBenchmarks`, two runs: 320 waiting runs for each iteration, 2 warm-up and 8 measured iterations. "2.1" is the call that 2.1 made, which is still there.
- `signal-flood` of the stress harness with Hangfire: 1,000 waiting runs, three signals for each, 64 callers. `main` (345890b) and this change took turns.

```
tests/stress/FlowOrchestrator.StressHarness/scripts/containers-up.sh   # then set FO_PG_CS and FO_MSSQL_CS
dotnet run -c Release --project tests/benchmarks/FlowOrchestrator.Benchmarks -- --filter '*SignalDelivery*'
```

## A signal

Time for each signal, both runs. With 64 senders it is the total time divided by the number of signals.

| | PostgreSQL, 2.1 | PostgreSQL, 2.2 | SQL Server, 2.1 | SQL Server, 2.2 |
|---|---:|---:|---:|---:|
| First signal, one sender | 3.4 / 3.4 ms | 6.4 / 9.2 ms | 6.0 / 5.8 ms | 11.5 / 12.0 ms |
| First signal, 64 senders | 0.12 / 0.13 ms | 0.22 / 0.23 ms | 0.39 / 0.35 ms | 0.89 / 0.91 ms |
| Signal sent again, one sender | 1.5 / 1.5 ms | 1.6 / 1.7 ms | 1.0 / 1.0 ms | 1.0 / 1.0 ms |
| Signal sent again, 64 senders | 0.12 / 0.12 ms | 0.13 / 0.13 ms | 0.10 / 0.10 ms | 0.11 / 0.11 ms |

- **The first signal takes one more commit,** the note that the step was sent, as every other dispatch of a step has since 2.0. The ledger row itself is written in the transaction of the
  delivery. A signal allocates 4 to 6 KB more. Nothing depends on the number of steps or of waiting runs.
- **In a flood, SQL Server took 16 % fewer signals per second:** 753 in the place of 896, the mean of four runs each. PostgreSQL showed no difference; in some runs of either version, opening connections
  through Docker stalled for seconds.
- The time from a signal to the next step was no use for a comparison: on SQL Server it is about 12 or about 20 seconds for 1,000 runs at once, with either version.
- The first draft collected the delivered row in a table variable, which SQL Server creates in tempdb for every call. With 64 senders, a repeated signal waited 39 ms in the place of 3, and a first one
  55 ms in the place of 30 to 37. Two variables do the same.

## What a sweep reads when there is nothing to do

SQL Server, one million steps that are over, pages for each look:

| Sweep | Active runs | Before | After |
|---|---:|---:|---:|
| Steps that were never sent | 130,000 | 16,188 | 3 |
| Steps that were never sent | 182 | 811 | 3 |
| Expired leases | 182 | 823 | 3 |

- Both sweeps have a filtered index that is nearly always empty. SQL Server keeps no statistics of such an index without rows and takes it for one that holds the whole table, so it began with the active
  runs, or read the ledger from end to end in 0.1 to 0.2 seconds of CPU time. Every host did that twice a minute.
- Naming the index is not enough: the plan could still begin with the active runs. The statements also fix the order.
- PostgreSQL knows how many rows its partial indexes have, and read 4 to 16 pages all along.
