# Service Bus: a real namespace against the emulator (2026-12-26)

Issue [#192](https://github.com/hoangsnowy/FlowOrchestrator/issues/192) found triggers on the Service Bus runtime about 20 times slower than on the others, with a p95 of 14 seconds. All of that had been measured against the
emulator. This is the same load on a real namespace.

**Set-up:** 2.3.0 (`4bbaa47`), the sample app with the in-memory store and `AutoCreateTopology = true`, one instance on a Windows machine, .NET 11. The namespace is of the Standard tier, and a TCP connection to it
takes about 45 ms. Each trigger is a `POST` to the dashboard's API for `ParallelHealthCheckFlow` (three entry steps).

## Triggers

| Runtime | Triggers, in flight | p50 | p95 | Max |
|---|---|---:|---:|---:|
| Service Bus emulator, as first reported | 104 of 13 flows, 32 | 30 ms | 14,108 ms | 14,187 ms |
| Service Bus emulator, filtered subscriptions, throttled ([#192](https://github.com/hoangsnowy/FlowOrchestrator/issues/192)) | 104, 32 | | 14,200–14,300 ms | |
| **Real namespace**, three rounds | 104, 32 | 172–235 ms | **213–427 ms** | 429 ms |
| **Real namespace** | 1,000, 32 | 201 ms | **772 ms** | 962 ms |
| In-memory runtime, two rounds | 104, 32 | 5–6 ms | 8–35 ms | 38 ms |

Every run ended `Succeeded`.

## Sending only

A bare `ServiceBusSender` without FlowOrchestrator, to a topic with duplicate detection. The emulator stalls for about 13 seconds after every 1,000 messages.

| Messages | Parallel | Per second | p50 | p95 | Max |
|---:|---:|---:|---:|---:|---:|
| 200 | 1 | 23 | 37 ms | 73 ms | 311 ms |
| 3,000 | 32 | 166 | 170 ms | 332 ms | 682 ms |
| 3,000 | 64 | 301 | 205 ms | 326 ms | 379 ms |

## Stress scenarios

The Service Bus lane of the release matrix with the run counts of the Hangfire lanes, hosts and SQL Server on one machine, the namespace in Azure. *Before* is 2.3.0 (`4bbaa47`), *after* the fix for 2.3.1 (`0de8834`).

| Scenario | Before | After |
|---|---|---|
| Deploy with runs in flight, new hosts first | **42 of 2,000 added loop steps skipped** | clean, 3 of 3 |
| Deploy with runs in flight, host by host | **added loop steps skipped** | clean, 3 of 3 |
| The same with pinned runs | clean | clean |
| 1,000 runs on 3 hosts | clean | clean |
| Long waits for a signal | clean | clean |
| 6 hosts killed during 600 runs | clean | clean |
| Database gone three times, then its connections cut | clean ¹ | clean |
| Signal flood, clients that disconnect | clean | clean |
| Cron: change, pause, resume, restart, kill | clean ¹ | clean |

¹ The harness reported ticks in the wrong minute. The clock of the machine was 3 s behind that of the namespace, so a tick started its run 3 s "too early"; every tick had its run. The harness now goes by the time of the tick.

The deploys had passed against the emulator and with Hangfire. On a real namespace a host takes about two seconds to look at its topic and subscriptions, and in that time it worked on messages without having stored its manifest: see
the changelog of 2.3.1.

## What follows

- **The 14 seconds were the emulator's.** Nothing stalled on the real namespace, with FlowOrchestrator or without it.
- **A trigger waits for the broker.** It returns when its entry steps are on the topic, so it costs what a send costs: here about 0.2 s under load, from outside of Azure. From a host in the same region it should be less; that was not
  measured.
- **Do not measure this runtime against the emulator.**
