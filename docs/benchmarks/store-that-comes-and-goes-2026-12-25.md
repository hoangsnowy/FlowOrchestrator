# A store that comes and goes, and the timeout sweep (2026-12-25)

Before is 2.2.0 (`5f93e9e`), after is the branch for 2.3 (`d096bff` for the first table, `135e5c6` for the second). Both on one Windows machine with SQL Server 2022 and PostgreSQL 18 in containers.

## Connections cut again and again

`store-outage` in the stress harness: three replicas on Hangfire. After three outages of 12 seconds, every connection to the database is ended several times a second for 12 seconds, while the database itself
stays there. Runs are triggered meanwhile, each with an idempotency key, and sent again until there is an answer. No handler of the flow can fail.

| | SQL Server before | after | PostgreSQL before | after |
|---|---:|---:|---:|---:|
| Requests answered with a run | 30 | 20 | 390 | 380 |
| … whose run does not exist | 10 | 0 | 7 | 0 |
| … whose run was closed and did nothing | 11 | 0 | 0 | 0 |
| Runs with a step that failed because the database did | 1 | 0 | 13 | 0 |
| Runs that stayed `Running` | 2 | 0 | 0 | 0 |

One run of the scenario each. The numbers before vary: in an earlier run, 16 of 400 requests on PostgreSQL and 20 of 60 on SQL Server were answered with a run that does not exist.

SqlClient needs longer for a new connection, so fewer requests get an answer in the same time.

## One pass of the timeout sweep

5,000 active runs with a payload of 4 KB, none of them due. Every host does this every 30 seconds.

| | Median | Allocated |
|---|---:|---:|
| SQL Server, before | 2,944 ms | 80,025 KB |
| SQL Server, after | 2.1 ms | 5 KB |
| PostgreSQL, before | 3,034 ms | 59,722 KB |
| PostgreSQL, after | 1.4 ms | 3 KB |

Before: one query for all active runs with their payloads, and one point read for each (5 passes). After: one query (40 passes).

## What it costs in normal operation

- A trigger, a step: no more calls than before when none fails.
- A request that is a duplicate: one to three point reads more.
