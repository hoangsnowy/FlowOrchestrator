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

When enabled, FlowOrchestrator registers an `ActivitySource` and a `Meter`, both named `FlowOrchestrator`, on the singleton `FlowOrchestratorTelemetry` — emitting spans and metrics compatible with any OTLP-compatible backend (Jaeger, Grafana Tempo, Azure Monitor, Aspire Dashboard).

```csharp
options.Observability.EnableOpenTelemetry = true;
```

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
| `flow.step.when` | Internal | When a step's `When` clause is evaluated | `flow.id`, `run.id`, `step.key`, `flow.when.expression`, `flow.when.resolved`, `flow.when.result` |
| `flow.step.poll` | Internal | One per polling iteration in `PollableStepHandler` | `flow.id`, `run.id`, `step.key`, `flow.poll.attempt`, `flow.poll.condition_met` |
| `flow.runtime.execute` | Consumer | One per runtime work item (Hangfire job or InMemory channel envelope). Restores the parent `traceparent` captured at enqueue, so step spans become children of the original caller. | `messaging.system` (`hangfire` / `in_memory_channel`), `messaging.operation=process`, `messaging.message.id` |
| `flow.webhook.receive` | Server | One per inbound webhook hit, parented onto the caller's `traceparent` header | `flow.webhook.slug_or_id` |
| `flow.signal.deliver` | Server | One per inbound signal HTTP call, parented onto the caller's `traceparent` | `flow.run_id`, `flow.signal_name` |

