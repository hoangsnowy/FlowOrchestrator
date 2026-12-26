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

## What follows

- **The 14 seconds were the emulator's.** Nothing stalled on the real namespace, with FlowOrchestrator or without it.
- **A trigger waits for the broker.** It returns when its entry steps are on the topic, so it costs what a send costs: here about 0.2 s under load, from outside of Azure. From a host in the same region it should be less; that was not
  measured.
- **Do not measure this runtime against the emulator.**
