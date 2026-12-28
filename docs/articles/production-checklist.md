# Production Deployment Checklist

A pragmatic checklist for shipping FlowOrchestrator to production. Walk through every
section before go-live; bookmark this page for the first incident review.

For *changing* a flow once it is in production, see [Versioning Flows](versioning.md).

---

## 1. Storage and Persistence

FlowOrchestrator writes to eighteen tables. The auto-migrator
(`FlowOrchestratorSqlMigrator`) creates them idempotently on startup.

| Table | Holds |
|---|---|
| `FlowDefinitions` | One row per registered flow (id, name, version, manifest JSON). |
| `FlowRuns` | One row per `TriggerAsync` invocation (status, trigger data, timestamps). |
| `FlowSteps` | One row per step instance per run (status, inputs, output). |
| `FlowStepAttempts` | Per-attempt history for retried steps (attempt number, error, durations). |
| `FlowOutputs` | Step outputs keyed by `(RunId, StepKey)`. |
| `FlowStepDispatches` | Idempotent dispatch ledger — supports the *Dispatch many, Execute once* invariant. |
| `FlowStepClaims` | Exclusive execution claim per step (the "Execute once" half). |
| `FlowStepLeases` | Owner, fence and expiry of each claim taken under a lease, so a crashed worker's step is taken over (2.0). |
| `FlowRunControls` | Cancellation, idempotency key, run timeout. |
| `FlowIdempotencyKeys` | Idempotency dedupe at trigger time. |
| `FlowSignalWaiters` | Parked `WaitForSignal` steps. |
| `FlowScheduleStates` | Recurring-trigger sync state. |
| `FlowLoopProgress` | How far each `ForEach` has got, so that long loops stay fast (2.0.1). |
| `FlowServers` | One row per running host, for the dashboard's Servers page (2.0). |
| `FlowManifestVersions` | The steps of each version that runs were [pinned](manifest-pinning.md) to (2.2). |
| `FlowStepParks` | Steps of pinned runs that the current deployment cannot run (2.2). Normally empty. |
| `WebhookReplayNonces` | Seen webhook timestamp/nonce pairs for replay protection (TTL-expired). |
| `WebhookRejections` | Webhook hardening DLQ + recent-deliveries log (rejected and accepted). |

> [!WARNING]
> **`UseInMemory()` is not for production.** All run data is stored in-process and
> lost on restart. The runtime is supported only for development and tests; the
> manifest's [Getting Started](getting-started.md#in-memory-dev--testing) page
> already calls this out, but it bears repeating here.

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
> **InMemory runtime + multi-instance is not supported.** The dispatcher is a `Channel<T>` inside one process — instance B has no way to observe a job that instance A enqueued. Always combine `UseInMemoryRuntime()` with a single instance. For multi-replica deployments use `UseHangfire()` (with shared Hangfire storage) or `UseAzureServiceBusRuntime()` (with shared SB namespace). Benchmark the Service Bus runtime against your own ingress rate before choosing it for a high-volume workload — the local emulator cannot tell you: it throttles after about 1,000 operations and stalls every sender for about 13 s (issue 192), and no measurement against a real namespace exists yet. If you provision the topology yourself, give every `flow-{flowId}` subscription a filter on the `FlowId` application property; without one, each step costs one delivery per registered flow. Watch `flow_step_dispatch_duration_ms{runtime="service_bus"}` while you load-test: a p95 close to your trigger-latency p95 puts the tail on the send, a small one puts it elsewhere.

> [!IMPORTANT]
> **Disabled flows (v1.22+).** Toggling `IsEnabled = false` on a flow record (via dashboard
> or API) starts no run on ANY trigger path — manual, cron, webhook, re-trigger. Cron jobs are
> additionally pulled from the scheduler. In-flight runs are not
> cancelled; use the dashboard's Cancel run action for live work. Watch EventId 1010
> `TriggerRejectedDisabledFlow` to track how often disabled-flow triggers are still being
> attempted (a webhook producer or external cron not yet aware of the disable).
>
> **The refusal is now visible over HTTP.** `/trigger` and `/rerun` answer `409 Conflict`, the
> webhook endpoint `403 Forbidden`, all with `disabled: true` and no run id. Previously every one of
> them answered `200 OK` carrying a run id that no run backed, so a caller had no way to tell a
> disabled flow from a started one. If you alert on non-2xx trigger responses, expect `409`s where
> you previously saw silent successes — that is the bug being fixed, not a new failure.

