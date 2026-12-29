# Configuration Reference

Complete reference for all options available on `FlowOrchestratorBuilder` and `FlowDashboardOptions`.

`services.AddFlowOrchestrator(options => ...)` ships in `FlowOrchestrator.Core` (namespace
`Microsoft.Extensions.DependencyInjection`, so no `using` is needed). Storage backends and runtimes
are extension methods on the `options` builder, each from its own package.

## FlowOrchestratorBuilder

### Storage

| Method | Description |
|---|---|
| `options.UseSqlServer(string connStr)` | Configure SQL Server persistence (Dapper) |
| `options.UsePostgreSql(string connStr)` | Configure PostgreSQL persistence (Npgsql) |
| `options.UseInMemory()` | Configure in-process storage (no persistence) |

Call exactly one of these, or register the stores of a [custom backend](storage.md#custom-backend). Without a storage backend `AddFlowOrchestrator()` throws `InvalidOperationException`.

### Flows

```csharp
options.AddFlow<TFlow>()
```

Registers a flow class. `TFlow` must implement `IFlowDefinition` and have a public parameterless constructor. Call once per flow.

### Runtime Adapter

Choose exactly one runtime adapter and select it **inside** the `AddFlowOrchestrator()` callback:

| Method | Package | Notes |
|---|---|---|
| `options.UseHangfire()` | `FlowOrchestrator.Hangfire` | Steps run as Hangfire background jobs, cron triggers as Hangfire recurring jobs. Register Hangfire itself (`AddHangfire` / `AddHangfireServer`). |
| `options.UseInMemoryRuntime()` | `FlowOrchestrator.InMemory` | `Channel<T>` dispatcher + `PeriodicTimer` cron, single process. |
| `options.UseAzureServiceBusRuntime(...)` | `FlowOrchestrator.ServiceBus` | Topic + subscription-per-flow, self-perpetuating cron messages. |

Omitting the runtime throws `InvalidOperationException` from `AddFlowOrchestrator()` (1.x silently
registered a Hangfire dispatcher whose jobs could not run without `UseHangfire()`). A custom runtime
may instead register its own `IStepDispatcher`, `IRecurringTriggerDispatcher` and
`IRecurringTriggerInspector`; the effective-cron logic (dashboard pause / override, enabled flag) is
Core's `RecurringTriggerSync` and is shared by every runtime. Runtime registrations use `TryAdd`, so
the first runtime selected inside the callback wins.

Only when using the Hangfire runtime must Hangfire's own services (`AddHangfire` / `AddHangfireServer`) be registered **before** `AddFlowOrchestrator()`:

**Hangfire runtime** (SQL Server or PostgreSQL persistence, distributed workers):

```csharp
builder.Services.AddHangfire(c => c.UseSqlServerStorage(connStr));
builder.Services.AddHangfireServer();

builder.Services.AddFlowOrchestrator(options =>
{
    options.UseSqlServer(connStr);  // or UsePostgreSql(...)
    options.UseHangfire();           // FlowOrchestrator.Hangfire — wires the Hangfire runtime
    options.AddFlow<MyFlow>();
});
```

**InMemory runtime** (no Hangfire at all — `Channel<T>` step dispatcher + `PeriodicTimer` cron):

```csharp
builder.Services.AddFlowOrchestrator(options =>
{
    options.UseInMemory();           // in-process storage
    options.UseInMemoryRuntime();    // Channel<T> dispatcher + PeriodicTimer cron
    options.AddFlow<MyFlow>();       // do NOT call UseHangfire() here
});
```

> [!NOTE]
> The InMemory and Service Bus runtimes need no Hangfire package of any kind: since 2.0 `AddFlowOrchestrator()` lives in `FlowOrchestrator.Core`, so neither `FlowOrchestrator.Hangfire` nor `Hangfire.Core` is in their dependency graph. Cron parsing is handled by [Cronos](https://github.com/HangfireIO/Cronos).

> [!TIP]
> Storage and runtime are independent. `UseInMemoryRuntime()` works equally with `UseSqlServer()` or `UsePostgreSql()` if you want in-process step execution but durable run state.
>
> Steps queued on the in-memory runtime live in the process (its channel and timers), so they stop with it;
> the run state does not. On the next start, recovery re-enqueues every step that was dispatched but had not
> started — including a `Pending` poll or a parked `WaitForSignal` whose delayed re-attempt was lost — and
> the execution claim still runs each step once. A step that could not be handled because the database did not answer is tried
> again for about three minutes; after an outage of more than a minute, a `Pending` poll can then be checked twice as often until it ends. Run **one** replica with this combination: a second replica
> starting while the first is alive re-enqueues the first one's queued steps too. The claim keeps that safe
> for ordinary steps, but a `Pending` poll then ends up polled by both replicas.

**Azure Service Bus runtime** (v1.22+ — several hosts on one namespace):

```csharp
builder.Services.AddFlowOrchestrator(options =>
{
    options.UseSqlServer(connStr);     // (or UsePostgreSql / UseInMemory)
    options.UseAzureServiceBusRuntime(sb =>
    {
        sb.ConnectionString   = builder.Configuration.GetConnectionString("ServiceBus")!;
        sb.AutoCreateTopology = true;        // creates topic + sub-per-flow at startup
        // sb.StepTopicName    = "flow-steps";          // defaults shown
        // sb.CronQueueName    = "flow-cron-triggers";
        // sb.SubscriptionPrefix = "flow-";
        // sb.MaxConcurrentCallsPerSubscription = 32;   // steps of one flow at once, per host
    });
    options.AddFlow<MyFlow>();
});
```

The Service Bus runtime publishes step messages to a shared topic (`flow-steps`) with one
SQL-filtered subscription per registered flow (filter: `FlowId = '{flowId}'`), and runs cron
triggers as self-perpetuating scheduled messages on a dedicated queue (`flow-cron-triggers`).
The engine's *Dispatch many, Execute once* invariant (dispatch ledger + claim guard) makes
the at-least-once delivery model of Service Bus correct.

`AutoCreateTopology = true` (default) creates topic / queue / subscriptions via
`ServiceBusAdministrationClient` at startup — requires Manage rights on the connection
string. Set to `false` when topology is provisioned via IaC (Bicep / Terraform) and the
deploy identity has only Send / Listen rights. Create a subscription for every registered flow then,
also for disabled ones: the topic drops messages that no subscription takes.

The inputs of a step and the trigger headers have to fit into one message: 256 KB on the Standard tier, more on Premium. A step that
polls or waits for a signal carries the values of its inputs. For large data, pass its address and not the data.

A host starts a processor only for the flows that are enabled at that moment. When you enable a flow
later, its steps wait on the subscription until a host is started, so restart the hosts afterwards.

### ServiceBusRuntimeOptions

| Property | Type | Default | Description |
|---|---|---|---|
| `ConnectionString` | `string` | — | Connection string of the namespace, with its key. Required; `UseAzureServiceBusRuntime` throws when empty. Microsoft Entra ID (a managed identity) is not supported. |
| `StepTopicName` | `string` | `"flow-steps"` | Topic that step-dispatch messages are published to; shared by all registered flows. |
| `CronQueueName` | `string` | `"flow-cron-triggers"` | Queue carrying self-perpetuating scheduled cron-trigger messages. |
| `SubscriptionPrefix` | `string` | `"flow-"` | Prefix for per-flow subscription names — the subscription becomes `flow-{flowId}`. At most 14 characters: Azure allows 50 for the name of a subscription, and the flow id takes 36. |
| `MaxConcurrentCallsPerSubscription` | `int` | `32` (8 before 2.4) | Steps of one flow that a host runs at the same time. See [Service Bus concurrency](production-checklist.md#service-bus-concurrency). |
| `AutoCreateTopology` | `bool` | `true` | Create topic / queue / subscriptions at startup via `ServiceBusAdministrationClient`. Requires Manage rights. |
| `DuplicateDetectionWindow` | `TimeSpan` | 10 minutes | Duplicate-detection history window of the topic and cron queue. Only used when the runtime creates them: a topic or queue that exists is not changed. On the step topic every dispatch carries a unique `MessageId` (`{runId}:{stepKey}:{nonce}`), so the window only absorbs the SDK re-sending one message after a transient failure; on the cron queue the id is deterministic per fire time and chain (`{flowId}:{triggerKey}:{fireAt}:{chainEpoch}`), so it also collapses the same firing of the same schedule scheduled by several replicas, while a replacement schedule's first tick at the same instant is kept. |
| `MaxDeliveryCount` | `int` | `10` | Deliveries of one message before the broker dead-letters it. Set on the subscriptions and the cron queue when the runtime creates them; existing ones are not changed, so give the option the value that yours have. When a message cannot be handled because the store or the broker is unavailable, the runtime schedules a copy after the third delivery and completes the original: 15 seconds later at first, then less often, up to every 5 minutes for about two hours. Only then is it left to be dead-lettered. |

For local development, the included Aspire AppHost wires the official Microsoft Service Bus
emulator via `AddAzureServiceBus("servicebus").RunAsEmulator()` — see
[`FlowOrchestrator.AppHost/Program.cs`](https://github.com/hoangsnowy/FlowOrchestrator/blob/main/FlowOrchestrator.AppHost/Program.cs)
for the wiring; run `dotnet run --project ./FlowOrchestrator.AppHost` and the
`flow-servicebus` instance comes up on port 5104.

If you declare the topology yourself (`AutoCreateTopology = false`, IaC or the emulator), **give every
`flow-{flowId}` subscription a filter on the `FlowId` application property**. A subscription without a
rule receives every flow's steps: each step still executes once, because the engine's claim guard rejects
the extra deliveries, but one step then costs one delivery per registered flow. The AppHost declares a
correlation filter per subscription; `AutoCreateTopology = true` creates the equivalent SQL filter.

Create the topic and the cron queue with duplicate detection as well, as the runtime does. When several hosts schedule
the same cron tick, or a host stops between two sends, the broker then keeps one message. It can only be switched on when
a queue is created. Without it there can be one tick for each host at the same instant. They still start one run, unless
you have set `IdempotencyHeaderName` to an empty text.

---

## FlowSchedulerOptions

```csharp
options.Scheduler.PersistOverrides = true;
```

| Property | Type | Default | Description |
|---|---|---|---|
| `PersistOverrides` | `bool` | `true` | Whether a host applies what is stored about a schedule: that it is paused, and a cron expression that overrides the manifest. When `true`, both survive a restart. When `false`, they last until the host restarts. |

An override wins over the manifest until you remove it. To remove it, set the cron expression of the manifest:
`PUT /flows/api/schedules/{jobId}/cron` with `{ "cronExpression": "…" }`. Pausing a schedule stores no override.

With `PersistOverrides = false`:

- **A paused schedule starts again when the host restarts**, or when its flow is disabled and enabled again, on the cron expression of the manifest.
- The rows are written to `FlowScheduleStates` all the same. When you set the option to `true` later, they apply again.
- On the Service Bus runtime a host does not see that a schedule was paused on another host, and starts it again when it is
  given a new cron expression there. Hosts do not look once a minute for schedules whose message was lost.

Keep it `true` when more than one host runs. With in-memory storage nothing survives a restart, whatever the option says.

---

## FlowRunControlOptions

```csharp
options.RunControl.DefaultRunTimeout = TimeSpan.FromMinutes(10);
options.RunControl.IdempotencyHeaderName = "Idempotency-Key";
options.RunControl.StepLeaseDuration = TimeSpan.FromSeconds(60);   // the default
```

> [!IMPORTANT]
> **A run timeout does not interrupt a step.** When the deadline has passed, no further step starts, and the run ends as
> `TimedOut` once nothing is at work any more. A step that is running goes on until its handler returns, and a step
> that waits in the queue of the runtime keeps the run open until it is delivered. A handler that never returns keeps its
> run `Running` for ever. Give every call in a handler a timeout of its own.

| Property | Type | Default | Description |
|---|---|---|---|
| `DefaultRunTimeout` | `TimeSpan?` | `null` | Time limit for every run, from its trigger on. Override it per run with `runTimeoutSeconds` in the trigger payload. `null`, or `TimeSpan.MaxValue`, means no limit. |
| `TimeoutEnforcementInterval` | `TimeSpan?` | 30 seconds | How often a sweep ends the runs that are past their deadline and have nothing at work: all steps are over, or they wait for a signal, the next poll or the iterations of a loop. `null` or a non-positive value turns the sweep off; such a run then ends when its next step is delivered. |
| `StepLeaseDuration` | `TimeSpan?` | 60 seconds | How long a host keeps a step without renewing its claim. It renews the claim while the handler runs, so a handler may take as long as it needs. When the host dies, or cannot reach the database for this long, another host takes the step over and [runs it again](production-checklist.md#how-often-a-step-runs). Keep it at least three times as long as the slowest answer of your database. `null` or a non-positive value turns leases off: a claim then never expires, as in 1.x. |
| `StepLeaseRenewInterval` | `TimeSpan` | 20 seconds | How often a process renews the leases of the steps it is executing; capped at a third of `StepLeaseDuration`. |
| `OrphanedClaimTimeout` | `TimeSpan?` | 60 seconds | A host can die after it has taken a step and before it has recorded the start. The step is then taken, and nobody works on it. After this time such a claim is released: when a host starts, and for a cancelled or timed-out run by the timeout sweep. This also works without leases. `null` turns it off. |
| `UnsentDispatchTimeout` | `TimeSpan?` | 60 seconds | Age past which a dispatch-ledger row with no runtime job id (the send never returned) is re-delivered by `FlowUnsentDispatchRecoveryHostedService`. `null` turns it off. An operator's retry that the queue cannot take is sent by the same sweep; with it turned off, the step goes back to `Failed` and the retry throws. It also wakes a `WaitForSignal` step whose signal was stored but whose resume nudge was lost (2.2). |
| `IdempotencyHeaderName` | `string` | `"Idempotency-Key"` | Header name checked on trigger requests. If present, the value is used as a deduplication key — a second trigger with the same key returns the existing run instead of creating a new one. A key lives as long as its run: retention deletes both. With a blank name there are no keys, also not the ones that the Hangfire and Service Bus runtimes use to start one run for each cron tick. |
| `IdempotencyReservationTimeout` | `TimeSpan` | 30 seconds | How old a key registration must be before a retry may take it over when its run never started work (no dispatched and no recorded step) — the trigger that registered it died before creating the run. A request with the key of a younger registration fails, unless the run was closed: then it starts a new one at once. A request for a run that has started is a duplicate. Must be positive; setting zero or less throws `ArgumentOutOfRangeException`. |

---

## FlowObservabilityOptions

```csharp
options.Observability.EnableOpenTelemetry = true;
```

| Property | Type | Default | Description |
|---|---|---|---|
| `EnableOpenTelemetry` | `bool` | `true` | Emit the spans and metrics of the engine. The `ActivitySource` and `Meter` are always registered by `AddFlowOrchestrator`. Use `AddFlowOrchestratorInstrumentation()` on your OTel pipeline to consume them. |

`false` does not switch off everything. These are emitted all the same:

- the spans `flow.step.poll`, `flow.runtime.execute`, `flow.webhook.receive` and `flow.signal.deliver`;
- the metrics `flow_cron_lag_ms`, `flow_signal_wait_ms` and the four `webhook_*` ones.

To export nothing at all, leave `AddFlowOrchestratorInstrumentation()` out of the pipeline.

`EnableEventPersistence` was removed in 2.0: run events are no longer persisted, and the dashboard's run
timeline is derived from step attempts with no option to set. See
[Migrating to 2.0](migrating-to-2.0.md).

---

## FlowRetentionOptions

```csharp
options.Retention.Enabled = true;
options.Retention.DataTtl = TimeSpan.FromDays(30);
options.Retention.SweepInterval = TimeSpan.FromHours(1);
```

| Property | Type | Default | Description |
|---|---|---|---|
| `Enabled` | `bool` | `false` | Start `FlowRetentionHostedService`. Disabled by default; opt in explicitly for production. |
| `DataTtl` | `TimeSpan` | 30 days | Runs that ended longer ago than this are deleted on each sweep. A run that is still `Running` is never deleted. |
| `SweepInterval` | `TimeSpan` | 1 hour | Interval between sweep passes. The first one runs when the host starts. |

Read [Retention](production-checklist.md#retention) before you turn it on for a database that is already large.

---

## FlowSignalOptions

```csharp
options.Signals.IndefiniteParkInterval = TimeSpan.FromHours(24);   // the default
```

| Property | Type | Default | Description |
|---|---|---|---|
| `IndefiniteParkInterval` | `TimeSpan` | 24 hours | How often a [`WaitForSignal`](wait-for-signal.md) step without `timeoutSeconds` looks for its signal by itself. A signal wakes the step at once; this is the safety net. At most 30 days. Zero or less means the default. |

---

## FlowServerOptions

```csharp
options.Servers.HeartbeatInterval = TimeSpan.FromSeconds(15);   // the default
```

Each host writes a heartbeat for the [Servers page](dashboard.md#servers) of the dashboard. A host that
[pins runs](manifest-pinning.md) also finds the hosts that do not honour pins this way.

| Property | Type | Default | Description |
|---|---|---|---|
| `Enabled` | `bool` | `true` | When `false`, this host writes no heartbeat and is not on the Servers page. |
| `HeartbeatInterval` | `TimeSpan` | 15 seconds | From 1 second to 10 minutes; other values throw `ArgumentOutOfRangeException`. |
| `MissedHeartbeatsBeforeStale` | `int` | `3` | From 2 to 100. After that many missed heartbeats the host is shown as stale: 45 seconds by default (`StaleAfter`, read-only). |
| `PurgeAfter` | `TimeSpan` | 1 hour | When the row of a silent host is deleted. Must be longer than `StaleAfter`, or `AddFlowOrchestrator()` throws. |
| `RuntimeName` | `string?` | set by `Use…()` | Name of the runtime on the Servers page. A [custom runtime](extending.md#custom-runtime) can set its own. |

---

## Manifest pinning

`options.UseManifestPinning(pin => pin.Pin<MyFlow>())` lets runs in flight finish on the steps they started with.
It takes two deploys. The options are in [Pinning Runs to Their Manifest](manifest-pinning.md#options).

---

## RunSearchIndexOptions

```csharp
options.UseRunSearchIndex(index => index.BackfillBatchSize = 200);
```

The same options are at `options.RunSearchIndex`; only `UseRunSearchIndex` turns the index on.

Experimental, and only for SQL Server (database compatibility level 130 or later). It keeps an index of the words in step
payloads, so that a deep run search does not read every payload. It costs one more commit for each run and each step; see
[the measurements](../benchmarks/run-search-2026-11-23.md). Payloads then match by the beginning of a word, not anywhere in the text.

| Property | Type | Default | Description |
|---|---|---|---|
| `Backfill` | `bool` | `true` | Index the runs that exist already, in the background. |
| `BackfillBatchSize` | `int` | `200` | Runs per batch. |
| `BackfillBatchDelay` | `TimeSpan` | 100 ms | Pause between two batches. |
| `OrphanSweepInterval` | `TimeSpan` | 24 hours | How often the words of deleted runs are removed. |
| `MaxTokensPerDocument` | `int` | `256` | Different words taken from one trigger payload or step output. |

---

## FlowDashboardOptions

```csharp
builder.Services.AddFlowDashboard(options =>
{
    options.Branding.Title = "My App Workflows";
    options.Branding.Subtitle = "Production";
    options.Branding.LogoUrl = "/logo.svg";
    options.BasicAuth.Username = "admin";
    options.BasicAuth.Password = "changeme";
});
```

Or via `appsettings.json`:

```json
{
  "FlowDashboard": {
    "Branding": {
      "Title": "My App Workflows",
      "Subtitle": "Production",
      "LogoUrl": "/logo.svg"
    },
    "BasicAuth": {
      "Username": "admin",
      "Password": "changeme"
    }
  }
}
```

| Property | Type | Default | Description |
|---|---|---|---|
| `Branding.Title` | `string` | `"FlowOrchestrator Dashboard"` | Displayed in the browser tab and navigation bar |
| `Branding.Subtitle` | `string` | `"Dashboard"` | Small label next to the title (environment, version, etc.) |
| `Branding.LogoUrl` | `string?` | — | URL of a custom logo image shown in the navbar |
| `BasicAuth.Username` | `string?` | — | Basic Auth username |
| `BasicAuth.Password` | `string?` | — | Basic Auth password |
| `BasicAuth.Realm` | `string` | `"FlowOrchestrator Dashboard"` | `WWW-Authenticate` realm returned in 401 responses |
| `Authorization` | `FlowDashboardAuthorizationOptions` | off | Sign-in through the ASP.NET Core authentication of the host (OpenID Connect), with viewer and operator roles. The settings are in [Securing the dashboard](dashboard-security.md#options). |
| `AllowAnonymousOperators` | `bool` | `false` | Whether callers may change something on a dashboard without any authentication, outside the `Development` environment. Only for a dashboard that something in front of it protects. |
| `TrustedOrigins` | `string[]?` | — | Further origins that may make state-changing calls. Only needed behind a proxy that rewrites `Host` and serves plain HTTP. See [Securing the dashboard](dashboard-security.md#hardening-notes). |
| `RunSearchWindow` | `TimeSpan` | 7 days | How far back a text search looks when the request has no `from`. Zero or less means the default. In `appsettings.json`: `"30.00:00:00"`. |
| `RunListTotalCountCap` | `int` | `10000` | The run list counts exactly up to this number, and shows `10,000+` above it. Zero or less counts every run on every page load. |
| `WebhookSecurity` | `WebhookSecurityOptions` | (Enforce) | Enterprise webhook hardening pipeline. Configure via `UseWebhookSecurity(b => …)` — see below. |

> [!NOTE]
> Basic Auth is on when **both** `BasicAuth.Username` and `BasicAuth.Password` are set. There is no separate `Enabled` flag.
>
> **Configure a login before you deploy.** With neither `BasicAuth` nor `Authorization`, everybody who can reach the URL can read the payloads of
> all runs. Outside the `Development` environment such a dashboard hides only values under a name that looks like a secret, and the texts of exceptions,
> and it is read-only: trigger, re-run, retry, cancel, signal, enable, disable and schedule changes answer `403`. In `Development` everybody may see and do
> everything.

### WebhookSecurityOptions

Checks of the webhook endpoint: HMAC signature, replay, rate limit, addresses and size of the body, and a delivery log. Since 2.0 the default is
`EnforcementMode = Enforce`: every gate a trigger declares rejects violating requests. A trigger that
declares none is only subject to what you set here for all triggers. `Off` (the 1.x default) restores the v1.24 behaviour explicitly.

```csharp
// Use the (IConfiguration, Action<FlowDashboardOptions>) overload so appsettings-bound
// Branding/BasicAuth are still applied — the delegate-only overload does NOT read
// configuration and therefore silently disables config-driven Basic Auth.
builder.Services.AddFlowDashboard(builder.Configuration, opts => opts.UseWebhookSecurity(sec =>
{
    sec.UseEnforcementMode(WebhookEnforcementMode.Enforce) // the default; Audit only records
       .UseMaxBodyBytes(1_048_576)
       .UseReplayProtection(toleranceSeconds: 300)
       .UseRateLimit(permitsPerSecond: 50, burstSize: 100, perIp: true)
       .UseForwardedHeaders(depth: 1)
       .AllowLegacySha1();   // GitHub legacy X-Hub-Signature opt-in
}));

// Storage backends (multi-replica) — replaces in-memory defaults:
builder.Services.AddFlowOrchestrator(options =>
{
    options.UseSqlServer(sqlConn);
    options.AddSqlServerWebhookHardening(sqlConn);
    options.UseHangfire();   // or another runtime
});
```

> [!NOTE]
> `UseReplayProtection` applies to every webhook trigger that does not set `webhookReplayToleranceSeconds` itself. A trigger
> without a signature scheme then needs a timestamp in the request, in Unix seconds: in the header you name, or in
> `X-Webhook-Timestamp`. A request without one is rejected. If only some publishers send a timestamp, set the tolerance on
> their triggers instead.

> [!WARNING]
> `AddFlowDashboard` has four overloads: `()`, `(IConfiguration, sectionName)`, `(Action<FlowDashboardOptions>)`, and `(IConfiguration, Action<FlowDashboardOptions>, sectionName)`. The delegate-only overload does **not** bind configuration: Basic Auth from `appsettings.json` is not applied then. Use the `(IConfiguration, Action<FlowDashboardOptions>)` overload whenever you need both bound settings and code-only configuration such as `UseWebhookSecurity`.

| Property | Type | Default | Description |
|---|---|---|---|
| `EnforcementMode` | `WebhookEnforcementMode` | `Enforce` (1.x: `Off`) | `Off` skips every gate. `Audit` runs the gates, writes the delivery log and the metrics, and accepts the request all the same (`200`): a forged delivery starts a run. `Enforce` rejects failing requests. |
| `AllowLegacySha1` | `bool` | `false` | Allow HMAC-SHA1 signatures (legacy GitHub `X-Hub-Signature`). Off by default. |
| `MaxBodyBytes` | `long` | `1_048_576` | Hard cap in every mode; oversized requests return 413 before JSON parsing. The manual trigger, the signal endpoint (since 2.4) and the other endpoints of the dashboard that take a body use it too. |
| `ReplayToleranceSeconds` | `int` | `0` | Maximum allowed clock skew, for every trigger that does not set its own. `0` disables replay protection. |
| `DefaultTimestampHeader` | `string?` | — | Global timestamp header default (e.g. `"X-Webhook-Timestamp"`). |
| `DefaultNonceHeader` | `string?` | — | Global nonce / delivery-id header default. |
| `RateLimit.PermitsPerSecond` | `double` | `0` | Sustained throughput of each webhook trigger, per host. `0` disables rate limiting. |
| `RateLimit.BurstSize` | `int?` | — | How many may come at once; defaults to `PermitsPerSecond`, rounded up. |
| `RateLimit.PerIp` | `bool` | `false` | Key the limiter on `flowId\|triggerKey\|clientIp` instead of `flowId\|triggerKey`. |
| `ForwardedHeaderDepth` | `int` | `0` | Number of trusted reverse proxies in front of the app; the client is the `X-Forwarded-For` entry that many positions from the right. `0` uses `RemoteIpAddress` directly. |
| `CustomSchemes`, `CustomSignatureStrategies` | dictionaries | empty | Signature schemes of your own. Fill them with `RegisterScheme(…)` and `AddCustomSignatureStrategy(…)` on the builder; see [Webhook hardening](webhook-hardening.md). |

**Manifest-level overrides** are documented in [Triggers — Enterprise hardening (v1.25)](triggers.md#enterprise-hardening-v125).

For the full per-publisher cookbook (GitHub, Stripe, Slack, Shopify, …)
see the dedicated [Webhook hardening](webhook-hardening.md) article.

---

## Complete Examples

### Hangfire Runtime (SQL Server)

```csharp
builder.Services.AddHangfire(c => c
    .SetDataCompatibilityLevel(CompatibilityLevel.Version_170)
    .UseSimpleAssemblyNameTypeSerializer()
    .UseRecommendedSerializerSettings()
    .UseSqlServerStorage(connectionString));

builder.Services.AddHangfireServer();

builder.Services.AddFlowOrchestrator(options =>
{
    options.UseSqlServer(connectionString);
    options.UseHangfire();

    // Scheduler
    options.Scheduler.PersistOverrides = true;

    // Run control
    options.RunControl.DefaultRunTimeout = TimeSpan.FromMinutes(10);
    options.RunControl.IdempotencyHeaderName = "Idempotency-Key";

    // Observability
    options.Observability.EnableOpenTelemetry = true;

    // Retention
    options.Retention.Enabled = true;
    options.Retention.DataTtl = TimeSpan.FromDays(30);
    options.Retention.SweepInterval = TimeSpan.FromHours(1);

    // Flows
    options.AddFlow<HelloWorldFlow>();
    options.AddFlow<OrderFulfillmentFlow>();
    options.AddFlow<OrderBatchFlow>();
});

// Step handlers
builder.Services.AddStepHandler<LogMessageHandler>("LogMessage");
builder.Services.AddStepHandler<QueryDatabaseHandler>("QueryDatabase");

// Dashboard
builder.Services.AddFlowDashboard(builder.Configuration);

var app = builder.Build();
app.UseHangfireDashboard("/hangfire");
app.MapFlowDashboard("/flows");
```

### InMemory Runtime (Dev / Testing — no Hangfire package required)

```csharp
builder.Services.AddFlowOrchestrator(options =>
{
    options.UseInMemory();
    options.UseInMemoryRuntime();    // Channel<T> dispatcher + PeriodicTimer cron

    options.RunControl.IdempotencyHeaderName = "Idempotency-Key";

    options.AddFlow<HelloWorldFlow>();
});

builder.Services.AddStepHandler<LogMessageHandler>("LogMessage");
builder.Services.AddFlowDashboard(builder.Configuration);

var app = builder.Build();
app.MapFlowDashboard("/flows");
```
