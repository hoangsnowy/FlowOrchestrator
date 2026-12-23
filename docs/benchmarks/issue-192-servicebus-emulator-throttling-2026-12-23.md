# #192 — Service Bus emulator: missing filters and throttling — 2026-12-23

#192 reported about 20× lower trigger throughput on the Service Bus runtime than on the others, with p50 30 ms
and p95 14 s. Two causes were found, neither in the runtime adapter:

1. **The AppHost declared its subscriptions without a rule.** The broker copied every step message to all 23
   subscriptions; 22 deliveries per step only lost the engine's claim.
2. **The emulator throttles its namespace** after about 1,000 operations. The SDK receives `ServerBusy`
   (50002, "the namespace sbemulatorns is being throttled") and every send in flight waits about 13 s.

The first makes the second arrive much sooner. The AppHost now declares a correlation filter on `FlowId`.

**Not measured: a real Azure Service Bus namespace.** Nothing here predicts its throughput.

## Setup

- `flow-servicebus` sample instance (InMemory storage, Service Bus runtime), emulator 2.0.1, Debug build,
  Azure.Messaging.ServiceBus 7.21.0, Aspire 17.0.2, Windows 11 with Docker Desktop.
- 104 `POST …/trigger` requests for `ParallelHealthCheckFlow` (4 steps), 32 in flight. *Trigger* is the HTTP
  request latency; *all runs done* is the time from the first trigger until every run was terminal.
- One AppHost start per variant, rounds back to back. All 104 runs succeeded in every round.
- Another project's containers were running on the same machine.

## Filter A/B

| Subscriptions | Round | Trigger p50 | Trigger p95 | Trigger max | All runs done |
|---|---:|---:|---:|---:|---:|
| no rule (before) | 1 | 160 ms | 28,781 ms | 28,794 ms | 38.8 s |
| no rule (before) | 2 | 158 ms | 38,812 ms | 46,342 ms | 60.2 s |
| correlation filter (after) | 1 | 113 ms | 426 ms | 506 ms | 5.5 s |
| correlation filter (after) | 2 | 92 ms | 14,239 ms | 14,264 ms | 15.8 s |
| correlation filter (after) | 3 | 79 ms | 101 ms | 137 ms | 3.9 s |
| correlation filter (after) | 4 | 85 ms | 14,214 ms | 14,235 ms | 15.6 s |
| correlation filter (after) | 5 | 94 ms | 176 ms | 185 ms | 4.6 s |
| correlation filter (after) | 6 | 88 ms | 14,314 ms | 14,328 ms | 16.5 s |

With the filter the result is bimodal: a round either has no slow request, or all 32 requests in flight stall
together. Rounds 4 and 6 recorded exactly 32 requests over 1 s; round 2 predates that counter.

## Bare sender, no FlowOrchestrator code

One `ServiceBusSender` publishing 600-byte messages to `flow-steps` with a `FlowId` no filter matches:

| Messages | In flight | p50 | p95 | max | Stalls start at message |
|---:|---:|---:|---:|---:|---|
| 3,000 | 32 | 23 ms | 76 ms | 47,177 ms | 976, 1988, 2982 |
| 1,500 | 1 | 9 ms | 18 ms | 12,937 ms | 1209 |

Each stall coincides with the SDK's `ServerBusy` 50002 warnings. The first send of each process also takes about
2.2 s to connect. The same stall with one sequential sender rules out contention between concurrent sends.

This also explains the dedicated-sender-connection experiment on #192 (reverted in #239): the limit is per
namespace, so a second connection cannot avoid it.
