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

All invariants held at each level: every run succeeded, no step ran twice, no cron tick was lost, no error was logged. A second round with 32, now the default (`18a67ca`), took 132.9 s. The three hosts, SQL Server and the harness share one machine, which may be
part of why 64 gains so little over 32 here.

## One host

`throughput`, a flow of ten steps in a row, 128 runs in flight for 25 s. Steps per second; two numbers are two rounds.

| Store | 8 | 32 | 64 |
|---|---:|---:|---:|
| In memory | 55, 48 | **195, 177** | 164, 269 |
| SQL Server | 34 | **106, 115** | 174, 177 |
| PostgreSQL | | **143** | |

The CPU was not the limit: at 8, a step used 0.7 ms of CPU with the in-memory store and 3.4 ms with SQL Server, the harness included. That is 4 % and 12 % of one core.

## A loop on one host

`foreach-scaling`: one run with a `ForEach` whose `ConcurrencyLimit` is 64 and whose body has two steps, SQL Server, two rounds.

| Items | 8 | 32 |
|---:|---:|---:|
| 100 | 7.0 s, 7.2 s | **3.7 s, 3.7 s** |
| 400 | 26.9 s, 28.7 s | **11.5 s, 11.6 s** |

The time per item does not grow with the loop, and 32 steps that end at once in one run do not get in each other's way.

## More steps than connections

The option is per flow, so a host with five busy flows runs 160 steps at once at 32. To see what that does to a connection pool of the default size (100), one flow ran with the option at 160 and 320 runs in flight, for 25 s.

| Store | Steps per second | Runs | Errors, warnings |
|---|---:|---:|---:|
| SQL Server | 260 | 871, all succeeded | 0 |
| PostgreSQL | 266 | 943, all succeeded | 0 |

## Many flows on many hosts

Each of the 32 is a waiting receive, and Azure documents a limit of [5,000 concurrent receives per topic](https://learn.microsoft.com/azure/service-bus-messaging/service-bus-quotas), all subscriptions together. A bare probe without FlowOrchestrator opened processors on
30 subscriptions for several hosts, one connection per host, waited, and then sent 300 messages.

| Hosts × subscriptions × calls | Received | p50 | p95 | Errors |
|---|---:|---:|---:|---:|
| 10 × 30 × 8 = 2,400 | 300 of 300 | 59 ms | 80 ms | 0 |
| 5 × 30 × 32 = 4,800 | 300 of 300 | 58 ms | 77 ms | 0 |
| 7 × 30 × 32 = 6,720 | 300 of 300 | 59 ms | 77 ms | 0 |
| 10 × 30 × 32 = 9,600 | 300 of 300 | 63 ms | 91 ms | 0 |

The limit did not show up. Azure can enforce it all the same, so do not count on that.

## What follows

- **8 was the limit, not the machine.** With the in-memory store a step waits about 0.15 s for the broker here, and eight at a time make about 55 steps per second, whatever the host can do.
- **The default is 32 from 2.4 on:** 2.2 times as much on three hosts, and 3 to 3.6 times on one. 64 gave up to 60 % more on one host, but only 15 % more on three, and it varied more.
- **The namespace comes next.** A Standard namespace takes [1,000 credits per second](https://learn.microsoft.com/azure/service-bus-messaging/service-bus-throttling), and a step costs at least three. That is about 330 steps per second for all hosts together; the best runs here reached 270.
- **Handlers that do real work** gain as well when they wait for something, and not when they use the CPU.
- From a host in the region of the namespace the round trips are shorter, and the difference is probably smaller. That was not measured.
