# Production Deployment Checklist

A pragmatic checklist for shipping FlowOrchestrator to production. Walk through every
section before go-live; bookmark this page for the first incident review.

For *changing* a flow once it is in production, see [Versioning Flows](versioning.md).

---

## 1. Storage and Persistence

FlowOrchestrator writes to eighteen tables. The auto-migrator
(`FlowOrchestratorSqlMigrator`, on PostgreSQL `PostgreSqlFlowOrchestratorMigrator`) creates them idempotently on startup.
The PostgreSQL names are the same in snake_case, for example `flow_step_dispatches`; all of them are listed under
[Owning DDL changes](#owning-ddl-changes).

| Table | Holds |
|---|---|
| `FlowDefinitions` | One row per registered flow (id, name, version, manifest JSON). |
| `FlowRuns` | One row per `TriggerAsync` invocation (status, trigger data, timestamps). |
| `FlowSteps` | One row per step instance per run (status, inputs, output). |
| `FlowStepAttempts` | Per-attempt history for retried steps (attempt number, error, durations). |
| `FlowOutputs` | Step inputs and outputs, trigger payload and trigger headers, keyed by `(RunId, Key)`. |
| `FlowStepDispatches` | Idempotent dispatch ledger — supports the *Dispatch many, Execute once* invariant. |
| `FlowStepClaims` | Exclusive execution claim per step (the "Execute once" half). |
| `FlowStepLeases` | Owner, fence and expiry of each claim taken under a lease, so a crashed worker's step is taken over (2.0). |
| `FlowRunControls` | Cancellation, idempotency key, run timeout. |
| `FlowIdempotencyKeys` | Idempotency dedupe at trigger time. |
| `FlowSignalWaiters` | Parked `WaitForSignal` steps. |
| `FlowScheduleStates` | Cron overrides and paused schedules. |
| `FlowLoopProgress` | How far each `ForEach` has got, so that long loops stay fast (2.0.1). |
| `FlowServers` | One row per running host, for the dashboard's Servers page (2.0). |
| `FlowManifestVersions` | The steps of each version that runs were [pinned](manifest-pinning.md) to (2.2). |
| `FlowStepParks` | Steps of pinned runs that the current deployment cannot run (2.2). Normally empty. |
| `WebhookReplayNonces` | Seen webhook timestamp/nonce pairs for replay protection (TTL-expired). |
| `WebhookRejections` | Webhook hardening DLQ + recent-deliveries log (rejected and accepted). |

> [!WARNING]
> **`UseInMemory()` is not for production.** All run data is stored in-process and
> lost on restart. It is meant for development and tests only.

### SQL Server

- Use a **case-insensitive** collation (the default `SQL_Latin1_General_CP1_CI_AS` is fine). Step keys are matched as-is and a CS collation will surprise developers.
- Indexes are created by the auto-migrator. If you sharpen them, do it under a separate review — the engine relies on them for the dispatch-ledger fast path.
- Enable point-in-time recovery (PITR) — every table is part of the operational record and a 24 h gap is hard to reconstruct.

### PostgreSQL

- Tune `max_connections` against the Hangfire worker count (see [§5 Hangfire worker tuning](#hangfire-worker-tuning) for the default) plus dashboard / API traffic.
- Leave autovacuum on. The dispatch ledger is hot under high throughput; bloat shows up as `EXPLAIN` plans falling off index scans.
- Logical replication or `pg_basebackup` for backups — both work, just have a tested restore drill.

### Hangfire on PostgreSQL

Hangfire.PostgreSql (the community job storage for the Hangfire runtime) keeps its distributed locks as
rows in its `lock` table. Hangfire.SqlServer uses session-scoped `sp_getapplock` instead. A row survives
the process that wrote it, and only stops counting once it is older than `DistributedLockTimeout`. Hangfire
takes a job's `job:{id}:state-lock` for each state change. So when a replica is killed during one, a
surviving server re-fetches the job after `InvisibilityTimeout` and then waits on the orphaned lock.
**Crash recovery takes the longer of the two timeouts**, and each re-fetch in between parks another worker.
While the step waits, it has a dispatch-ledger row, no claim and no status row: it is delayed, not lost.

- Keep `DistributedLockTimeout` **at most** `InvisibilityTimeout`. The package defaults (30 min invisibility,
  10 min lock timeout) satisfy that. If you shorten `InvisibilityTimeout` to recover faster, shorten the lock
  timeout with it, or recovery stays at 10 min. `UseHangfire()` logs a warning at startup (EventId 3160) when
  the lock timeout is the longer one.
- Do not set the lock timeout below the longest time a lock is legitimately held. Once a lock is older than
  the timeout, another server takes it over. FlowOrchestrator's step jobs hold no Hangfire locks beyond
  Hangfire's own (state changes, the schedule poller, the recurring-job scheduler), which are held for
  milliseconds to seconds. A `[DisableConcurrentExecution]` job of your own holds its lock for the whole
  job.
- A replica killed while holding the schedule poller or recurring-job lock delays every scheduled step
  (`Pending` re-polls, delayed dispatches) or every cron trigger, cluster-wide, for up to
  `DistributedLockTimeout`.

```csharp
using Hangfire.PostgreSql;

builder.Services.AddHangfire(c => c.UsePostgreSqlStorage(
    o => o.UseNpgsqlConnection(pgConnStr),
    new PostgreSqlStorageOptions
    {
        InvisibilityTimeout = TimeSpan.FromMinutes(5),
        DistributedLockTimeout = TimeSpan.FromMinutes(1),   // <= InvisibilityTimeout
    }));
```

Orphaned lock rows can be listed with
`SELECT resource, acquired FROM hangfire.lock ORDER BY acquired;`. Use your own schema if you set
`SchemaName`. A `…:job:{id}:state-lock` row more than a few seconds old was almost certainly left by a
killed process, because state changes take milliseconds.

### Backup recipe

Full backup + transaction-log / WAL replay covers every table above. Step inputs and outputs are persisted in `FlowOutputs`, so restoring is restoring **state**, not just configuration.

---

## 2. Multi-Instance Deployment

FlowOrchestrator's core invariant — **Dispatch many, Execute once** — is what makes
horizontal scale safe.

- `IFlowRunStore.TryRecordDispatchAsync` is an idempotent INSERT into `FlowStepDispatches`. Multiple workers may try; only one row lands. Backed by `SqlFlowRunStore` ([source](https://github.com/hoangsnowy/FlowOrchestrator/blob/main/src/FlowOrchestrator.SqlServer/SqlFlowRunStore.cs)).
- `TryAcquireStepLeaseAsync` (the claim guard) ensures only one runtime instance executes a given step attempt; the others exit silently. The claim is a **lease** (`RunControl.StepLeaseDuration`, default 60 s) renewed by the instance running the step: if that instance is killed or loses its database, the lease expires and another instance takes the step over (the runtime's redelivery, or `FlowStepLeaseHostedService`'s sweep every half lease). A step interrupted by a crash therefore runs again — make handlers with external side effects idempotent. Recovery after a kill takes roughly the lease duration plus up to half of it; lower the lease to recover faster, but keep it at least three times your database's worst round trip, or a stalled-but-alive instance loses its step to another one (its late result is then rejected by the lease's fence).
- **Cron triggers** under the Hangfire runtime use `IRecurringJobManager`, which fires each schedule on exactly one server. The ServiceBus runtime fires cron via self-perpetuating scheduled messages on a queue — Service Bus's exactly-once-per-tick delivery handles cross-replica coordination without leader election. No extra coordination needed in either case.

> [!WARNING]
> **InMemory runtime + multi-instance is not supported.** The dispatcher is a `Channel<T>` inside one process — instance B has no way to observe a job that instance A enqueued. Always combine `UseInMemoryRuntime()` with a single instance. For multi-replica deployments use `UseHangfire()` (with shared Hangfire storage) or `UseAzureServiceBusRuntime()` (with shared SB namespace). Measure the Service Bus runtime with your own load on a real namespace before choosing it for a high-volume workload — the local emulator cannot tell you: it throttles after about 1,000 operations and stalls every sender for about 13 s (issue 192). On a Standard namespace, from a machine outside of Azure, a trigger took 172–235 ms at the median and 213–427 ms at the p95 with 32 in flight ([triggers](../benchmarks/service-bus-real-namespace-2026-12-26.md)), and three hosts ran 1,000 runs in 127 s ([steps](../benchmarks/service-bus-concurrency-2026-12-26.md)). From a host in the region of the namespace: not measured. If you provision the topology yourself, give every `flow-{flowId}` subscription a filter on the `FlowId` application property; without one, each step costs one delivery per registered flow. Watch `flow_step_dispatch_duration_ms{runtime="service_bus"}` while you load-test: a p95 close to your trigger-latency p95 puts the tail on the send, a small one puts it elsewhere.

> [!IMPORTANT]
> **Disabled flows (v1.22+).** Toggling `IsEnabled = false` on a flow record (via dashboard
> or API) starts no run on ANY trigger path — manual, cron, webhook, re-trigger. Cron jobs are
> additionally pulled from the scheduler. In-flight runs are not
> cancelled; use the dashboard's Cancel run action for live work.
>
> `/trigger` and `/rerun` answer `409 Conflict` with `disabled: true` and no run id, and the engine logs EventId 1010
> `TriggerRejectedDisabledFlow`. Watch it to see how often somebody still triggers the flow. The webhook endpoint answers
> `403 Forbidden` with `{"error":"Flow is disabled."}` by itself, so look for these requests in your access log.
>
> On the Service Bus runtime, do not restart hosts while a disabled flow still has runs in flight: a host that starts then takes no
> steps of that flow. Let the runs end first, or enable the flow and restart the hosts.

### Shutdown timeout

On a graceful stop the Service Bus and in-process runtimes take no new step and wait for the ones that are running, for as
long as `HostOptions.ShutdownTimeout` allows (30 s by default). A step that takes longer is cut off, and another instance
runs it again once its lease expires. Set the timeout above the duration of your longest step, and give the orchestrator
more time than that before it kills the process (`terminationGracePeriodSeconds` in Kubernetes, also 30 s by default):

```csharp
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromMinutes(2));
```

The Service Bus runtime logs Warning 3156 for each flow that ran out of time.

Hangfire has a limit of its own for the jobs that are running, 15 s by default. Raise it as well, in the call that you already
have (a second `AddHangfireServer` adds a second server):

```csharp
builder.Services.AddHangfireServer(o => o.ShutdownTimeout = TimeSpan.FromMinutes(2));
```

### Store and broker outages

A database failover or a throttled queue does not need a restart afterwards:

- **Runs in progress continue** once the store is back. Most do within seconds. A step that was cut off mid-way waits for its
  lease to expire (60 s by default) and the next sweep, and a message that kept failing for its next delivery, so allow a few
  minutes before you look for stuck runs.
- **A step does not fail because the database is away** (since 2.3). When its input cannot be read or saved, its handler has not run yet: the step waits as `Pending` for the next delivery, or, when
  the runtime has given up, for the sweep of unsent dispatches (`UnsentDispatchTimeout`; keep it on). When the output cannot be saved, the step runs again once its lease has
  expired, as after a crash, so its handler runs twice. With leases turned off it is recorded `Failed`, and so is a step with a value that the database refuses. A custom store takes part when its calls end with
  a `DbException` whose `IsTransient` is `true`, or whose inner exception is a `TimeoutException`, `SocketException`, `IOException` or `Win32Exception`.
- **A trigger whose run cannot be recorded fails** (since 2.3), and no step has run. The dashboard and the webhook endpoint answer `503` with `Retry-After` in an outage; the caller has to
  send the request again. A run that was recorded before the trigger failed is closed as `Failed` (since 2.4). The engine tries that for two seconds; a run that it cannot close by then is started by the next host that starts. Hangfire and Service Bus deliver a scheduled trigger again by themselves. The in-memory runtime does not: that tick is lost, and the next one comes on time.
- **Hangfire** retries a failed job by itself. Jobs it gives up on because its own storage was unavailable are put back on
  their queue (Warning 3162).
- **Service Bus** delivers a message again after a delay, for about two hours (Warnings 3158 and 3170). Alert on the
  dead-letter queues of the step subscriptions and of the cron queue: a message that ends there needs a person.
- **Scheduled runs that were due during the outage** depend on what was away:

  | What was away | Hangfire | Service Bus | In-memory |
  |---|---|---|---|
  | Only the database of FlowOrchestrator | One run for each tick, afterwards | One run for each tick, afterwards | None |
  | The storage of Hangfire (often the same database), or the Service Bus namespace | One run for all missed ticks together | One run for all missed ticks together | — |
  | All hosts | One run for all missed ticks together | One run for all missed ticks together | None |

  Let a scheduled flow work on what is due, for example on all open orders, and not on "the last minute". Then neither a missing
  run nor an extra one does harm.

### Runs that must not change when you deploy

Runs in flight follow the latest manifest. If a flow's runs live long enough to see a deploy and must finish on the steps they started with, [pin
it](manifest-pinning.md). Turning that on takes two deploys, so do it before you need it.

### Blue-green deployment

1. Pause every cron trigger (dashboard → trigger pause toggle).
2. Wait for `GET /flows/api/runs/active` to drain to `[]`.
3. Cut over traffic to the new version.
4. Resume cron triggers.

The new hosts read from the database that the schedules are paused. That needs `Scheduler.PersistOverrides = true`, the default.
Resuming uses the cron expression of the new version, unless you have set an override. For schedules that were paused with 2.3
or older, read [the note on the drain procedure](versioning.md#caution-changes--decide-whether-in-flight-runs-should-see-them).

The dispatch ledger means an interrupted run will be re-driven by `FlowRunRecoveryHostedService` on the new instance — no manual replay step required. A step that was executing on an instance you stopped hard is taken over once its lease expires (see above).

---

## 3. Monitoring

### Logs

Every log line that the engine or a step handler writes inside a run is in a logger scope with the `RunId`, and the step key
when there is one. Forward the following correlation fields if your aggregator strips unknown ones:

- `RunId` (Guid)
- `FlowId` (Guid) and `FlowName` (string)
- `TriggerKey` (string), while a run is started
- `StepKey` and `StepType` (string), while a step runs

The events of one step (2000, 2001, 2003, 3000) are logged as debug. The [list of event ids](observability.md#logger-scopes-and-eventids) says which ones are warnings and errors.

### OpenTelemetry traces and metrics

Enable via `options.Observability.EnableOpenTelemetry = true` and wire up via
`AddFlowOrchestratorInstrumentation()` — see [Observability](observability.md#opentelemetry).

| Span | Covers |
|---|---|
| `flow.trigger` | `TriggerAsync` from receipt to first step dispatch. |
| `flow.step` | One step end-to-end (expression resolution + handler). |
| `flow.step.poll` | One poll attempt of a `PollableStepHandler<T>`. |

| Metric | Type | Tags |
|---|---|---|
| `flow_runs_started` | counter | `flow_id`, `trigger_key` |
| `flow_runs_completed` | counter | `status` |
| `flow_step_duration_ms` | histogram (ms) | `flow_id`, `step_key`, `status` |
| `flow_step_poll_attempts` | counter | `flow_id`, `step_key` |
| `flow_step_dispatch_duration_ms` | histogram | `runtime`, `mode`, `outcome` |
| `flow_step_claim_lost` | counter | `flow_id`, `step_key` |
| `flow_step_parked` | counter | `flow_id`, `reason` |

The full instrument list lives in [Observability — What is emitted](observability.md#what-is-emitted).

### Suggested alerts

- **Missing step handlers.** EventId 5036 (Warning, when a host starts): the host has no handler for a step type of one of its flows. On a host that runs steps, each such step fails. Register the handler, then retry the steps.
- **Stuck runs.** `count(active_runs WHERE status='Running' AND age > 1h) > 0` — usually a handler that does not return, or a step that waits for a signal nobody sends. `DefaultRunTimeout` [does not interrupt a handler](configuration.md#flowruncontroloptions). Leave out flows that take that long on purpose.
- **Failed-run rate.** `rate(flow_runs_completed{status=~"Failed|TimedOut"}[5m]) > 1` — tune to your volume. The status begins with a capital letter, and the Prometheus exporter adds `_total` to the name. Without metrics, count EventId 1001 with level Warning, and 2002 (Error) for each failed step.
- **Cron lag.** `now() - last_recurring_fire > 2 × schedule_interval` — Hangfire server unhealthy or paused inadvertently.
- **Queue depth.** Hangfire's own `enqueued` counter; FlowOrchestrator inherits it.
- **Pinned runs that cannot go on.** EventId 3043 (Error): a step of a [pinned run](manifest-pinning.md) has had no handler or no manifest version for 15 minutes. It waits for a deploy or for an operator. EventId 1022 (Error): a host ignores pins.
- **Crashed workers.** EventId 5050 (a step whose lease expired was redelivered) and 3030 (a delivery took over an expired lease) mean an instance died or lost its database while running steps. A few around a deploy or a node loss are expected; a steady rate is not. EventId 3031 (an attempt lost its lease) means an instance was alive but could not renew for longer than `StepLeaseDuration` — a database or network stall.

### Health-check endpoint

Wire up the bundled health check so the load balancer can drop traffic when storage is unreachable:

```csharp
using FlowOrchestrator.Core.HealthChecks;

builder.Services
    .AddHealthChecks()
    .AddFlowOrchestratorHealthChecks();   // probes IFlowStore reachability

var app = builder.Build();
app.MapHealthChecks("/health");
```

The check resolves `IFlowStore` from DI on every probe, so SQL Server, PostgreSQL,
and in-memory all work without re-registration. The probe budget defaults to 5
seconds and is configurable:

```csharp
using FlowOrchestrator.Core.HealthChecks;

builder.Services
    .AddHealthChecks()
    .AddFlowOrchestratorHealthChecks(timeout: TimeSpan.FromSeconds(2));
```

A failed probe reports `Unhealthy`. Pass `failureStatus: HealthStatus.Degraded` for a host that can do useful work
without the flow store: ASP.NET Core answers `200` with the body `Degraded` then, and the load balancer keeps the host.

Verify it:

```bash
curl -f https://app.example.com/health
# Healthy
```

```http
GET /health HTTP/1.1

HTTP/1.1 200 OK
Content-Type: text/plain

Healthy
```

The response is `503 Service Unavailable` with body `Unhealthy` when the
flow store throws or the probe budget elapses — point your load balancer at it.

---

## 4. Secrets and Credentials

- **Connection strings.** Never in source. Use environment variables, `appsettings.{Environment}.json` outside of `main`, or a managed secret store.
- **Webhook secrets.** A webhook trigger has its key in its inputs: `webhookHmacKey` for a signature, or `webhookSecret`. Supply it from a secret store. To change it, deploy the new value; the endpoint uses it as soon as the host has started, and nothing has to be paused. With `webhookHmacKeyPrevious` the old key is accepted as well until every publisher has the new one.
- **Webhook hardening pipeline (v1.25).** Treat the dashboard webhook endpoint as a public attack surface. Recommended rollout:
  1. Set `WebhookSecurityOptions.EnforcementMode = Audit` for one release. The pipeline fires the IP allow/deny, rate-limit, HMAC signature and replay gates, logs `EventId 4001` / `4002` / `4003` / `4005` for failures, and writes the DLQ — but the endpoint still returns 200. Note the body-size cap is enforced ahead of the pipeline and returns 413 in every mode, including `Audit`. Use the dashboard "Webhooks" tab to confirm legitimate traffic still validates.
  2. Flip to `Enforce` once `webhook_rejected_total` is dominated by traffic you actually want to reject.
  3. Set `webhookHmacKey` **and** `webhookSignatureScheme` on every webhook trigger whose sender signs its requests, and `webhookSecret` on the others. A key that nothing checks stops the host from starting; `webhookHmacKeyPrevious` is your zero-downtime rotation slot. Successful matches against the previous key emit `EventId 4010` so you know when to revoke it.
  4. Lock down source IPs. The matcher accepts CIDR (`10.0.0.0/8`), inclusive ranges (`10.0.0.10-10.0.0.42`), wildcards (`10.0.*.*`), single addresses, and curated presets — mix-and-match in `webhookIpAllowList` (array OR comma-delimited string). Bundled presets: `github`, `stripe`, `shopify`, `twilio`, `square`, `atlassian` / `bitbucket`, `slack`, `mailgun`, `zoom`, plus `local` for RFC 1918 + loopback. Combine multiple presets via `webhookIpAllowListPresets` (plural). Set `WebhookSecurityOptions.ForwardedHeaderDepth` to your actual reverse-proxy depth — never higher.
  5. For multi-replica deployments, swap the in-memory replay/DLQ stores for SQL Server (`AddSqlServerWebhookHardening`) or PostgreSQL (`AddPostgreSqlWebhookHardening`). The in-memory stores are single-process and will let a replay through on the second replica.
  See [Webhook hardening](webhook-hardening.md) for the full per-publisher cookbook.
- **Dashboard sign-in.** Basic Auth is one shared account with no roles — fine for scripts and an internal-only surface behind a VPN, **insufficient for anything people sign in to from the internet**. Configure `FlowDashboard:Authorization` (OpenID Connect, e.g. Keycloak) so users get SSO, MFA and viewer / operator roles; Basic Auth can stay on alongside it for automation. See [Securing the dashboard](dashboard-security.md). The dashboard logs EventId `4100` / `4101` at startup when Basic Auth is the only protection outside Development or uses a weak password. With no authentication at all it is read-only outside Development (EventId `4103`, Error); `FlowDashboard:AllowAnonymousOperators: true` re-opens it to anonymous operators (EventId `4104`, Error) and should only be used behind another access control.
- **PII in payloads.** Payloads are stored as they are, and the run detail view of the dashboard shows them. **Treat them as logs.** If you need to ingest PII, redact before the step boundary and pass an opaque token instead. When you have to find or delete the data of a person, look in all of these places:
  - `FlowRuns.TriggerDataJson` and `FlowOutputs`: trigger payload, and in `FlowOutputs` also trigger headers and the inputs and outputs of the steps;
  - `FlowSteps` and `FlowStepAttempts`: inputs, outputs and error messages, once for each attempt;
  - `FlowSignalWaiters.PayloadJson`: payloads of signals;
  - `FlowStepParks.InputsJson`: inputs of steps that wait for a deploy;
  - `WebhookRejections`: headers of accepted and rejected deliveries, and the first 4,096 bytes of the body of a rejected one;
  - the job storage of Hangfire (step inputs), or the messages on Service Bus (step inputs and trigger headers).

---

## 5. Capacity Planning

### Storage cost per run

A single run typically writes:

- 1 row in `FlowRuns` and 1 in `FlowRunControls`
- *N* rows in `FlowSteps` (one per step)
- 2 × *N* + 2 rows in `FlowOutputs` (the inputs and the output of each step, the trigger payload and the trigger headers)
- *N* rows in `FlowStepDispatches` (one per dispatched step — the idempotent dispatch ledger)
- *N* rows in `FlowStepClaims` (one per executed step; deliberately **not** released on terminal status, since the row is what makes execution exactly-once)
- *N* rows in `FlowStepLeases` (one per leased step; retired, not deleted, when the step ends, so its fence keeps rising; only live leases are in its filtered index)
- *M* rows in `FlowStepAttempts` (one per attempt — usually 1, more with retries)
- 1 row in `FlowSignalWaiters` per `WaitForSignal` step
- 1 row in `FlowIdempotencyKeys` per trigger carrying an idempotency key; every scheduled run on Hangfire and Service Bus has one

For a 5-step flow without retries that is 39 rows per run, or 40 with an idempotency key. An iteration of a `ForEach` counts as steps of its own.

**The payloads decide the size, not the rows.** Each one is stored three times: in `FlowSteps`, `FlowStepAttempts` and `FlowOutputs`. In our
[benchmark data](../benchmarks/run-search-2026-11-23.md), with outputs of 2,800 characters on average, 2 million rows of `FlowSteps`
alone took 11.3 GB on SQL Server and 2.3 GB on PostgreSQL, which compresses them. At that rate, one million runs of a 5-step
flow per month make about 340 GB per year for `FlowSteps` on SQL Server, and two to three times that in all. This is
calculated, not measured: look at the size of your own tables after a week.

> [!NOTE]
> A database that was cleaned by a version from before the fix for
> [#188](https://github.com/hoangsnowy/FlowOrchestrator/issues/188) can have rows in `FlowStepDispatches` and
> `FlowSignalWaiters` that the sweep cannot reach — see the one-time cleanup in
> [Observability — Retention](observability.md#data-retention).

### Retention

Turn it on:

```csharp
options.Retention.Enabled = true;
options.Retention.DataTtl = TimeSpan.FromDays(30);
options.Retention.SweepInterval = TimeSpan.FromHours(1);
```

Pick `DataTtl` against your audit requirements first, and then check that the storage for it is acceptable.

#### A large backlog

A sweep deletes everything that is older than `DataTtl` in one transaction, and that has to fit into the command timeout of the
connection, 30 s by default. When you turn retention on for a database with a long history, the first sweep may take longer.
It is rolled back then, the host logs Warning 5005, and the next sweep fails the same way. How many runs fit into 30 s: not
measured, it depends on the payloads and the disk. There are two ways out:

**Lower `DataTtl` step by step.** Begin with a little less than the age of your oldest run, for example 330 days for a history of
a year. Lower it by some days or weeks with each deploy. A host sweeps when it starts, so each step deletes one slice.

**Or give one host more time.** Turn retention on there only, and put `Command Timeout` into its connection string:

```csharp
// One host, until the backlog is gone. The same keyword works for UsePostgreSql.
options.UseSqlServer(connectionString + ";Command Timeout=3600");
options.Retention.Enabled = true;
```

The timeout then applies to every query of that host, so take one without traffic of its own. Do it in a quiet hour: the delete is one
transaction, it can lock whole tables on SQL Server, and the transaction log has to hold all of it.

#### Webhook deliveries

`WebhookRejections` gets a row for each webhook delivery that is judged, also for the accepted ones, and nothing deletes them. Run this once a day,
for example as a SQL Agent or `pg_cron` job, with the number of days that you need. Repeat it until it deletes no more rows:

```sql
-- SQL Server
DELETE TOP (5000) FROM WebhookRejections WHERE ReceivedAt < DATEADD(DAY, -30, SYSDATETIMEOFFSET());
```

```sql
-- PostgreSQL
DELETE FROM webhook_rejections WHERE id IN (
    SELECT id FROM webhook_rejections WHERE received_at < now() - interval '30 days' ORDER BY received_at LIMIT 5000);
```

The table is only used after `AddSqlServerWebhookHardening` or `AddPostgreSqlWebhookHardening`. Without them the last 1,000 deliveries are kept in memory.

### Hangfire worker tuning

The default `WorkerCount` is `Environment.ProcessorCount * 5`, but never more than 20. Four cores already
reach that, so a larger host does not run more steps by itself. Increase it when metrics show queue depth
growing while CPU stays low (steps are typically I/O-bound), and count the connections: see
`max_connections` [above](#postgresql). For background-CPU-bound steps, lower it to avoid thrashing.

### Service Bus concurrency

`MaxConcurrentCallsPerSubscription` (32, and 8 before 2.4) is the number of steps **of one flow** that **one host** runs at
the same time. Five busy flows on three hosts can therefore run 480 steps at once.

**Lower it when the handlers**

- call something with a limit, such as an API with a rate limit. The limit has to hold for all hosts together.
  `ConcurrencyLimit` on a `ForEach` limits a single loop;
- use the CPU, or block a thread (`Thread.Sleep`, `.Result`). The leases of the running steps are renewed from the same
  thread pool. If it is exhausted for longer than `StepLeaseDuration`, another host takes the steps over and runs them again;
- hold large payloads in memory.

**Raise it when messages wait on a subscription while the hosts have little to do.** A step mostly waits for the broker and
the store, so a host gets more done the higher this number is, until one of these is at its limit:

- **The database.** 160 steps at once on one host ran without errors on the default connection pool of 100, on SQL Server
  and PostgreSQL. But the server has a limit for all hosts together: with a pool of 100 each, three hosts can open 300
  connections, and PostgreSQL allows 100 by default (`max_connections`). Set `Maximum Pool Size` so that the sum fits.
- **The namespace.** On the Standard tier Azure allows
  [1,000 credits per second](https://learn.microsoft.com/azure/service-bus-messaging/service-bus-throttling) for the whole
  namespace. A step costs at least three (send, receive, complete), which makes about 330 steps per second. That is calculated; the best runs we measured reached 270. More needs the Premium tier.
- **Open receives.** Each of the 32 is a waiting receive, also for a flow that has nothing to do, and Azure documents
  [5,000 per topic](https://learn.microsoft.com/azure/service-bus-messaging/service-bus-quotas). In our test 30 flows on 10
  hosts (9,600) still got every message without an error, but nothing guarantees that.

[Measurements](../benchmarks/service-bus-concurrency-2026-12-26.md)

---

## 6. Upgrade Path

### Within a major version (2.x → 2.y)

The migrator runs on every startup and applies pending DDL idempotently. Hosts of the old and the new version can run side by side during a
rolling deploy. Read the [changelog](https://github.com/hoangsnowy/FlowOrchestrator/blob/main/CHANGELOG.md) of every version in between first: it says what to check before you upgrade.

### Across major versions (1.x → 2.x)

Follow [Migrating to 2.0](migrating-to-2.0.md). Run it in a non-production environment first and verify with a smoke run
(see below).

### Owning DDL changes

Both migrators run whenever a host starts, and there is no option to turn them off. They read the catalog first and change nothing
when the schema is complete. So a host can run with an account that only reads and writes data, while somebody else creates and changes
the schema.

- **When a table or a column is missing**, such a host does not start.
- **When only a large index is missing** (`IX_FlowSteps_RunId_Open`, or one for the run search), it starts, logs Warning 7218, 7206 or 7213, and is slower.

There is no DDL file to download. This is how to get the schema and to keep it up to date.

**1. Create the schema with the account of the owner.** Start one host against an empty database, with a connection string that may create
tables. It creates everything. Leave it running until the large indexes are there: EventIds 7217 and 7205 on SQL Server, 7217 and 7212 on
PostgreSQL. An edition of SQL Server that cannot build indexes online builds them before the host has started, and logs nothing.
On PostgreSQL, 7212 only comes when the `pg_trgm` extension is available.

If your pipeline applies scripts, take them from this database: with `pg_dump --schema-only --no-owner`, or with *Generate Scripts* in
SQL Server Management Studio.

**2. Give the hosts an account of their own.** The tables have to be in the default schema of that account.

```sql
-- SQL Server, in the database of FlowOrchestrator. In Azure SQL: CREATE USER … FROM EXTERNAL PROVIDER for a managed identity.
CREATE USER flow_runtime FOR LOGIN flow_runtime;
GRANT SELECT, INSERT, UPDATE, DELETE ON SCHEMA::dbo TO flow_runtime;
```

```sql
-- PostgreSQL, as the owner of the tables
CREATE ROLE flow_runtime LOGIN PASSWORD '…';
GRANT USAGE ON SCHEMA public TO flow_runtime;
GRANT SELECT, INSERT, UPDATE, DELETE ON
    flow_definitions, flow_runs, flow_steps, flow_step_attempts, flow_outputs,
    flow_step_dispatches, flow_step_claims, flow_step_leases, flow_run_controls, flow_idempotency_keys,
    flow_signal_waiters, flow_schedule_states, flow_loop_progress, flow_servers,
    flow_manifest_versions, flow_step_parks, webhook_replay_nonces, webhook_rejections
    TO flow_runtime;
GRANT USAGE ON SEQUENCE webhook_rejections_id_seq TO flow_runtime;

-- Up to PostgreSQL 14 everybody may create tables in "public". Take that away, as the owner of the schema:
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
```

Hangfire has tables of its own. Its storage options have `PrepareSchemaIfNecessary` for the same purpose.

**3. Before an upgrade, apply what the new version adds**, and grant the rights on new tables. Either start one host of the new version with
the account of the owner, or run the statements yourself. Hosts of the old version are not disturbed by them. Since 2.0.0:

| Release | Adds |
|---|---|
| 2.0.1 | Table `FlowLoopProgress` / `flow_loop_progress` (below) |
| 2.2.0 | Tables `FlowManifestVersions` and `FlowStepParks`, columns of `FlowRuns`, `FlowServers` and `FlowStepDispatches` ([statements](manifest-pinning.md#storage)) |

No other release has changed the schema up to 2.4. [`UseRunSearchIndex()`](configuration.md#runsearchindexoptions) needs two more tables on SQL Server; start one host with the account of the owner after you turn it on.

```sql
-- SQL Server, 2.0.1
CREATE TABLE FlowLoopProgress (
    RunId UNIQUEIDENTIFIER NOT NULL, LoopStepKey NVARCHAR(256) NOT NULL, SettledPrefix INT NOT NULL DEFAULT 0,
    Epoch INT NOT NULL DEFAULT 0, BodySignature INT NOT NULL DEFAULT 0,
    CONSTRAINT PK_FlowLoopProgress PRIMARY KEY (RunId, LoopStepKey));
```

```sql
-- PostgreSQL, 2.0.1
CREATE TABLE flow_loop_progress (
    run_id UUID NOT NULL, loop_step_key VARCHAR(256) NOT NULL, settled_prefix INT NOT NULL DEFAULT 0,
    epoch INT NOT NULL DEFAULT 0, body_signature INT NOT NULL DEFAULT 0, PRIMARY KEY (run_id, loop_step_key));
```

### Smoke-run verification

After any deploy:

1. Trigger a manual run of a no-op flow (the simplest one in your manifest).
2. Assert the run reaches `Status = Succeeded` within the SLA you expect.
3. Hit `/health` and check the response is `Healthy`.

If any of those fail, roll back before letting business traffic resume.

---

> [!TIP]
> Running FlowOrchestrator in production? Tell us about your deployment in the
> [GitHub Discussions](https://github.com/hoangsnowy/FlowOrchestrator/discussions)
> — patterns and pain points feed directly into the roadmap.