### Shutdown timeout

On a graceful stop the Service Bus and in-process runtimes take no new step and wait for the ones that are running, for as
long as `HostOptions.ShutdownTimeout` allows (30 s by default). A step that takes longer is cut off, and another instance
runs it again once its lease expires. Set the timeout above the duration of your longest step, and give the orchestrator
more time than that before it kills the process (`terminationGracePeriodSeconds` in Kubernetes, also 30 s by default):

```csharp
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromMinutes(2));
```

The Service Bus runtime logs Warning 3156 for each flow that ran out of time.

### Store and broker outages

A database failover or a throttled queue does not need a restart afterwards:

- **Runs in progress continue** once the store is back. Most do within seconds. A step that was cut off mid-way waits for its
  lease to expire (60 s by default) and the next sweep, and a message that kept failing for its next delivery, so allow a few
  minutes before you look for stuck runs.
- **A step does not fail because the database is away** (since 2.3). When its input cannot be read or saved, its handler has not run yet: the step waits as `Pending` for the next delivery, or, when
  the runtime has given up, for the sweep of unsent dispatches (`UnsentDispatchTimeout`; keep it on). When the output cannot be saved, the step runs again once its lease has
  expired, as after a crash, so its handler runs twice. With leases turned off it is recorded `Failed`, and so is a step with a value that the database refuses. A custom store takes part when its calls end with
  a `DbException`.
- **A trigger whose run cannot be recorded fails** (since 2.3), and no step has run. The dashboard and the webhook endpoint answer `503` with `Retry-After` in an outage; the caller has to
  send the request again. Hangfire and Service Bus deliver a scheduled trigger again by themselves. The in-memory runtime does not: that tick is lost, and the next one comes on time.
- **Hangfire** retries a failed job by itself. Jobs it gives up on because its own storage was unavailable are put back on
  their queue (Warning 3162).
- **Service Bus** delivers a message again after a delay, for about two hours (Warnings 3158 and 3170). Alert on the
  dead-letter queues of the step subscriptions and of the cron queue: a message that ends there needs a person.
- **Scheduled runs** that were due during the outage start afterwards, once each. A cron that fires every minute starts all the
  runs it missed. If you do not want that, let the first step of the flow check how late it is.

### Runs that must not change when you deploy

Runs in flight follow the latest manifest. If a flow's runs live long enough to see a deploy and must finish on the steps they started with, [pin
it](manifest-pinning.md). Turning that on takes two deploys, so do it before you need it.

### Blue-green deployment

1. Pause every cron trigger (dashboard → trigger pause toggle).
2. Wait for `GET /flows/api/runs/active` to drain to `[]`.
3. Cut over traffic to the new version.
4. Resume cron triggers.

The dispatch ledger means an interrupted run will be re-driven by `FlowRunRecoveryHostedService` on the new instance — no manual replay step required. A step that was executing on an instance you stopped hard is taken over once its lease expires (see above).

---

## 3. Monitoring

### Logs

Every log line emitted by the engine includes the `RunId` and step key (when
applicable). Forward the following correlation fields if your aggregator strips
unknown ones:

- `RunId` (Guid)
- `FlowId` (Guid)
- `StepKey` (string)
- `Attempt` (int)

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