Failures set `Status = Error` on the activity and add an `exception` event with the standard
OTel tags (`exception.type`, `exception.message`, `exception.stacktrace`). APMs treat the span as
red without any extra configuration.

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
| `flow_runs_completed` | counter | runs | `status` |
| `flow_steps_completed` | counter | steps | `flow_id`, `status` |
| `flow_step_duration_ms` | histogram | ms | `flow_id`, `step_key`, `status` |
| `flow_step_queue_delay_ms` | histogram | ms | `flow_id`, `step_key` |
| `flow_step_retries` | counter | retries | `flow_id`, `step_key` |
| `flow_step_skipped` | counter | steps | `flow_id`, `step_key`, `reason` (`when_false` / `prerequisites_unmet`) |
| `flow_step_poll_attempts` | counter | attempts | `flow_id`, `step_key` |
| `flow_step_dispatch_duration_ms` | histogram | ms | `runtime` (`hangfire` / `in_memory` / `service_bus`), `mode` (`enqueue` / `schedule`), `outcome` (`ok` / `error`) — how long the runtime adapter took to accept a dispatch. Compare p50 with p95 per runtime to see whether a trigger-latency tail sits on the broker / job store (#192). The InMemory runtime only times `enqueue`; its `schedule` returns before doing any work. |
| `flow_step_claim_lost` | counter | attempts | `flow_id`, `step_key` |
| `flow_step_parked` | counter | steps | `flow_id`, `reason` (`MissingHandler` / `VersionMissing` / `IntegrityMismatch`) — a step of a [pinned run](manifest-pinning.md) that the current deployment cannot run (2.2) |
| `flow_signal_wait_ms` | histogram | ms | `flow_id`, `step_key`, `signal_name` — recorded by `FlowSignalDispatcher` on delivery |
| `flow_cron_lag_ms` | histogram | ms | `flow_id`, `trigger_key`, `runtime` (`hangfire` / `in_memory`) — gap between scheduled fire and actual dispatch. The Service Bus runtime does not currently emit cron-lag samples. |
| `webhook_received_total` | counter | webhooks | `flow`, `result` (`accepted` / `rejected` / `off`), `scheme` — emitted on every webhook receive (v1.25) |
| `webhook_rejected_total` | counter | webhooks | `flow`, `reason` (`signature_invalid` / `replay` / `rate_limited` / `payload_too_large` / `ip_denied` / `secret_invalid` / `signature_scheme_unknown` / `signature_scheme_missing` / `secret_not_configured` / `ip_rules_invalid`) (v1.25) |
| `webhook_body_bytes` | histogram | bytes | `flow` — body size of every webhook receive (v1.25) |
| `webhook_processing_ms` | histogram | ms | `flow`, `result` — wall-clock pipeline processing time (v1.25) |

`step_key` is the **manifest** key: a ForEach child reports as `process_items.validate`, not
`process_items.37.validate`, so a 500-item loop is one series rather than 500. Spans (`step.key`) and
log scopes keep the full runtime key, which is where a single iteration is diagnosed.

### Distributed tracing across the runtime

A single `traceId` connects everything from the inbound HTTP request to the last step's exit:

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

### Sampling

OTel sampling for traces should be configured at the SDK, not at FlowOrchestrator. For low-volume systems start with `AlwaysOnSampler`; for high-volume production prefer parent-based sampling so trace continuity is preserved across the runtime boundary:

```csharp
.WithTracing(t => t
    .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(0.05))) // 5% root sampling
    .AddFlowOrchestratorInstrumentation()
    .AddOtlpExporter());
```

Metrics are aggregated, not sampled — leave the default cardinality limits in place and only override if you see exporter overflow warnings.

### Logger scopes and EventIds

The engine wraps every public entry point (`TriggerAsync`, `RunStepAsync`, `RetryStepAsync`) in `_logger.BeginScope(...)` carrying `RunId` and `FlowId`, plus `FlowName`, `TriggerKey`, `StepKey` and `StepType` where they apply. Every nested log line — including logs from your own step handlers — carries those properties automatically. Logging providers that honour scopes (Serilog, NLog, OpenTelemetry Logs, Application Insights, Datadog, …) surface them as searchable fields. Engine hot-path log calls go through source-generated `[LoggerMessage]` partial methods (`EngineLog.cs`) for zero-allocation, AOT-friendly emission. See [Logging integrations](#logging-integrations) below for concrete provider wireup.

Stable `EventId` constants are defined in `FlowOrchestrator.Core.Observability.LogEvents` so production users can filter or alert on a specific log event without parsing the message template:

```csharp
LogEvents.RunStarted                 = 1000
LogEvents.RunCompleted               = 1001
// 1010 = TriggerRejectedDisabledFlow — TriggerAsync skipped because IFlowStore.IsEnabled = false (v1.22+).
//        Emitted by the internal source-generated EngineLog; there is no LogEvents constant — filter on EventId.Id.
LogEvents.StepStarted                = 2000
LogEvents.StepCompleted              = 2001
LogEvents.StepFailed                 = 2002
LogEvents.StepSkipped                = 2003
LogEvents.WhenEvaluationFailed       = 2005
LogEvents.DispatchEnqueued           = 3000
LogEvents.PendingRescheduleLedgerTaken       = 3007   // Pending reschedule found its ledger row taken; dispatched anyway (v1.33+)
LogEvents.ResumedSignalDeliveredWhileClaimed = 3008   // signal found by the post-release re-check; the step is sent again at once (v1.33+)
LogEvents.SignalRecheckFailed                = 3009   // post-release waiter re-check failed; the step looks again after 10 s (v1.33+, before 2.2 at its safety net)
// 3130 / 3132 = in-memory runtime: a step could not be handled and was given up until the next start (error) / is delivered again (warning, 2.2).
LogEvents.StepLeaseTakenOver                 = 3030   // a delivery took over a step whose worker stopped renewing its lease (2.0) — warning
LogEvents.StepLeaseLost                      = 3031   // an attempt found its lease taken over; its outcome was discarded (2.0) — warning
LogEvents.StepLeasePinFailed                 = 3032   // a loop step parked on its barrier could not make its lease permanent (2.0) — warning
// 1013 = IdempotencyReservationTakenOver — a retry took over the key of a trigger that died before its run started (2.0).
// 1014 = StaleReservationRunCompletionFailed — the abandoned run of that key could not be completed Failed (2.0).
// 1003 = a run could not be recorded at once; the trigger fails, unless a second try records it (warning).
// 1011 = a trigger failed, and its run could not be closed or its idempotency key not be freed (error).
// 1027 = a trigger failed, and nobody knows whether its run was recorded; if it was, it can be run later, at the latest by the next host that starts (2.2) — warning.
// 5032 = the payload of a run could not be read; its steps may run without it (warning). 5035 = it was taken from the record of the run, which has no trigger headers (2.3.2) — warning.
// 5050–5054 = step-lease sweep and renewal (FlowStepLeaseHostedService, 2.0): 5050 an expired lease's step was
//        redelivered (warning — a worker died holding it), 5051 that redelivery failed, 5052 the step is unknown to
//        this host, 5053 a renewal failed (leases expire if renewals keep failing), 5054 the sweep pass failed.
// 3160 = Hangfire.PostgreSql DistributedLockTimeout is longer than InvisibilityTimeout (startup warning, 2.0).
// 7216–7220 = background build of the open-step index (IX_FlowSteps_RunId_Open / ix_flow_steps_run_id_open, 2.0):
//        building, built, failed (the completion gate stays correct, only slower), left to another host, and
//        7220 (SQL Server, warning) a large FlowSteps table on an edition without online builds — build it by hand.
LogEvents.OtherHostsIgnorePins               = 1021   // this host pins runs, another live host does not honour pins (2.2) — warning
LogEvents.HostIgnoresPins                    = 1022   // pinned runs are in flight, and this host ignores pins (2.2) — error
LogEvents.PinnedRunsOfUnknownFlows           = 1024   // pinned runs whose flow this host does not register (2.2) — warning
LogEvents.StepParked                         = 3041   // a step of a pinned run cannot run in this deployment; it is tried again (2.2) — warning
LogEvents.ManifestIntegrityMismatch          = 3042   // the stored text of a manifest version does not match its hash (2.2) — error
LogEvents.RunBlocked                         = 3043   // a step has been parked for ParkReportAfter (2.2) — error, once per park
LogEvents.RunUnpinned                        = 3044   // an operator released a run from its version (2.2)
LogEvents.ParkTimedOut                       = 3049   // a run is ended because a step was parked for ParkTimeout (2.2) — warning
// 1020, 1023, 1025, 1026, 3040, 3045–3048, 5070–5075 = further pinning events: a flow is pinned, two manifests under one version name, handlers
//        or versions missing at startup, a pin that could not be read, the sweep of parked steps. The messages say what to do.
// 7221 = SQL Server / PostgreSQL migration: adding the columns for pinned runs waits for a transaction that uses the table; tried again (2.2).
// 7222 = SQL Server / PostgreSQL migration: another host is creating the schema at the same time; tried again (2.2).
// 7210 = SQL Server migration pass chosen as a deadlock victim (another host migrating or building an index
//        online); the idempotent pass is retried, up to 5 times (2.0.1) — warning.
//        These are emitted by internal source-generated loggers; filter on EventId.Id.

// Signals (category FlowOrchestrator.Core.Execution.FlowSignalDispatcher): 4001 a signal was stored, but its step could not be woken now; the sweep of
//        unsent dispatches sends it. 4002 the claim state was unreadable, the nudge is delayed. 4401 the store of the signals does not record
//        that the step is to be sent, and doing so failed (2.2). 4402 the step was sent, but that could not be noted; it may be sent twice (2.2).
//        4403 the wait is missing from the metrics (2.2) — debug.
// 4300 = the dashboard completed a run itself (Cancel), and the event notifier threw when it was told (2.2) — warning.

// Webhook hardening pipeline EventIds (4000–4099 reserved, v1.25+). These are emitted by the internal
// FlowOrchestrator.Dashboard.Webhooks.Logging.WebhookLog — there is no public constant class, so filter
// on EventId.Id. Names below are descriptive only.
WebhookReceived               = 4000   // reserved
SignatureRejected             = 4001   // HMAC mismatch / malformed header — warning
ReplayRejected                = 4002   // skew or nonce reused — warning
RateLimited                   = 4003   // token bucket empty — warning
PayloadTooLarge               = 4004   // body cap exceeded, once a minute at the most — warning
IpDenied                      = 4005   // CIDR allow/deny miss — warning
SecretInvalid                 = 4006   // legacy X-Webhook-Key / bearer-secret mismatch — warning
DeliveryAccepted              = 4007   // run dispatched — info
RejectionStoreFailed          = 4008   // DLQ write failed — warning
ReplayStoreFailed             = 4009   // reserved
RotationUsedPreviousKey       = 4010   // accepted with rotated-out key — info
ConflictingKeyFields          = 4011   // both webhookHmacKey and webhookSecret configured — warning
SignatureSchemeUnknown        = 4012   // webhookSignatureScheme names a scheme nothing can verify — error
TriggerMisconfigured          = 4015   // a key that nothing checks, or an IP list or limit that cannot be read (2.3.2) — error
FlowDisabled                  = 4016   // delivery to a disabled flow, once a minute at the most (2.3.2) — warning
HostVerifierFailed            = 4017   // Audit: your own verifier threw after another gate had objected (2.3.2) — warning

// Dashboard API storage events (4200–4299 reserved, 2.0.1+), emitted by the internal DashboardStorageLog.
ParksNotWoken                 = 4210   // a cancelled run's parked steps could not be made due at once; it ends a little later (2.2) — warning
StorageUnavailable            = 4200   // a request answered 503 + Retry-After: the storage failed transiently — warning
```

The `flow.trigger` activity also receives a `flow.disabled = true` tag when the engine
silent-skips a trigger for a disabled flow (v1.22+). Filter your APM by this tag to count
how often disabled-flow triggers are still being attempted (a useful signal that a webhook
producer or cron job hasn't picked up the disable yet).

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
  "Scopes":[{"RunId":"3fa85f64-…","FlowId":"a1b2c3d4-…","StepKey":"submit_to_wms"}] }
```

#### Serilog

```bash
dotnet add package Serilog.AspNetCore
dotnet add package Serilog.Sinks.Seq      # or Console / File / Datadog / Splunk / …
```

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
builder.Services.AddHealthChecks().AddFlowOrchestratorHealthChecks();
app.MapHealthChecks("/health");
```

The check resolves whichever `IFlowStore` you registered (SQL Server, PostgreSQL, in-memory). Probe budget defaults to 5 s and is configurable. See [Production Checklist](production-checklist.md#3-monitoring) for the full operational story.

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
(PostgreSQL: the `flow_*` snake_case equivalents.) A `FlowEvents` table left over from 1.x is not touched; see [Migrating to 2.0](migrating-to-2.0.md#step-8--database).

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

> [!TIP]
> `SweepInterval` defaults to 1 hour and `DataTtl` defaults to 30 days. Retention is disabled by default — opt in explicitly.

| Option | Default | Description |
|---|---|---|
| `Retention.Enabled` | `false` | Enable the background sweep |
| `Retention.DataTtl` | 30 days | Runs older than this threshold are deleted |
| `Retention.SweepInterval` | 1 hour | How often the sweep runs |
