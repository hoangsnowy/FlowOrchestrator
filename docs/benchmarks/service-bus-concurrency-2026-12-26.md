# Service Bus: how many steps at once (2026-12-26)

`ServiceBusRuntimeOptions.MaxConcurrentCallsPerSubscription` is the number of steps of one flow that a host runs at the same time. Its default was 8. This compares 8, 32 and 64 on a real namespace.

**Set-up:** the code of 2.3.1 (`ca24f51`) with only this option changed, the stress harness, .NET 11, hosts and databases on one Windows machine with 16 logical cores. The namespace is of the Standard tier, and a TCP connection to it takes
about 45 ms. The handlers do nothing.

## 1,000 runs on three hosts, SQL Server

`multi-replica-correctness`, 64 runs in flight, one round each. The flow has parallel branches, a loop whose steps poll, a wait for a signal and a step that is retried.

| | 8 | 32 | 64 |
|---|---:|---:|---:|
| All runs done after | 275.7 s | **126.8 s** | 109.9 s |
| Handler executions per second | 62.4 | **135.7** | 156.5 |
| Run, p50 | 16.7 s | **7.4 s** | 6.4 s |
| Run, p95 | 20.4 s | **9.0 s** | 7.5 s |

All invariants held at each level: every run succeeded, no step ran twice, no cron tick was lost, no error was logged.

## One host

`throughput`, a flow of ten steps in a row, 128 runs in flight for 25 s. Steps per second; two numbers are two rounds.

| Store | 8 | 32 | 64 |
|---|---:|---:|---:|
| In memory | 55, 48 | **195, 177** | 164, 269 |
| SQL Server | 34 | **106, 115** | 174, 177 |
| PostgreSQL | | **143** | |

## More steps than connections

The option is per flow, so a host with five busy flows runs 160 steps at once at 32. To see what that does to a connection pool of the default size (100), one flow ran with the option at 160 and 320 runs in flight, for 25 s.

| Store | Steps per second | Runs | Errors, warnings |
|---|---:|---:|---:|
| SQL Server | 260 | 871, all succeeded | 0 |
| PostgreSQL | 266 | 943, all succeeded | 0 |

## What follows

- **8 left the host idle.** A step waits for several round trips to the broker, about 0.15 s in all here, and eight of them at a time make about 55 steps per second, whatever the machine can do.
- **The default is 32 from 2.4 on:** two to three and a half times as much in these tests. 64 gave up to 60 % more on one host, but only 15 % more on three, and it varied more.
- **Handlers that do real work** gain as well when they wait for something, and not when they use the CPU.
- From a host in the region of the namespace the round trips are shorter, and the difference is probably smaller. That was not measured.