- **Stuck runs.** `count(active_runs WHERE status='Running' AND age > 1h) > 0` — usually a missing handler or external dependency timeout.
- **Failed-run rate.** `rate(flow_runs_completed{status="failed"}[5m]) > 1` — tune to your volume.
- **Cron lag.** `now() - last_recurring_fire > 2 × schedule_interval` — Hangfire server unhealthy or paused inadvertently.
- **Queue depth.** Hangfire's own `enqueued` counter; FlowOrchestrator inherits it.
- **Pinned runs that cannot go on.** EventId 3043 (Error): a step of a [pinned run](manifest-pinning.md) has had no handler or no manifest version for 15 minutes. It waits for a deploy or for an operator. EventId 1022 (Error): a host ignores pins.
- **Crashed workers.** EventId 5050 (a step whose lease expired was redelivered) and 3030 (a delivery took over an expired lease) mean an instance died or lost its database while running steps. A few around a deploy or a node loss are expected; a steady rate is not. EventId 3031 (an attempt lost its lease) means an instance was alive but could not renew for longer than `StepLeaseDuration` — a database or network stall.

### Health-check endpoint

Wire up the bundled health check so the load balancer can drop traffic when storage is unreachable:

```csharp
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
.AddFlowOrchestratorHealthChecks(timeout: TimeSpan.FromSeconds(2));
```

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

The response degrades to `503 Service Unavailable` with body `Unhealthy` when the
flow store throws or the probe budget elapses — point your load balancer at it.

---

## 4. Secrets and Credentials

- **Connection strings.** Never in source. Use environment variables, `appsettings.{Environment}.json` outside of `main`, or a managed secret store.
- **Webhook secrets.** Each webhook trigger carries a `webhookSecret` input. Rotate it like any shared secret; supply a new value in the manifest and pause-resume the trigger so the routing table refreshes.
- **Webhook hardening pipeline (v1.25).** Treat the dashboard webhook endpoint as a public attack surface. Recommended rollout:
  1. Set `WebhookSecurityOptions.EnforcementMode = Audit` for one release. The pipeline fires the IP allow/deny, rate-limit, HMAC signature and replay gates, logs `EventId 4001` / `4002` / `4003` / `4005` for failures, and writes the DLQ — but the endpoint still returns 200. Note the body-size cap is enforced ahead of the pipeline and returns 413 in every mode, including `Audit`. Use the dashboard "Webhooks" tab to confirm legitimate traffic still validates.
  2. Flip to `Enforce` once `webhook_rejected_total` is dominated by traffic you actually want to reject.
  3. Set `webhookHmacKey` **and** `webhookSignatureScheme` on every webhook trigger whose sender signs its requests, and `webhookSecret` on the others. A key that nothing checks stops the host from starting; `webhookHmacKeyPrevious` is your zero-downtime rotation slot. Successful matches against the previous key emit `EventId 4010` so you know when to revoke it.
  4. Lock down source IPs. The matcher accepts CIDR (`10.0.0.0/8`), inclusive ranges (`10.0.0.10-10.0.0.42`), wildcards (`10.0.*.*`), single addresses, and curated presets — mix-and-match in `webhookIpAllowList` (array OR comma-delimited string). Bundled presets: `github`, `stripe`, `shopify`, `twilio`, `square`, `atlassian` / `bitbucket`, `slack`, `mailgun`, `zoom`, plus `local` for RFC 1918 + loopback. Combine multiple presets via `webhookIpAllowListPresets` (plural). Set `WebhookSecurityOptions.ForwardedHeaderDepth` to your actual reverse-proxy depth — never higher.
  5. For multi-replica deployments, swap the in-memory replay/DLQ stores for SQL Server (`AddSqlServerWebhookHardening`) or PostgreSQL (`AddPostgreSqlWebhookHardening`). The in-memory stores are single-process and will let a replay through on the second replica.
  See [Webhook hardening](webhook-hardening.md) for the full per-publisher cookbook.
- **Dashboard sign-in.** Basic Auth is one shared account with no roles — fine for scripts and an internal-only surface behind a VPN, **insufficient for anything people sign in to from the internet**. Configure `FlowDashboard:Authorization` (OpenID Connect, e.g. Keycloak) so users get SSO, MFA and viewer / operator roles; Basic Auth can stay on alongside it for automation. See [Securing the dashboard](dashboard-security.md). The dashboard logs EventId `4100` / `4101` at startup when Basic Auth is the only protection outside Development or uses a weak password. With no authentication at all it is read-only outside Development (EventId `4103`, Error); `FlowDashboard:AllowAnonymousOperators: true` re-opens it to anonymous operators (EventId `4104`, Error) and should only be used behind another access control.
- **PII in step inputs/outputs.** Step inputs and outputs are persisted in `FlowSteps` and `FlowOutputs` and are visible in the dashboard's run detail view. **Treat them as logs.** If you need to ingest PII, redact before the step boundary and pass an opaque token instead.

