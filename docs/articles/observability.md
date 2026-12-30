# Observability

FlowOrchestrator exposes a run timeline, OpenTelemetry traces/metrics, and a retention system to give you visibility into what your flows are doing in production.

## Run timeline

Every run has a chronological timeline: `run.started`, then for each step attempt `step.started` followed by `step.completed` / `step.failed` / `step.pending` (a poll or signal wait that will run again, or a loop waiting on its iterations), `step.skipped` with the recorded reason (unmet `runAfter`, a false `When` clause with its evaluation, or a terminated run), and finally `run.completed`. Built-in step types — `WaitForSignal`, polling steps, `ForEach` child iterations — appear exactly like user-written handlers.

```http
GET /flows/api/runs/{runId}/events?skip=0&take=200
```

The timeline is **derived on read** from the run record and its `FlowStepAttempts` rows (one row per execution) by `FlowRunTimeline.Build(run)` in `FlowOrchestrator.Core.Storage` — call it yourself on an `IFlowRunStore.GetRunDetailAsync` result. Nothing is written for it on the step-execution path and there is no option to enable.

> [!NOTE]
> Up to 1.34.x these entries were persisted to a `FlowEvents` table, written on every step (two extra commits per step, ~37 % of per-step storage time). 2.0 removed that table and the `EnableEventPersistence` option; see [Migrating to 2.0](migrating-to-2.0.md#step-8--database) for the manual cleanup of an upgraded database. The live dashboard stream (`IFlowEventNotifier`, SSE) is a separate, non-persisted channel and is unaffected.

For precise timings across services, use the OpenTelemetry spans below.

---

## OpenTelemetry

FlowOrchestrator has an `ActivitySource` and a `Meter`, both named `FlowOrchestrator`, on the singleton `FlowOrchestratorTelemetry` — emitting spans and metrics compatible with any OTLP-compatible backend (Jaeger, Grafana Tempo, Azure Monitor, Aspire Dashboard).

```csharp
options.Observability.EnableOpenTelemetry = true;   // the default
```

`false` switches off the spans and metrics of the engine, but not all of the others; see
[FlowObservabilityOptions](configuration.md#flowobservabilityoptions).

### One call: `AddFlowOrchestratorOpenTelemetry()` (recommended)

The `FlowOrchestrator.OpenTelemetry` package wires traces, metrics **and logs** in one call:

```bash
dotnet add package FlowOrchestrator.OpenTelemetry
```

```csharp
using FlowOrchestrator.Core.Observability;

builder.AddFlowOrchestratorOpenTelemetry(o =>
{
    o.ServiceName = "orders-worker";                              // default: OTEL_SERVICE_NAME, then app name
    o.ConfigureTracing = t => t.AddAspNetCoreInstrumentation();   // optional extra instrumentation
    o.ConfigureMetrics = m => m.AddAspNetCoreInstrumentation();   // the same for metrics
    o.ConfigureLogging = l => l.IncludeFormattedMessage = false;  // changes the options of the log exporter
});
```

What DevOps configures — nothing else is needed:

| Setting | Effect |
|---|---|
| `OTEL_EXPORTER_OTLP_ENDPOINT` | Turns the OTLP exporter on for all three signals (off when unset, so a host without a collector does not log export failures). |
| `OTEL_EXPORTER_OTLP_PROTOCOL` / `OTEL_EXPORTER_OTLP_HEADERS` | Standard OTLP settings (gRPC vs HTTP, API keys for the backend). |
| `OTEL_SERVICE_NAME` | `service.name` when the code does not set one. |

Logs are exported with scopes, so **every log line written inside a run** — the engine's and your step
handlers' — carries these attributes:

| Attribute | Where it comes from |
|---|---|
| `RunId`, `FlowId` | every engine entry point |
| `FlowName` | the flow class name (new in 1.34) |
| `TriggerKey` | trigger entry point (new in 1.34) |
| `StepKey`, `StepType` | step execution (`StepType` new in 1.34) |

**Hosts that already export** (Aspire ServiceDefaults, any `AddOtlpExporter()`, or their own
`builder.Logging.AddOpenTelemetry(...)`): call `AddFlowOrchestratorOpenTelemetry()` *after* that setup. It
then leaves the exporter to the host — the OpenTelemetry SDK refuses `UseOtlpExporter()` next to another
OTLP registration — and only adds FlowOrchestrator's sources, meters and log scopes. Calling it twice is a
no-op. The extension lives in `FlowOrchestrator.Core.Observability`, next to `AddFlowOrchestratorInstrumentation()`.

Filter by `FlowName = "OrderFulfillmentFlow"` instead of a GUID; the trace / span id on each log line
links it to the `flow.trigger` / `flow.step` span (which now also carries a `flow.name` tag).

### Manual wiring

Wire up the instrumentation in your OTel pipeline:

```csharp
using FlowOrchestrator.Core.Observability;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("MyApp"))
    .WithTracing(t => t
        .AddFlowOrchestratorInstrumentation()
        .AddAspNetCoreInstrumentation()
        .AddOtlpExporter())
    .WithMetrics(m => m
        .AddFlowOrchestratorInstrumentation()
        .AddAspNetCoreInstrumentation()
        .AddOtlpExporter());
```

`AddFlowOrchestratorInstrumentation()` is an extension method on both `TracerProviderBuilder` and `MeterProviderBuilder`. It subscribes to the `FlowOrchestrator` activity source and meter, and lives in `FlowOrchestrator.Core.Observability` (moved from `FlowOrchestrator.Hangfire` in v1.19). The deprecated `FlowOrchestrator.Hangfire` forwarder was removed in v1.23.0 — use `using FlowOrchestrator.Core.Observability;`.

### What is emitted

**Traces (every span is on the `FlowOrchestrator` activity source):**

| Span | Kind | When | Notable tags |
|---|---|---|---|
| `flow.trigger` | Internal | One per `TriggerAsync` call | `flow.id`, `run.id`, `trigger.key`, `trigger.type`, `duplicate` (set when idempotency dedupe fires) |
| `flow.step` | Internal | One per `RunStepAsync` call | `flow.id`, `run.id`, `step.key`, `step.type` |
| `flow.step.retry` | Internal | One per `RetryStepAsync` call | `flow.id`, `run.id`, `step.key` |
| `flow.step.when` | Internal | When a step's `When` clause is evaluated | `flow.id`, `run.id`, `step.key`; when the clause is false also `flow.when.expression`, `flow.when.resolved`, `flow.when.result` |
| `flow.step.poll` | Internal | One per polling iteration in `PollableStepHandler` | `flow.id`, `run.id`, `step.key`, `flow.poll.attempt`, `flow.poll.condition_met` |
| `flow.runtime.execute` | Consumer | One per runtime work item (Hangfire job or InMemory channel envelope) that was sent inside a span. Not on the Service Bus runtime. Restores the parent `traceparent` captured at enqueue, so step spans become children of the original caller. | `messaging.system` (`hangfire` / `in_memory_channel`), `messaging.operation=process`, `messaging.message.id` |
| `flow.webhook.receive` | Server | One per inbound webhook hit, parented onto the caller's `traceparent` header | `flow.webhook.slug_or_id` |
| `flow.signal.deliver` | Server | One per inbound signal HTTP call, parented onto the caller's `traceparent` | `flow.run_id`, `flow.signal_name` |

An exception sets `Status = Error` on the activity and adds an `exception` event with the standard
OTel tags (`exception.type`, `exception.message`, `exception.stacktrace`). A handler that returns `Failed`
sets `Status = Error` with its reason, without that event. APMs treat the span as red without any extra configuration.

> [!NOTE]
> **Dashboard endpoints also feed the standard ASP.NET Core meters**, and two things there are worth
> knowing. A client that disconnects mid-request — a load balancer timing out, a closed tab, a
> fire-and-forget webhook — cancels `HttpContext.RequestAborted`, and every store call that honours
> it throws. Those exceptions used to reach the diagnostics middleware and inflate
> `aspnetcore.diagnostics.exceptions`, making a healthy app read as broken; they are now swallowed
> when, and only when, the request was genuinely aborted.
>
> Such a request is recorded as **`499`** (nginx's "client closed request") in
> `http.server.request.duration` rather than `200`. No body can reach a caller that has gone, but the
> status is what access logs and that histogram record, and filing an abandoned request as a success
> hid the disconnect rate entirely. A `499` rate is therefore a client-side signal, not a server
> fault. One asymmetry to be aware of when building a disconnect dashboard: the status is immutable
> once the response has started, which is the normal case for the SSE stream at
> `/flows/api/events/stream` — SSE disconnects still record their original status.

**Metrics (every instrument is on the `FlowOrchestrator` meter):**

| Metric | Type | Unit | Tags |
|---|---|---|---|
| `flow_runs_started` | counter | runs | `flow_id`, `trigger_key` |
| `flow_runs_completed` | counter | runs | `status` (`Succeeded` / `Failed` / `Skipped` / `Cancelled` / `TimedOut`, with a capital letter) |
| `flow_steps_completed` | counter | attempts | `flow_id`, `status` — every attempt counts, also one that ends `Pending` (a poll, a wait) or `Running` (a loop that waits for its iterations). Filter by `status` to count steps |
| `flow_step_duration_ms` | histogram | ms | `flow_id`, `step_key`, `status` |
| `flow_step_queue_delay_ms` | histogram | ms | `flow_id`, `step_key` |
| `flow_step_retries` | counter | retries | `flow_id`, `step_key` |
| `flow_step_skipped` | counter | steps | `flow_id`, `step_key`, `reason` (`when_false` / `prerequisites_unmet`) |
| `flow_step_poll_attempts` | counter | attempts | `flow_id`, `step_key` — attempts that ended `Pending`, of polling and of `WaitForSignal` steps |
| `flow_step_dispatch_duration_ms` | histogram | ms | `runtime` (`hangfire` / `in_memory` / `service_bus`), `mode` (`enqueue` / `schedule`), `outcome` (`ok` / `error`) — how long the runtime adapter took to accept a dispatch. Compare p50 with p95 per runtime to see whether a trigger-latency tail sits on the broker / job store (#192). The InMemory runtime only times `enqueue`; its `schedule` returns before doing any work. |
| `flow_step_claim_lost` | counter | attempts | `flow_id`, `step_key` |
| `flow_step_parked` | counter | steps | `flow_id`, `reason` (`MissingHandler` / `VersionMissing` / `IntegrityMismatch`) — a step of a [pinned run](manifest-pinning.md) that the current deployment cannot run (2.2) |
| `flow_signal_wait_ms` | histogram | ms | `flow_id`, `step_key`, `signal_name` — recorded by `FlowSignalDispatcher` on delivery |
| `flow_cron_lag_ms` | histogram | ms | `flow_id`, `trigger_key`, `runtime` (`hangfire` / `in_memory`) — gap between scheduled fire and actual dispatch. The Service Bus runtime does not currently emit cron-lag samples. |
| `webhook_received_total` | counter | webhooks | `flow`, `result` (`accepted` / `rejected` / `off`), `scheme` — emitted for each delivery that the pipeline has judged (v1.25) |
| `webhook_rejected_total` | counter | webhooks | `flow`, `reason` — see the table below (v1.25) |
| `webhook_body_bytes` | histogram | bytes | `flow` — body size of each delivery that reaches the pipeline (v1.25) |
| `webhook_processing_ms` | histogram | ms | `flow`, `result` — wall-clock pipeline processing time (v1.25) |

An exporter can change these names. The Prometheus one adds `_total` to a counter that does not have it.

The values of `reason`, which the *Webhooks* tab and the delivery log show as well:

| Gate | `reason` |
|---|---|
| Before the gates | `flow_disabled`, `payload_too_large` (metric only, no row in the delivery log) |
| IP lists | `allowlist_miss`, `denylist_hit`, `ip_rules_invalid` |
| Rate limit | `rate_limited` |
| Signature | `DigestMismatch`, `MissingHeader`, `MalformedHeader`, `UnsupportedVersion`, `InvalidEncoding`, `AlgorithmNotAllowed`, `MissingTimestamp`, `InvalidTimestamp`, `KeyNotConfigured`, `AbsoluteUrlRequired`, `key_not_configured`, `signature_scheme_unknown`, `signature_scheme_missing` |
| Replay | `nonce_seen`, `skew_exceeded`, `missing_timestamp`, `invalid_timestamp` |
| `X-Webhook-Key` | `secret_invalid`, `secret_not_configured` |

`step_key` is the **manifest** key: a ForEach child reports as `process_items.validate`, not
`process_items.37.validate`, so a 500-item loop is one series rather than 500. Spans (`step.key`) and
log scopes keep the full runtime key, which is where a single iteration is diagnosed.

### Distributed tracing across the runtime

On the Hangfire and the InMemory runtime, a single `traceId` connects everything from the inbound HTTP request to the last step's exit:

```
caller traceparent
   └── flow.webhook.receive          (Dashboard, Server)
         └── flow.trigger             (engine)
               └── flow.runtime.execute  (Hangfire, Consumer)
                     └── flow.step       (engine, per dispatched step)
                           └── flow.step.poll  (handler, per poll attempt)
```

The `flow.runtime.execute` wrapper is opened by `TraceContextHangfireFilter` (registered automatically when `options.UseHangfire()` is set). It captures `Activity.Current.Context` on enqueue, persists the W3C identifiers as Hangfire job parameters, and restores them as the parent context when the worker picks the job up. Inbound webhook and signal endpoints in the Dashboard read the `traceparent` / `tracestate` headers via `InboundTraceContext` and start their entry-point activity as a child of the parsed context. The InMemory runtime opens the same wrapper in `InMemoryStepRunnerHostedService` when `options.UseInMemoryRuntime()` is set, restoring the parent context captured on the channel envelope.

Without this plumbing, a Hangfire-backed run would appear as a forest of disconnected root spans — one per step. With it, an APM shows a single connected tree from the original caller down to every step.

> [!IMPORTANT]
> **On the Service Bus runtime a run is not one trace.** Its messages carry no trace context: `flow.trigger` belongs to the
> trace of the caller, and each `flow.step` begins a trace of its own. Search for the tag `run.id` to find all spans of a run,
> or for `RunId` in the logs.

### Sampling

OTel sampling for traces should be configured at the SDK, not at FlowOrchestrator. For low-volume systems start with `AlwaysOnSampler`; for high-volume production prefer parent-based sampling so trace continuity is preserved across the runtime boundary:

```csharp
builder.Services.AddOpenTelemetry().WithTracing(t => t
    .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(0.05))) // 5% root sampling
    .AddFlowOrchestratorInstrumentation()
    .AddOtlpExporter());
```

Metrics are aggregated, not sampled — leave the default cardinality limits in place and only override if you see exporter overflow warnings.

### Logger scopes and EventIds

The engine wraps every public entry point (`TriggerAsync`, `RunStepAsync`, `RetryStepAsync`) in `_logger.BeginScope(...)` carrying `RunId` and `FlowId`, plus `FlowName`, `TriggerKey`, `StepKey` and `StepType` where they apply. Every nested log line — including logs from your own step handlers — carries those properties automatically. Logging providers that honour scopes (Serilog, NLog, OpenTelemetry Logs, Application Insights, Datadog, …) surface them as searchable fields. Engine hot-path log calls go through source-generated `[LoggerMessage]` partial methods (`EngineLog.cs`) for zero-allocation, AOT-friendly emission. See [Logging integrations](#logging-integrations) below for concrete provider wireup.

Every line has a stable `EventId`, so that you can filter or alert on it without parsing the message. Many of the ids up to 3049 also have a constant in
`FlowOrchestrator.Core.Observability.LogEvents`, for example `LogEvents.StepFailed`. For the others the name below only says what it is: filter on the number. Which
ones to alert on is in the [Production Checklist](production-checklist.md#3-monitoring).

```text
// Runs
RunStarted                             = 1000   // information: a run has started
RunCompleted                           = 1001   // warning for Failed and TimedOut, otherwise information: a run has ended; the message has the status
RunFailed                              = 1002   // reserved: nothing logs it; use 1001 with level warning
RunStartTrackingFailed                 = 1003   // warning: a run could not be recorded at once; the trigger fails, unless a second try records it
TriggerRejectedDisabledFlow            = 1010   // warning: a trigger of a disabled flow; no run was started
IdempotencyKeyReleaseFailed            = 1011   // error: a trigger failed, and its run could not be closed or its idempotency key not be freed
StaleScheduleRejected                  = 1012   // warning: a schedule fired for a cron trigger that the flow no longer has; no run was started
IdempotencyReservationTakenOver        = 1013   // warning: a retry took over the key of a trigger that died before its run started
StaleReservationRunCompletionFailed    = 1014   // warning: the abandoned run of that key could not be closed
UnstartedRunNotClosed                  = 1027   // warning: a trigger failed, and nobody knows whether its run was recorded; if it was, it can be run later, at the latest by the next host that starts

// Steps
StepStarted                            = 2000   // debug: a handler is about to run
StepCompleted                          = 2001   // debug: an attempt ended Succeeded or Skipped
StepFailed                             = 2002   // error: an attempt ended Failed; with the exception when the handler threw, with the reason when it returned Failed
StepSkipped                            = 2003   // debug: a false When clause (without the compared values), or prerequisites that ended in another status. Not for the steps of a cancelled or timed-out run
WhenEvaluationFailed                   = 2005   // error: a When clause could not be evaluated; the step is skipped. Alert on this one
StepStartTrackingFailed                = 2006   // warning: the storage failed before the handler ran; the step is sent again
StepCompletionTrackingFailed           = 2007   // warning: the outcome of a step could not be recorded
StepSkipTrackingFailed                 = 2008   // warning: a step of a run that is over could not be recorded as skipped

// Sending steps
DispatchEnqueued                       = 3000   // debug: a step was handed to the runtime
DispatchAnnotateFailed                 = 3001   // warning: a step was sent, but that could not be noted; it may be sent twice
EventNotifierFailed                    = 3003   // warning: an IFlowEventNotifier threw; the run goes on
DispatchReassertFailed                 = 3004   // warning: the dispatch record of a waiting step could not be written again
TimeoutEnforcementRunFailed            = 3005   // warning: a run could not be ended at its deadline; tried again at the next sweep
LoopIterationAdmitted                  = 3006   // debug: an iteration of a ForEach was started
PendingRescheduleLedgerTaken           = 3007   // information: a waiting step had a dispatch record already; it is sent all the same
ResumedSignalDeliveredWhileClaimed     = 3008   // information: a signal came while its step was being parked; the step is sent at once
SignalRecheckFailed                    = 3009   // warning: the step could not look for its signal after it was parked; it looks again after 10 s
ClaimReleaseAfterFailedHandOffFailed   = 3010   // warning: a waiting step could not be sent, and its claim not be freed
DispatchReleaseAfterFailureFailed      = 3011   // error: a step could not be sent, and its record not be deleted; the sweep of unsent steps sends it
ReleaseAfterFailedStartFailed          = 3012   // warning: a step could not start, and its claim or record not be freed; recovery does it later
OrphanedClaimsReleased                 = 3013   // warning: claims of a worker that died before it started the step were freed
RetryRestoreFailed                     = 3014   // error: a retry could not be sent, and the step not be put back to Failed
ContinuationPassLimitReached           = 3015   // warning: the engine stopped deciding what is next in a run; recovery goes on with it
UnknownStepHandedBack                  = 3020   // information: a rolling deploy: this host does not know the step and hands it back
UnknownStepRemovedFromManifest         = 3021   // warning: a step that the flow no longer has was recorded as skipped
UnknownStepManifestCheckFailed         = 3022   // warning: the stored manifest could not be read; the unknown step is handed back
RemovedLoopSkipped                     = 3023   // warning: a ForEach was removed while a run was inside it
LoopBodyChanged                        = 3024   // information: the steps of a ForEach changed while a run was inside it
MissingLoopStepDispatched              = 3025   // debug: a step that was added to such a loop was sent
ContinuedAfterRedelivery               = 3026   // debug: a step that is over was delivered again; the run goes on from it
FinishEarlierAttemptFailed             = 3027   // warning: what an earlier attempt of a waiting step left could not be finished yet
RetrySentLater                         = 3028   // warning: an operator's retry could not be sent now; the sweep of unsent steps sends it
StepLeaseTakenOver                     = 3030   // warning: a step runs again, because the worker before did not end it
StepLeaseLost                          = 3031   // warning: another worker has taken the step over; the outcome of this attempt is discarded
StepLeasePinFailed                     = 3032   // warning: a ForEach that waits for its iterations could not keep its lease

// Pinned runs
FlowPinned                             = 1020   // information: new runs of a flow are pinned
OtherHostsIgnorePins                   = 1021   // warning: this host pins runs, another live host does not honour pins
HostIgnoresPins                        = 1022   // error: pinned runs are in flight, and this host ignores pins
VersionsWithOneName                    = 1023   // warning: different manifests in flight have the same Version
PinnedRunsOfUnknownFlows               = 1024   // warning: pinned runs are in flight whose flow this host does not register
PinnedHandlersMissing                  = 1025   // warning: this host has no handler for step types of a pinned flow
VersionNotSavedYet                     = 1026   // warning: the manifest version could not be stored at startup; the first run stores it
PinUnreadable                          = 3040   // warning: the pin of a run could not be read; the step is delivered again
StepParked                             = 3041   // warning: a step cannot run in this deployment; it is tried again
ManifestIntegrityMismatch              = 3042   // error: the stored text of a manifest version does not match its hash
RunBlocked                             = 3043   // error: a step has been parked for ParkReportAfter; once per park
RunUnpinned                            = 3044   // information: an operator released a run from its version
StepNotInPinnedVersion                 = 3045   // warning: a run got a step that its version does not have; it is skipped
ContinuationWaitsForVersion            = 3046   // warning: the version of a run is not available; tried again in a minute
PurgedRunDelivered                     = 3047   // debug: a step of a run that retention has deleted
WakeParksFailed                        = 3048   // warning: parked steps could not be made due at once; they are tried later
ParkTimedOut                           = 3049   // warning: a run is ended because a step was parked for ParkTimeout
ParkedStepSent                         = 5070   // debug: a parked step was sent again
ParkedStepNotSent                      = 5071   // warning: a parked step could not be sent; tried again later
ParkSweepFailed                        = 5072   // warning: the sweep of parked steps failed; it runs again in a few seconds
ParkTimeoutFailed                      = 5073   // warning: a run could not be ended at its ParkTimeout; tried again later
RecoveryWithoutManifest                = 5074   // warning: recovery only sent the queued steps of a run whose version is not available
WatchFailed                            = 5075   // warning: hosts and versions could not be checked; tried again later

// Startup, recovery and sweeps
FlowSynced                             = 5000   // information: a flow was stored
FlowSyncFailed                         = 5001   // warning: a flow could not be stored
RecurringJobSynced                     = 5002   // debug: a schedule was registered
RecurringJobRemoved                    = 5003   // debug: a schedule was removed: the flow is disabled, or the trigger has no cron expression
RecurringJobPaused                     = 5004   // information: a schedule stays paused
RetentionCleanupFailed                 = 5005   // warning: a retention sweep failed and was rolled back
TimeoutSweepFailed                     = 5010   // warning: the timeout sweep failed; tried again at the next one
RecurringJobOverrideRejected           = 5011   // warning: a stored cron override is not valid; the manifest's expression is used
RecoveryReleasedOrphanedClaims         = 5020   // warning: as 3013, at startup
RecoverySettledLoops                   = 5021   // information: a ForEach whose iterations are over was ended
RecoveryRedispatchedReadyStep          = 5022   // information: a step that was ready was sent
RecoverySkippedWhenFalse               = 5023   // information: a step was skipped, its When clause is false
RecoverySkippedBlockedStep             = 5024   // information: a step was skipped, its prerequisites are not met
RecoveryAdmittedLoopIteration          = 5025   // information: an iteration of a ForEach was started
RecoveryDispatchFailed                 = 5026   // error: a step could not be sent; the next recovery tries again
RecoveryDispatchReleaseFailed          = 5027   // error: and its record could not be deleted
RecoveryDispatchAnnotateFailed         = 5028   // warning: as 3001, at startup
RecoveryNothingOrphaned                = 5029   // debug: nothing to do for a run
RecoveryClosedZombieRun                = 5030   // information: a run whose steps are all over was closed
RecoveryZombieCloseFailed              = 5031   // warning: such a run could not be closed
RecoveryTriggerDataUnavailable         = 5032   // warning: the payload of a run could not be read; its steps may run without it
RecoveryRedeliveredLostStep            = 5033   // information: a step that was lost with the queue of the in-memory runtime was sent again
RecoveryRedeliveryFailed               = 5034   // error: such a step could not be sent; the next start tries again
RecoveryRestoredTriggerData            = 5035   // warning: the payload of a run was taken from the record of the run; the trigger headers are not in there (2.3.2)
HandlersMissing                        = 5036   // warning: at startup: no handler for step types of a flow; on a host that runs steps, these steps fail (2.4)
WhenClauseUnreadable                   = 5037   // warning: at startup: a mistake in a When clause; its step is skipped, or runs, when it should not (2.4)
UnsentDispatchRedelivered              = 5040   // warning: a step whose first sending never returned was sent again
UnsentDispatchRedeliveryFailed         = 5041   // error: such a step could not be sent; tried again later
UnsentDispatchUnknownStep              = 5042   // warning: such a step belongs to a flow that this host does not register
UnsentDispatchAnnotateFailed           = 5043   // warning: such a step was sent, but that could not be noted
UnsentDispatchSweepFailed              = 5044   // warning: the sweep of unsent steps failed; tried again at the next one
ExpiredLeaseRedelivered                = 5050   // warning: a step whose worker died, or lost its store, was sent again
ExpiredLeaseRedeliveryFailed           = 5051   // error: such a step could not be sent; tried again later
ExpiredLeaseUnknownStep                = 5052   // warning: such a step belongs to a flow that this host does not register
StepLeaseRenewalFailed                 = 5053   // warning: leases could not be renewed; they expire if that goes on for longer than StepLeaseDuration
ExpiredLeaseSweepFailed                = 5054   // warning: the sweep of expired leases failed; tried again at the next one
ServerRegistered                       = 5060   // information: this host is on the Servers page
ServerStoreMissing                     = 5061   // debug: the storage backend does not track servers
HeartbeatFailed                        = 5062   // warning: a heartbeat failed; the host is shown as stale if that goes on
PurgeFailed                            = 5063   // warning: rows of silent hosts could not be deleted; tried again later
ServersPurged                          = 5064   // information: rows of silent hosts were deleted
RemoveOnShutdownFailed                 = 5065   // warning: the row of this host could not be deleted when it stopped

// Hangfire runtime
RecurringJobRegistered                 = 3100   // information: a recurring job was registered
RecurringJobDeleted                    = 3101   // information: a recurring job was removed
LockTimeoutExceedsInvisibility         = 3160   // warning: Hangfire.PostgreSql: DistributedLockTimeout is longer than InvisibilityTimeout
StorageNotInspected                    = 3161   // debug: these timeouts could not be checked
InterruptedJobRequeued                 = 3162   // warning: a job that Hangfire gave up on because its storage was away is back on its queue
InterruptedJobLookFailed               = 3163   // debug: the look for such jobs failed; the next one is in a minute

// In-memory runtime
InMemoryJobRegistered                  = 3120   // information: a schedule was registered
InMemoryJobRemoved                     = 3121   // information: a schedule was removed
InMemoryJobFailed                      = 3122   // error: the run of a schedule could not be started; this tick is lost
InMemoryJobFireFailed                  = 3123   // error: firing a schedule threw; the other schedules go on
InMemoryNextOccurrenceFailed           = 3124   // error: the next tick could not be computed; the schedule stops until it is registered again
InMemoryTimerLoopTerminated            = 3125   // critical: no schedule fires in this process until it is restarted
InMemoryEnqueueTriggerFailed           = 3126   // error: a schedule that was triggered by hand could not start its run
InMemoryStepGivenUp                    = 3130   // error: a step could not be handled, and is given up until the host starts again
InMemoryDraining                       = 3131   // information: the host stops and waits for the steps that are running
InMemoryStepRedelivered                = 3132   // warning: a step could not be handled; it is delivered again

// Service Bus runtime
ServiceBusJobRegistered                = 3140   // information: a schedule was registered
ServiceBusJobUnchanged                 = 3141   // debug: a schedule was registered again with the same expression
ServiceBusJobRemoved                   = 3142   // information: a schedule was removed
ServiceBusSeedFailed                   = 3143   // error: the first tick of a schedule could not be sent
ServiceBusTickAdopted                  = 3144   // information: a tick that was on the queue already is used
ServiceBusInventoryFailed              = 3145   // warning: the ticks on the queue could not be read; each schedule sends a new one
ServiceBusScheduleNextSkipped          = 3146   // debug: no next tick, the schedule is no longer registered
ServiceBusCronQueueNotFound            = 3147   // error: the cron queue does not exist
ServiceBusCancelFailed                 = 3148   // debug: a tick could not be taken back
ServiceBusChainRevived                 = 3149   // warning: a schedule had no tick on the queue; a new one was sent. Runs due in between were not started
ServiceBusCronMessageUnreadable        = 3150   // error: a cron message could not be read; it is dead-lettered
ServiceBusCronFireFailed               = 3151   // error: the run of a schedule could not be started; the tick is delivered again
ServiceBusTickDropped                  = 3152   // information: a tick was dropped; the message says why
ServiceBusScheduleStateUnavailable     = 3153   // warning: the stored state of a schedule could not be read
ServiceBusCronProcessorError           = 3154   // error: the processor of the cron queue reports an error
ServiceBusTickMuted                    = 3155   // debug: a tick started no run: paused, disabled, or fired already
ServiceBusStopTimedOut                 = 3156   // warning: steps were cut off because the shutdown timeout ran out
ServiceBusStopFailed                   = 3157   // warning: a processor could not be stopped
ServiceBusStepBroughtBackLater         = 3158   // warning: a step message keeps failing; it is delivered again later
ServiceBusStepBringBackFailed          = 3159   // warning: and a later delivery could not be scheduled
ServiceBusTickBroughtBackLater         = 3170   // warning: a cron message keeps failing; it is delivered again later
ServiceBusTickBringBackFailed          = 3171   // warning: and a later delivery could not be scheduled
ServiceBusChainCheckFailed             = 3172   // warning: the check for schedules without a tick failed; it runs again in a minute
ServiceBusDisabledFlowSkipped          = 3173   // information: no processor for a disabled flow; restart the hosts after you enable it

// Signals and webhooks. 4001 and 4002 are used twice: the category tells them apart
WebhookReceived                        = 4000   // reserved: not logged
SignatureRejected                      = 4001   // warning: a webhook with a wrong or malformed signature. In the category FlowSignalDispatcher: a signal was stored, but its step could not be woken; the sweep of unsent steps sends it
ReplayRejected                         = 4002   // warning: a webhook that came before, or is too old. In the category FlowSignalDispatcher: the claim of the step could not be read; the step is woken later
RateLimited                            = 4003   // warning: a webhook above the rate limit
PayloadTooLarge                        = 4004   // warning: a webhook body over the limit, once a minute at the most
IpDenied                               = 4005   // warning: a webhook from an address that the IP lists do not allow
SecretInvalid                          = 4006   // warning: a webhook with a wrong X-Webhook-Key
DeliveryAccepted                       = 4007   // information: a webhook started a run
RejectionStoreFailed                   = 4008   // warning: the delivery log could not be written
ReplayStoreFailed                      = 4009   // reserved: not logged
RotationUsedPreviousKey                = 4010   // information: a webhook was signed with the previous key
ConflictingKeyFields                   = 4011   // warning: a trigger has both webhookHmacKey and webhookSecret; the first one is used
SignatureSchemeUnknown                 = 4012   // error: webhookSignatureScheme names a scheme that nothing can verify
ReplayKeyReleaseFailed                 = 4013   // warning: a delivery failed before its run started, and a repeated one is refused as a replay
ReplayKeyReleased                      = 4014   // information: a delivery failed before its run started; a repeated one is accepted
TriggerMisconfigured                   = 4015   // error: a webhook has a key that nothing checks, or an IP list or limit that cannot be read; once for each problem
FlowDisabled                           = 4016   // warning: a delivery to a disabled flow was refused, once a minute at the most
HostVerifierFailed                     = 4017   // warning: in Audit, your own verifier threw at a delivery that another gate had objected to
WebhookIsOpen                          = 4018   // warning: at startup: a webhook without a key, a scheme or a list of allowed addresses; anybody can call it. webhookSignatureScheme = "None" says that this is meant (2.4)
SignalDispatchNotRecorded              = 4401   // warning: a signal was stored, but not that its step is to be sent
SignalDispatchNotNoted                 = 4402   // warning: the step of a signal was sent, but that could not be noted; it may be sent twice
SignalWaitNotMeasured                  = 4403   // debug: a wait is missing from the metrics

// Dashboard
BasicAuthOutsideDevelopment            = 4100   // warning: Basic Auth is the only sign-in outside Development
WeakBasicAuthPassword                  = 4101   // warning: the Basic Auth password is short or well known
IdentityAccessEnabled                  = 4102   // information: how people sign in
UnprotectedReadOnly                    = 4103   // error: no authentication outside Development; the dashboard is read-only
UnprotectedAnonymousOperators          = 4104   // error: no authentication, and AllowAnonymousOperators is on
UnprotectedInDevelopment               = 4105   // warning: no authentication in Development; everybody may do everything
RestrictedSignalsWithoutIdentitySignIn = 4106   // warning: signals are restricted to roles, but nobody can sign in with one
RestrictedSignalDelivered              = 4107   // information: who delivered a restricted signal
SignalDeliveryDenied                   = 4108   // warning: a signal was refused; the message says why
UnregisteredFlowSignalsUseOperatorRule = 4109   // warning: UnregisteredFlowSignals is OperatorRule
SignalRestrictionUnavailable           = 4110   // warning: a signal for a pinned run was answered 503; its restriction cannot be checked here
OperatorAction                         = 4111   // information: who has changed what through the dashboard or its API: user, sign-in, method, path, status. Category FlowOrchestrator.Dashboard.Audit (2.4)
StorageUnavailable                     = 4200   // warning: a request was answered 503: the storage is away for the moment, or refuses the login (is the password right?), or the first request with the same key has not started its run yet
ParksNotWoken                          = 4210   // warning: a cancelled run ends a little later, its parked steps could not be made due
NotifierFailed                         = 4300   // warning: an IFlowEventNotifier threw when it was told of a run that the dashboard ended

// Database migration and indexes
MigrationsStarting                     = 7201   // information: SQL Server
MigrationsCompleted                    = 7202   // information: SQL Server
MigrationsFailed                       = 7203   // error: SQL Server; the host does not start
MigrationDeadlockRetry                 = 7210   // warning: SQL Server: another host migrates at the same time; tried again, up to 5 times
MigrationWaitsForTables                = 7221   // information: the columns of 2.2 wait for a transaction; tried again
MigrationConflict                      = 7222   // information: another host creates the schema at the same time; tried again
OpenStepIndexBuilding                  = 7216   // information: IX_FlowSteps_RunId_Open is built in the background
OpenStepIndexBuilt                     = 7217   // information: and is there
OpenStepIndexFailed                    = 7218   // warning: and could not be built; the engine is slower, and the next start tries again
OpenStepIndexElsewhere                 = 7219   // information: another host builds it
OpenStepIndexSkipped                   = 7220   // warning: SQL Server edition without online builds and a large table: run the statement in the message yourself
SearchIndexesBuilding                  = 7204   // information: SQL Server: the indexes for the run search are built in the background
SearchIndexesBuilt                     = 7205   // information: and are there
SearchIndexesFailed                    = 7206   // warning: and could not be built; the search is slower, and the next start tries again
SearchIndexesSkipped                   = 7207   // warning: as 7220, for the run search
TokenIndexNeedsCompatibilityLevel      = 7208   // warning: UseRunSearchIndex() needs compatibility level 130
SearchIndexesElsewhere                 = 7209   // information: another host builds them
TrigramIndexBuilding                   = 7211   // information: PostgreSQL: the index for the run search is built in the background
TrigramIndexBuilt                      = 7212   // information: and is there
TrigramIndexFailed                     = 7213   // warning: and could not be built; the search is slower, and the next start tries again
TokenIndexNotSupported                 = 7214   // warning: UseRunSearchIndex() does nothing on PostgreSQL
TrigramIndexElsewhere                  = 7215   // information: another host builds it
BackfillStarted                        = 7301   // information: UseRunSearchIndex(): the runs that exist are indexed
BackfillProgress                       = 7302   // information: how far that is
BackfillCompleted                      = 7303   // information: all are indexed
BackfillElsewhere                      = 7304   // debug: another host does it
BackfillFailed                         = 7305   // warning: it stopped, and goes on at the next start
OrphansSwept                           = 7306   // information: words of deleted runs were removed
```

EventId 4111 is the audit trail of the dashboard: one line for each call that changes something. It is only in the log, not in the database; see
[Who changed what](production-checklist.md#who-changed-what).

The `flow.trigger` activity also receives a `flow.disabled = true` tag when the engine
silent-skips a trigger for a disabled flow (v1.22+). Filter your APM by this tag to count
how often a disabled flow is still triggered through the API or by a late cron tick. A webhook
request for a disabled flow is answered `403` by the endpoint and does not reach the engine.

### Logging integrations

The library is logging-framework-agnostic — it only uses `Microsoft.Extensions.Logging.ILogger<T>`. Plug in any provider that honours `ILogger.BeginScope` and you get the engine's correlation properties (`RunId`, `FlowId`, `FlowName`, `TriggerKey`, `StepKey`, `StepType`) on every nested log line, including logs emitted by your own step handlers.

#### Microsoft.Extensions.Logging (Console)

Built into the framework. Scopes are off by default — opt in via the formatter options:

```csharp
builder.Logging.AddJsonConsole(o => o.IncludeScopes = true);
// or
builder.Logging.AddSimpleConsole(o => o.IncludeScopes = true);
```

Output:

```json
{ "Timestamp":"…", "EventId":2002, "LogLevel":"Error",
  "Category":"FlowOrchestrator.Core.Execution.FlowOrchestratorEngine",
  "Message":"Step execution failed for submit_to_wms",
  "Scopes":[{"RunId":"3fa85f64-…","FlowId":"a1b2c3d4-…","StepKey":"submit_to_wms",
             "FlowName":"OrderFulfillmentFlow","StepType":"CallExternalApi"}] }
```

#### Serilog

```bash
dotnet add package Serilog.AspNetCore
dotnet add package Serilog.Sinks.Seq      # or Console / File / Datadog / Splunk / …
```

<!-- not compiled: needs the Serilog packages -->
```csharp
builder.Host.UseSerilog((ctx, cfg) => cfg
    .ReadFrom.Configuration(ctx.Configuration)
    .Enrich.FromLogContext()                        // <-- required so scope props become structured fields
    .Enrich.WithProperty("Service", "OrderHub")
    .WriteTo.Seq("http://seq:5341"));
```

Query in Seq / any structured sink:

```
EventId.Id = 2002 and StepKey = 'submit_to_wms'
```

#### NLog

```bash
dotnet add package NLog.Web.AspNetCore
```

<!-- not compiled: needs the NLog package -->
```csharp
builder.Host.UseNLog();
```

`nlog.config` — use `${scopeproperty}` to render scope keys:

```xml
<targets>
  <target xsi:type="Console" name="console"
          layout="${longdate} ${level} ${event-properties:item=EventId_Id} run=${scopeproperty:item=RunId} step=${scopeproperty:item=StepKey} - ${message} ${exception:format=tostring}" />
</targets>
```

#### OpenTelemetry Logs (auto trace correlation)

When you already use OTel for traces, exporting logs through the same pipeline gives automatic `TraceId` / `SpanId` correlation in every log line — clicking a log in your APM jumps straight to the trace:

```csharp
using FlowOrchestrator.Core.Observability;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

builder.Logging.AddOpenTelemetry(o =>
{
    o.IncludeFormattedMessage = true;
    o.IncludeScopes = true;                         // <-- emits RunId/FlowId/StepKey as log attributes
    o.ParseStateValues = true;
    o.AddOtlpExporter();
});

builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddFlowOrchestratorInstrumentation().AddOtlpExporter())
    .WithMetrics(m => m.AddFlowOrchestratorInstrumentation().AddOtlpExporter());
```

#### Application Insights / Datadog / Splunk / Seq / Loki

All honour `BeginScope` — scope properties surface as `customDimensions` (App Insights), structured tags (Datadog/Splunk/Loki), or top-level fields (Seq) automatically. No FlowOrchestrator-specific configuration required beyond enabling scopes on the provider.

> [!TIP]
> If your scope properties are missing in the sink output, the provider almost certainly has scopes disabled by default. Search its docs for `IncludeScopes` (Microsoft.Extensions.Logging.Console, OpenTelemetry), `Enrich.FromLogContext` (Serilog), or `${scopeproperty}` (NLog).

### Health checks

Wire the bundled storage probe so a load balancer can drop traffic when the flow store is unreachable:

```csharp
using FlowOrchestrator.Core.HealthChecks;

builder.Services.AddHealthChecks().AddFlowOrchestratorHealthChecks();
app.MapHealthChecks("/health");
```

The check resolves whichever `IFlowStore` you registered (SQL Server, PostgreSQL, in-memory). The probe budget (`timeout`, 5 s by default) and the status that it reports on a failure (`failureStatus`, `Unhealthy` by default) are parameters. See [Production Checklist](production-checklist.md#3-monitoring) for the full operational story.

### Running with .NET Aspire

When running under Aspire, `OTEL_EXPORTER_OTLP_ENDPOINT` is injected automatically. Spans and metrics appear in the Aspire Dashboard with no extra configuration beyond `AddFlowOrchestratorInstrumentation()`.

> [!IMPORTANT]
> **For the engine's structured logs to show up in Aspire's Logs tab** (with `RunId` / `StepKey` / `EventId` as searchable attributes), wire up `builder.Logging.AddOpenTelemetry(...)` with `IncludeScopes = true` and `AddOtlpExporter()` — see the [OpenTelemetry Logs](#opentelemetry-logs-auto-trace-correlation) example above. OTel's tracing and metrics pipelines do *not* automatically wire the logging pipeline; without this snippet the Logs tab will be empty even though traces and metrics flow through.

---

## Run Control State

```http
GET /flows/api/runs/{runId}/control
```

Returns the current control record for a run:

```json
{
  "runId": "9a1c...",
  "flowId": "3f7d...",
  "triggerKey": "manual",
  "idempotencyKey": "batch-2026-04-20-001",
  "createdAtUtc": "2026-04-20T12:00:00Z",
  "timeoutAtUtc": "2026-04-20T12:10:00Z",
  "cancelRequested": false,
  "cancelReason": null,
  "cancelRequestedAtUtc": null,
  "timedOutAtUtc": null
}
```

This is useful for diagnosing why a run stopped or was cancelled.

---

## Active Runs

```http
GET /flows/api/runs/active
```

Returns all runs currently in `Running` status. Use this to build operational monitors or alert on stuck runs.

---

## Dashboard Statistics

```http
GET /flows/api/runs/stats
```

```json
{
  "totalFlows": 6,
  "activeRuns": 2,
  "completedToday": 47,
  "failedToday": 1
}
```

`totalFlows` counts the enabled flows. *Today* is the current day in UTC; `completedToday` counts runs that ended `Succeeded`.

---

## Data Retention

FlowOrchestrator can automatically delete old run data to prevent unbounded database growth.

```csharp
options.Retention.Enabled = true;
options.Retention.DataTtl = TimeSpan.FromDays(30);     // delete runs older than 30 days
options.Retention.SweepInterval = TimeSpan.FromHours(1); // run the sweep every hour
```

When enabled, `FlowRetentionHostedService` runs on the configured interval and calls `IFlowRetentionStore.CleanupAsync(cutoffUtc, cancellationToken)`.

**Nothing cascades.** The per-run tables carry no foreign key to `FlowRuns`, so `CleanupAsync` deletes each one explicitly, inside one transaction, for every run whose `CompletedAt` is older than the cutoff:

`FlowStepClaims` · `FlowStepLeases` · `FlowStepDispatches` · `FlowStepParks` · `FlowLoopProgress` · `FlowSignalWaiters` · `FlowRunControls` · `FlowIdempotencyKeys` · `FlowOutputs` · `FlowStepAttempts` · `FlowSteps` · `FlowRuns`
(PostgreSQL: the `flow_*` snake_case equivalents.) Runs that are still `Running` are left alone. `FlowDefinitions`, `FlowScheduleStates`, `FlowManifestVersions` and `WebhookRejections` are not cleaned; what to do about the last one is in the [Production Checklist](production-checklist.md#retention). A `FlowEvents` table left over from 1.x is not touched; see [Migrating to 2.0](migrating-to-2.0.md#step-8--database).

> [!WARNING]
> `FlowStepDispatches` / `flow_step_dispatches` and `FlowSignalWaiters` / `flow_signal_waiters` were **not** deleted before the fix for [#188](https://github.com/hoangsnowy/FlowOrchestrator/issues/188) — the sweep relied on a cascade that does not exist. Both tables grew by one row per dispatched step and per parked signal, for every run ever executed, and were never reclaimed.
>
> Because both new `DELETE`s join back to `FlowRuns`, rows whose run was already purged by an earlier release are now **orphaned and unreachable by the sweep**. If you have been running retention, reclaim them once by hand:
>
> ```sql
> DELETE fsd FROM FlowStepDispatches fsd
> WHERE NOT EXISTS (SELECT 1 FROM FlowRuns fr WHERE fr.Id = fsd.RunId);
>
> DELETE fsw FROM FlowSignalWaiters fsw
> WHERE NOT EXISTS (SELECT 1 FROM FlowRuns fr WHERE fr.Id = fsw.RunId);
> ```
>
> Run it during a quiet window: on a long-lived deployment these tables can hold far more rows than `FlowRuns` itself.

Custom `IFlowRetentionStore` implementations must delete these tables explicitly for the same reason — there is no referential action to inherit.

> [!IMPORTANT]
> The transaction has to fit into the command timeout of the connection, 30 seconds by default. The first sweep of a database with a
> large history can take longer: it is rolled back, Warning 5005 is logged, and the next sweep tries the same again. See
> [A large backlog](production-checklist.md#a-large-backlog).

> [!TIP]
> `SweepInterval` defaults to 1 hour and `DataTtl` defaults to 30 days. Retention is disabled by default — opt in explicitly.

| Option | Default | Description |
|---|---|---|
| `Retention.Enabled` | `false` | Enable the background sweep |
| `Retention.DataTtl` | 30 days | Runs that ended longer ago than this are deleted |
| `Retention.SweepInterval` | 1 hour | How often the sweep runs |
