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
| `WebhookRejections` | Delivery log of the webhooks, accepted and refused. |

> [!WARNING]
> **`UseInMemory()` is not for production.** All run data is stored in-process and
> lost on restart. It is meant for development and tests only.

### SQL Server

- Use a **case-insensitive** collation, such as the default `SQL_Latin1_General_CP1_CI_AS`. All our tests run on it. A case-sensitive one is not tested; in such a
  database SQL Server also tells the names of tables and columns apart by case.
- The migrator creates the indexes. You can add your own, but do not drop or change those: some queries name the index that they use, and
  fail when it is not there.
- Enable point-in-time recovery (PITR), and read [Backup recipe](#backup-recipe): the queue has to be restored to the same moment.

### PostgreSQL

- Tune `max_connections` against the Hangfire worker count (see [§5 Hangfire worker tuning](#hangfire-worker-tuning) for the default) plus dashboard / API traffic.
- Leave autovacuum on. The dispatch ledger is hot under high throughput; bloat shows up as `EXPLAIN` plans falling off index scans.
- Back up with `pg_basebackup` and WAL archiving, or with the point-in-time recovery of your provider, and practise a restore. Logical replication
  is no backup: it copies a wrong `DELETE` as well, and leaves out the schema.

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

There are **two stores**, and they belong together: the tables above, and the queue of the runtime. The tables say which steps were sent, and the
queue has the messages of these steps.

- **Hangfire:** put its tables into the same database. They have a schema of their own there (`HangFire`, or `hangfire` on PostgreSQL). A full backup with the
  backups of the transaction log, or the WAL, then restores both to the same moment.
- **Service Bus:** messages cannot be restored to a point in time. After a restore of the database, the two are never from the same moment.
- **In-memory runtime:** its queue is lost whenever the host stops, and the host sends the waiting steps again when it starts. Back up the database only.

#### After a restore

When the database and the queue are not from the same moment, two things happen:

- **A step is recorded as sent, and its message is gone.** Nobody sends it again: recovery takes it for a queued one, and the sweep only looks for steps that
  were never sent. A queued step also counts as work in progress, so no timeout ends the run. It stays `Running`, and *Retry* only takes `Failed` steps.
- **A step runs again** that had run after the restore point, because its message is still there.

So do this:

1. Stop all hosts before the restore.
2. When it is done, take back the note "sent" from the steps of all runs that are not over:

   ```sql
   -- SQL Server, after a restore
   UPDATE d SET DispatchJobId = NULL
   FROM FlowStepDispatches AS d JOIN FlowRuns AS r ON r.Id = d.RunId
   WHERE r.Status = 'Running' AND d.DispatchJobId IS NOT NULL;
   ```

   ```sql
   -- PostgreSQL, after a restore
   UPDATE flow_step_dispatches AS d SET dispatch_job_id = NULL
   FROM flow_runs AS r
   WHERE r.id = d.run_id AND r.status = 'Running' AND d.dispatch_job_id IS NOT NULL;
   ```

3. Start the hosts. Within about a minute they send these steps again, and the runs go on where they were. A step that was still in the queue comes twice then; the second message does nothing, but a step that polls can be asked twice as often until it ends.
   This needs `RunControl.UnsentDispatchTimeout`, which is on by default.
4. Look at `GET /flows/api/runs/active` after a few minutes. If a run still does not go on, cancel it and re-run it. A re-run begins with the first step and has a new run id, so the systems that its handlers call see new requests.

---

## 2. Multi-Instance Deployment

FlowOrchestrator's core invariant — **Dispatch many, Execute once** — is what makes
horizontal scale safe.

- `IFlowRunStore.TryRecordDispatchAsync` is an idempotent INSERT into `FlowStepDispatches`. Multiple workers may try; only one row lands. Backed by `SqlFlowRunStore` ([source](https://github.com/hoangsnowy/FlowOrchestrator/blob/main/src/FlowOrchestrator.SqlServer/SqlFlowRunStore.cs)).
- `TryAcquireStepLeaseAsync` gives a step to one host at a time; the others leave it alone. The host holds the step under a **lease** of 60 s
  (`RunControl.StepLeaseDuration`), which it renews every 20 s for as long as the handler runs.
- **Cron triggers.** On Hangfire each schedule fires on one server (`IRecurringJobManager`). On Service Bus each tick is one scheduled message, and handling it
  sends the next one. When a tick is delivered again because its run could not be started, an idempotency key keeps it at one run. You need no other coordination.

### How often a step runs

**A step has one recorded outcome, but its handler can run more than once.** Two runs of it can also overlap for a while. This happens after a crash, when a host loses the
database and cannot renew its lease (the handler is not told, and goes on), and when the output cannot be saved. So give every system that a handler calls
a key that is the same each time: the run id and the step key (`RunId` + `step.Key`). A late attempt cannot change the recorded status, but it can still overwrite
the stored output.

- **After a crash** the lease expires, and another host takes the step over: when the runtime delivers it again, or when a sweep finds it. With the default lease that
  takes up to 90 s: the 60 s of the lease, and 30 s until the next sweep.
- **Which lease to set:** a shorter one recovers faster. Keep it at least three times as long as the slowest answer of your database. Otherwise a host that is only slow
  loses its steps to another one, and they run twice.
- **There is no automatic retry and no time limit for a single step**, on any runtime. A failed step stays `Failed` until somebody retries it, and a handler that does not
  return keeps its run open. Handle both in the handler; see [Errors and Retries](step-handlers.md#errors-and-retries).

> [!WARNING]
> **InMemory runtime + multi-instance is not supported.** The dispatcher is a `Channel<T>` inside one process — instance B has no way to observe a job that instance A enqueued. Always combine `UseInMemoryRuntime()` with a single instance. For multi-replica deployments use `UseHangfire()` (with shared Hangfire storage) or `UseAzureServiceBusRuntime()` (with shared SB namespace).

> [!IMPORTANT]
> **Disabled flows (v1.22+).** Toggling `IsEnabled = false` on a flow record (via dashboard
> or API) starts no run on ANY trigger path — manual, cron, webhook, re-trigger. Cron jobs are
> additionally pulled from the scheduler. In-flight runs are not
> cancelled; use the dashboard's Cancel run action for live work.
>
> `/trigger` and `/rerun` answer `409 Conflict` with `disabled: true` and no run id, and the engine logs EventId 1010
> `TriggerRejectedDisabledFlow`. Watch it to see how often somebody still triggers the flow. The webhook endpoint answers
> `403 Forbidden` with `{"error":"Flow is disabled."}` by itself. It logs EventId 4016, once a minute at the most, and counts these requests in
> `webhook_rejected_total` with the reason `flow_disabled`.
>
> On the Service Bus runtime, do not restart hosts while a disabled flow still has runs in flight: a host that starts then takes no
> steps of that flow. Let the runs end first, or enable the flow and restart the hosts.

### Azure Service Bus

- **Sign-in:** the runtime takes a connection string with a key. Microsoft Entra ID (a managed identity) is not supported.
- **Message size:** the inputs of a step and the trigger headers have to fit into one message: 256 KB on the Standard tier, more on Premium. A step that polls or waits for a
  signal carries the values of its inputs, not the expressions. Keep large data in a store of your own, and pass its address.
- **One namespace and one database.** Hosts in several regions are not tested.
- **Measure with your own load on a real namespace** before you choose this runtime for a high volume. The emulator cannot tell you: it stops every sender for about 13 s after
  about 1,000 operations ([#192](https://github.com/hoangsnowy/FlowOrchestrator/issues/192)).
- **What we measured** on a Standard namespace, from a machine outside of Azure, with 32 triggers in flight
  ([triggers](../benchmarks/service-bus-real-namespace-2026-12-26.md), [steps](../benchmarks/service-bus-concurrency-2026-12-26.md)): 104 triggers took 172–235 ms at the median and
  213–427 ms at the p95; 1,000 triggers took 201 ms and 772 ms. Three hosts ran 1,000 runs in 127 s. From a host in the region of the namespace: not measured.
- **Your own topology:** give every `flow-{flowId}` subscription a filter on the `FlowId` application property. Without one, each step costs one delivery per registered flow.
- **In a load test**, compare the p95 of `flow_step_dispatch_duration_ms{runtime="service_bus"}` with the p95 of your triggers. When the two are close, the time goes into sending.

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
  a `DbException` whose `IsTransient` is `true`, or whose `SqlState` is `25006` or `55000`, or whose inner exception is a `TimeoutException`, `SocketException`, `IOException` or `Win32Exception`.
- **A trigger whose run cannot be recorded fails** (since 2.3), and no step has run. The dashboard and the webhook endpoint answer `503` with `Retry-After` in an outage; the caller has to
  send the request again. A run that was recorded before the trigger failed is closed as `Failed` (since 2.3.2), unless another host has started meanwhile and begun it: then it goes on, and with an idempotency key the repeated request is a duplicate of it. The engine tries to close it up to four times, with two seconds of waiting in all, and each call can take as long as the database driver needs to give up. A run that is still open after that can be run later, at the latest by the next host that starts. Hangfire and Service Bus deliver a scheduled trigger again by themselves. The in-memory runtime does not: that tick is lost, and the next one comes on time.
- **Hangfire** retries a failed job by itself. Jobs it gives up on because its own storage was unavailable are put back on
  their queue (Warning 3162).
- **Service Bus** delivers a message again after a delay, for about two hours (Warnings 3158 and 3170). Alert on the
  dead-letter queues of the step subscriptions and of the cron queue: a message that ends there [needs a person](#7-limits-and-open-questions).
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

1. Stop the callers of the webhooks, or hold their requests at the gateway. A webhook cannot be paused.
2. Pause every cron trigger (dashboard → trigger pause toggle).
3. Wait for `GET /flows/api/runs/active` to drain to `[]`. Runs that wait for a signal do not end by themselves: [pin](manifest-pinning.md) such flows a deploy ahead,
   and do not wait for them.
4. Cut over traffic to the new version.
5. Resume the cron triggers, and let the webhooks through.

The new hosts read from the database that the schedules are paused. That needs `Scheduler.PersistOverrides = true`, the default.
Resuming uses the cron expression of the new version, unless you have set an override. For schedules that were paused with 2.3
or older, read [the note on the drain procedure](versioning.md#caution-changes--decide-whether-in-flight-runs-should-see-them).

Runs that were still in flight go on without your help. Hangfire or Service Bus delivers their queued steps to the new hosts. A step that was running on a host that you stopped hard
is taken over once its lease has expired. When a host starts, `FlowRunRecoveryHostedService` sends the steps that were due and had never been sent; it does not send a queued step again.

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

### Who changed what

Each call that changes something through the dashboard or its API is logged: trigger, re-run, retry, cancel, signal, enable, disable and schedule changes. The line has EventId 4111, the level
information and the category `FlowOrchestrator.Dashboard.Audit`, and says who it was, how they signed in, the method, the path, and the status of the answer, or `failed` when the call ended with an error or `503`; look then whether the change was made. The body is left out.

- **Nothing of this is in the database.** Send the category to a store that keeps it for as long as you need an audit trail, and check that your log settings let `Information` through.
- With Basic Auth everybody has the same name. Only [identity sign-in](dashboard-security.md) tells people apart.
- A call that was refused because the caller may not change anything is not in it. A refused signal is, and also has EventId 4108.
- Not covered: the dashboard of Hangfire, runs that your own code starts, and changes in the database. Webhook deliveries have a [log of their own](webhook-hardening.md).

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
- **Conditions that cannot be evaluated.** EventId 2005 (Error): the `When` clause of a step has an error, and the step is skipped. The run can end `Succeeded` without it. EventId 5037 (Warning, when a host starts) names clauses with a mistake that can be seen without a payload.
- **Stuck runs.** `count(active_runs WHERE status='Running' AND age > 1h) > 0` — usually a handler that does not return, or a step that waits for a signal nobody sends. `DefaultRunTimeout` [does not interrupt a handler](configuration.md#flowruncontroloptions). Leave out flows that take that long on purpose.
- **Failed-run rate.** `rate(flow_runs_completed{status=~"Failed|TimedOut"}[5m]) > 1` — tune to your volume. The status begins with a capital letter, and the Prometheus exporter adds `_total` to the name. Without metrics, count EventId 1001 with level Warning, and 2002 (Error) for each failed step.
- **Cron lag.** `now() - last_recurring_fire > 2 × schedule_interval` — Hangfire server unhealthy or paused inadvertently.
- **Queue depth.** Hangfire's own `enqueued` counter; FlowOrchestrator inherits it.
- **Pinned runs that cannot go on.** EventId 3043 (Error): a step of a [pinned run](manifest-pinning.md) has had no handler or no manifest version for 15 minutes. It waits for a deploy or for an operator. EventId 1022 (Error): a host ignores pins.
- **Crashed workers.** EventId 5050 (a step whose lease expired was redelivered) and 3030 (a delivery took over an expired lease) mean an instance died or lost its database while running steps. A few around a deploy or a node loss are expected; a steady rate is not. EventId 3031 (an attempt lost its lease) means an instance was alive but could not renew for longer than `StepLeaseDuration` — a database or network stall.

### Health-check endpoint

Wire up the bundled health check so the load balancer can drop traffic when storage is unreachable. **Use it for readiness, not for liveness:** when the database is away, all hosts fail it. A
liveness probe would then restart them all, which does not bring the database back and cuts off the steps that are running.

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

For a liveness probe, map an endpoint that runs no check. It answers as long as the process does:

```csharp
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

app.MapHealthChecks("/alive", new HealthCheckOptions { Predicate = _ => false });
```

---

## 4. Secrets and Credentials

- **Connection strings.** Never in source. Use environment variables, `appsettings.{Environment}.json` outside of `main`, or a managed secret store.
- **Webhook keys.** A webhook trigger has its key in its inputs: `webhookHmacKey` for a signature, or `webhookSecret`. Supply it from a secret store. To change it, deploy the new value; the endpoint uses it as soon as the host has started, and nothing has to be paused. With `webhookHmacKeyPrevious` the old key is accepted as well until every publisher has the new one; EventId 4010 says when it is still used.
- **The database holds these keys.** At each start a host writes the whole manifest of every flow into `FlowDefinitions.ManifestJson` as plain text, the keys included, and operators see it on the page of the flow. Protect the database and its backups like a secret store.
- **Payloads are not encrypted either.** Turn on the encryption of the database (TDE on SQL Server) or of the disk.
- **New webhooks:** set `webhookSignatureScheme` and `webhookHmacKey` when the sender signs its requests, and `webhookSecret` when it does not. Stay on `Enforce`, the default. A key that nothing checks stops the host from starting. EventId 4018 (Warning, when a host starts, not in `Off`) names each webhook that anybody can call; set its `webhookSignatureScheme` to `None` when that is meant.
- **Existing webhooks whose senders you do not know:** follow the [recommended rollout](webhook-hardening.md#recommended-rollout), which begins with `Audit`. While you are on `Audit`, a forged delivery is recorded and still starts a run. So do not stay there longer than you need.
- **Addresses of the senders.** `webhookIpAllowList` takes CIDR (`10.0.0.0/8`), ranges (`10.0.0.10-10.0.0.42`), wildcards (`10.0.*.*`) and single addresses. There are presets for `github`, `stripe`, `shopify`, `atlassian` and `bitbucket`; compare them with the current list of the publisher first. An address list does not replace the signature. Behind reverse proxies, set `WebhookSecurityOptions.ForwardedHeaderDepth` to their exact number.
- **Several hosts:** keep the seen deliveries in the database (`AddSqlServerWebhookHardening` or `AddPostgreSqlWebhookHardening`). In memory, each host only knows its own, so a repeated delivery gets through on another one. The rate limit counts for each host in any case. All publishers and inputs are in [Webhook hardening](webhook-hardening.md).
- **Configure a login for the dashboard before you deploy.** Without one, everybody who can reach its URL can read the payloads of all runs. Only values under a name that looks like a secret, and the texts of exceptions, are hidden. They cannot change anything outside `Development` (EventId 4103, Error), unless you set `FlowDashboard:AllowAnonymousOperators` (EventId 4104, Error); do that only when something in front of the dashboard controls the access.
- **Which login:** `FlowDashboard:Authorization` (OpenID Connect, for example Keycloak) gives people single sign-on and the roles viewer and operator. Basic Auth is one shared account that may do everything. It is fine for scripts and for an internal tool behind a VPN, but not for people who sign in from the internet. Both can be on side by side. EventIds 4100 and 4101 warn when Basic Auth is the only login outside `Development`, or has a weak password. See [Securing the dashboard](dashboard-security.md).
- **Personal data in payloads.** Payloads are stored as they are, and the dashboard shows them. If you can, leave personal data out before the step boundary and pass a reference instead. **No function deletes one run or the data of one person:** retention deletes by age only. When you have to find or delete such data, look in all of these places:
  - `FlowRuns.TriggerDataJson` and `FlowOutputs`: trigger payload, and in `FlowOutputs` also trigger headers and the inputs and outputs of the steps;
  - `FlowSteps` and `FlowStepAttempts`: inputs, outputs and error messages, once for each attempt, and the values that a `When` clause has compared (`EvaluationTraceJson`);
  - `FlowRunControls` and `FlowIdempotencyKeys`: the idempotency key of the caller, and the reason that somebody gave for a cancel (`CancelReason`);
  - `FlowSignalWaiters.PayloadJson`: payloads of signals;
  - `FlowStepParks`: inputs of steps that wait for a deploy, and the user of the run (`PrincipalId`);
  - `WebhookRejections`: address of the caller (`RemoteIp`) and headers of accepted and refused deliveries, and the first 4,096 bytes of the body of a refused one;
  - `FlowRunSearchTokens`: words from payloads, when you use [`UseRunSearchIndex()`](configuration.md#runsearchindexoptions);
  - the job storage of Hangfire (step inputs), or the messages on Service Bus (step inputs and trigger headers);
  - **the log**: error texts of handlers (EventId 2002), and names of users (4107, 4108, 4111).

---

## 5. Capacity Planning

### Storage cost per run

A single run typically writes:

- 1 row in `FlowRuns` and 1 in `FlowRunControls`
- *N* rows in `FlowSteps` (one per step)
- 2 × *N* + 2 rows in `FlowOutputs` (the inputs and the output of each step, the trigger payload and the trigger headers)
- *N* rows in `FlowStepDispatches` (one per dispatched step — the idempotent dispatch ledger)
- *N* rows in `FlowStepClaims` (one per executed step; deliberately **not** released when the step is over, because the row keeps a late message from running the step again)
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

The migrator runs on every startup and applies pending DDL idempotently. Read the [changelog](https://github.com/hoangsnowy/FlowOrchestrator/blob/main/CHANGELOG.md) of every version in between
first: it says what to check before you upgrade.

Hosts of the old and the new release are made to run side by side during a rolling deploy: the schema only gets additions, and a release reads the messages of the earlier ones. This is what was tested:

- **Two versions of your flows on the same release of the library**, with runs in flight: the stress harness (`deploy-mid-run`) replaces one host after the other, and also starts the new hosts
  before it stops the old ones.
- **Writes of 2.1 while a host of 2.2 migrates the database**, on SQL Server and PostgreSQL.
- **Not tested: complete hosts of two releases side by side.** Try your upgrade on a test system with runs in flight. A bug that a release fixes can also still happen while old hosts run; the
  changelog says so where we know of it.

To go back to an earlier 2.x, see the [release policy](support-policy.md#going-back-to-an-earlier-2x).

### Across major versions (1.x → 2.x)

Follow [Migrating to 2.0](migrating-to-2.0.md). Run it in a non-production environment first and verify with a smoke run
(see below). The upgrade from 1.34 to 2.0 and the way back are rehearsed on a database with runs in flight (`tests/upgrade`): the old version is stopped before the new one starts.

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

## 7. Limits and Open Questions

What FlowOrchestrator does not do, and what we have not tested. Check these points before you decide.

**How runs behave**

- **No retry policy and no time limit for a step.** See [How often a step runs](#how-often-a-step-runs).
- **Runs of the same flow can overlap**, also those of a schedule whose run takes longer than its interval. There is no option against it, and the order of runs is not promised. When only one may work
  at a time, take a lock in the handler. An idempotency key only stops a second run for the same request.

**Who may do what, and with which data**

- **No access per flow or per team.** The roles viewer and operator hold for all flows. Only a [signal](wait-for-signal.md#who-may-deliver-a-signal) can be restricted to roles.
- **One application for each set of tables.** The names of the tables are fixed. Applications that share them see each other's flows and runs on the dashboard, and that is not tested. Give each application a
  database of its own; on PostgreSQL a schema of its own is enough (`Search Path` in the connection string). Do not share a Hangfire storage or the topic and queue on Service Bus either.
- **No encryption** of keys and payloads, and **no deletion** of a single run or of the data of a person. See [Secrets and Credentials](#4-secrets-and-credentials).

**Sizes and versions**

- **Loops:** measured up to 2,000 iterations on SQL Server and PostgreSQL, and up to 10,000 on SQL Server with a `ConcurrencyLimit` of 16
  ([benchmark](../benchmarks/issue-302-foreach-low-water-mark-2026-12-19.md)), all with the in-memory runtime. The time per iteration did not grow with the loop; with 10,000 it was about 0.1 s.
- **Flows:** complete runs were measured with ten steps in a row, and the planner alone with 100 steps. Larger flows: not measured.
- **Payloads:** a request to the dashboard or to a webhook may have 1 MiB (`MaxBodyBytes`), and a message on the Standard tier of Service Bus 256 KB. The database has no limit of its own. We measured
  with outputs of 2,800 characters on average and up to 64,000. Each payload is stored three times, so pass a reference instead of large data.
- **Databases:** the tests run on SQL Server 2022 and PostgreSQL 18. Other versions, and Azure SQL Database: not tested. Only `UseRunSearchIndex()` asks for a compatibility level (130). The tests use the default of
  SQL Server 2022, which is 160.

**When something breaks**

- **The database is a single point of failure.** Without it no run starts and no step ends. Use its own high availability, for example an availability group or a standby with failover.
- **A dead-lettered message needs a person.** Look at its reason, and remove the cause. Then send it again from the dead-letter queue, for example with the Service Bus Explorer in the Azure portal: the run goes
  on. Or cancel the run and re-run it. For a message of the cron queue, start the run by hand; the schedule itself goes on. On Hangfire, look for jobs in the state *Failed* and requeue them in its dashboard.

---

> [!TIP]
> Running FlowOrchestrator in production? Tell us about your deployment in the
> [GitHub Discussions](https://github.com/hoangsnowy/FlowOrchestrator/discussions)
> — patterns and pain points feed directly into the roadmap.