---

## 5. Capacity Planning

### Storage cost per run

A single run typically writes:

- 1 row in `FlowRuns`
- *N* rows in `FlowSteps` (one per step)
- *N* rows in `FlowOutputs` (one per step that produced output)
- *N* rows in `FlowStepDispatches` (one per dispatched step — the idempotent dispatch ledger)
- *N* rows in `FlowStepClaims` (one per executed step; deliberately **not** released on terminal status, since the row is what makes execution exactly-once)
- *N* rows in `FlowStepLeases` (one per leased step; retired, not deleted, when the step ends, so its fence keeps rising; only live leases are in its filtered index)
- *M* rows in `FlowStepAttempts` (one per attempt — usually 1, more with retries)
- 1 row in `FlowSignalWaiters` per `WaitForSignal` step
- 1 row in `FlowIdempotencyKeys` per trigger carrying an idempotency key

For a 5-step flow with retries off, that is ~25 rows per run. At one million runs per month, expect tens of GB per year before retention.

> [!NOTE]
> `FlowStepDispatches` and `FlowSignalWaiters` were omitted from the sweep before the fix for
> [#188](https://github.com/hoangsnowy/FlowOrchestrator/issues/188) and grew without bound. If you
> have been running retention, rows belonging to already-purged runs are orphaned and the sweep
> cannot reach them — see the one-time cleanup in
> [Observability — Retention](observability.md#data-retention).

### Retention

Turn it on:

```csharp
options.Retention.Enabled = true;
options.Retention.DataTtl = TimeSpan.FromDays(30);
options.Retention.SweepInterval = TimeSpan.FromHours(1);
```

Pick `DataTtl` against your audit requirements, not your storage budget — storage is cheap and a forensics request always wants a longer window than you set.

### Hangfire worker tuning

The default `WorkerCount = Environment.ProcessorCount * 5` is fine for most
FlowOrchestrator workloads (steps are typically I/O-bound). Increase only if
metrics show queue depth growing while CPU stays low. For background-CPU-bound
steps, lower it to avoid thrashing.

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
  namespace. A step costs at least three (send, receive, complete), which makes about 330 steps per second. More needs the Premium tier.
- **Open receives.** Each of the 32 is a waiting receive, also for a flow that has nothing to do, and Azure documents
  [5,000 per topic](https://learn.microsoft.com/azure/service-bus-messaging/service-bus-quotas). In our test 30 flows on 10
  hosts (9,600) still got every message without an error, but nothing guarantees that.

[Measurements](../benchmarks/service-bus-concurrency-2026-12-26.md)

---

## 6. Upgrade Path

### Within a major version (1.x → 1.y)

`FlowOrchestratorSqlMigrator` runs on every startup and applies pending DDL idempotently. Releases note any table or column additions; rolling deploys are safe.

### Across major versions (1.x → 2.x)

A major bump may rename or split tables. The release notes include the migration
path; run it in a non-production environment first and verify with a smoke run
(see below).

### Owning DDL changes

`FlowOrchestratorSqlMigrator` is always registered by `UseSqlServer(connectionString)`
and runs automatically on startup — there is currently **no built-in opt-out**
(the overload takes only the connection string).

If your operations team must own DDL changes, you have two options:

1. **Point the app's connection string at a database where its principal lacks
   DDL rights.** The migrator's `CREATE TABLE … IF NOT EXISTS` statements become
   no-ops once the schema already exists; if the schema is missing, startup fails
   loudly rather than silently creating tables.
2. **Apply the schema yourself** (DDL published in each release / reproduced from
   `FlowOrchestratorSqlMigrator`) under your own deployment pipeline before the app
   starts, so every guarded `IF NOT EXISTS` block is already satisfied.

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
