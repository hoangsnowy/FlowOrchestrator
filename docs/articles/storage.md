# Storage Backends

FlowOrchestrator's persistence layer is built on five core interfaces. The package you install provides an implementation; you can also swap in your own.

## Core Interfaces

| Interface | Responsibility |
|---|---|
| `IFlowStore` | Flow definitions and enabled/disabled state |
| `IFlowRunStore` | Run records and step status tracking |
| `IOutputsRepository` | Step input/output blobs keyed by `(RunId, StepKey)` |
| `IFlowRunRuntimeStore` | Step claims (execute-once guard) and the status map the DAG planner reads |
| `IFlowRunControlStore` | Cancellation, run timeouts and trigger idempotency keys |

These five interfaces are the **minimum required** to replace the built-in backends. `AddFlowOrchestrator` throws if no storage is registered, and since 2.0 the engine throws at startup if `IFlowRunRuntimeStore` or `IFlowRunControlStore` is missing (1.x silently fell back to a sequential mode without claims). The code-defined flows themselves are not a storage concern: Core builds one `FlowRegistry` from your `AddFlow<T>()` registrations (2.0 removed the per-backend `IFlowRepository`).

## SQL Server

```bash
dotnet add package FlowOrchestrator.SqlServer
```

```csharp
builder.Services.AddFlowOrchestrator(options =>
{
    options.UseSqlServer(connectionString);
    options.UseHangfire();
});
```

`FlowOrchestratorSqlMigrator` runs on startup and auto-creates all required tables if they do not exist. No manual migration step is needed.
The account in the connection string needs the right to create them. A host can also run with an account that only reads and writes, once the schema is there; see
[Owning DDL changes](production-checklist.md#owning-ddl-changes). The same holds for PostgreSQL.

**Tables created:**

| Table | Purpose |
|---|---|
| `FlowDefinitions` | Registered flows, enable/disable state |
| `FlowRuns` | One row per run: status, timestamps, trigger key |
| `FlowSteps` | One row per step per run: status, attempt count |
| `FlowStepAttempts` | Detailed per-attempt records (start, end, error) |
| `FlowOutputs` | Step inputs and outputs, trigger payload and trigger headers, serialized as JSON |
| `FlowStepDispatches` | Idempotent dispatch ledger — supports the *Dispatch many, Execute once* invariant |
| `FlowStepClaims` | Exclusive execution claim per step (the *Execute once* half) |
| `FlowStepLeases` | Owner, fence and expiry of each claim taken under a lease; a worker that dies stops renewing, and the step is taken over (2.0) |
| `FlowRunControls` | Cancellation, timeout, and idempotency key records |
| `FlowIdempotencyKeys` | Trigger-time idempotency dedupe |
| `FlowSignalWaiters` | Parked `WaitForSignal` step state (see [WaitForSignal](wait-for-signal.md)) |
| `FlowScheduleStates` | Cron overrides and paused schedules. A host applies them at startup when `Scheduler.PersistOverrides = true` |
| `FlowLoopProgress` | How far each `ForEach` has got, so that long loops stay fast (2.0.1) |
| `FlowServers` | One row per running host, for the dashboard's Servers page (2.0) |
| `FlowManifestVersions` | The steps of each version that runs were [pinned](manifest-pinning.md) to (2.2). Not deleted by retention |
| `FlowStepParks` | Steps of pinned runs that the current deployment cannot run (2.2). Normally empty |
| `WebhookReplayNonces` | Replay-attack nonce ledger for the dashboard webhook hardening pipeline (v1.25; opt-in) |
| `WebhookRejections` | Delivery log of the webhooks (v1.25; opt-in) |

**Connection string format:**

```json
{
  "ConnectionStrings": {
    "FlowOrchestrator": "Server=.;Database=FlowOrchestrator;Trusted_Connection=True;"
  }
}
```

---

## PostgreSQL

```bash
dotnet add package FlowOrchestrator.PostgreSQL
```

```csharp
builder.Services.AddFlowOrchestrator(options =>
{
    options.UsePostgreSql(connectionString);
    options.UseHangfire();
});
```

`PostgreSqlFlowOrchestratorMigrator` creates the same table set in PostgreSQL on startup. Uses `Npgsql` — no EF Core dependency. PostgreSQL table names are snake_case (`flow_runs`, `webhook_replay_nonces`, `webhook_rejections`, …).

The migrator also makes a **best-effort** attempt to enable the `pg_trgm`
extension and create GIN trigram indexes that accelerate the dashboard run
search (`?search=`) — substring `ILIKE` matching on `flow_name`, `trigger_key`,
and the `flow_steps` `step_key` / `error_message` / `output_json` columns. If
the connection role lacks the `CREATE EXTENSION` privilege the step is skipped
with a warning and search still works via a sequential scan; grant the privilege
(or pre-create the extension) to keep search fast on large histories.

### Webhook hardening backends (v1.25)

The seen deliveries (nonces) and the delivery log are in memory by default, for one host only. When several hosts run, register the stores of the database:

```csharp
builder.Services.AddFlowOrchestrator(options =>
{
    options.UseSqlServer(sqlConn);
    options.AddSqlServerWebhookHardening(sqlConn);     // SqlWebhookReplayStore + SqlWebhookRejectionStore
    options.UseHangfire();                             // or another runtime
});

// or for PostgreSQL:
builder.Services.AddFlowOrchestrator(options =>
{
    options.UsePostgreSql(pgConn);
    options.AddPostgreSqlWebhookHardening(pgConn);     // PostgreSqlWebhookReplayStore + PostgreSqlWebhookRejectionStore
    options.UseHangfire();                             // or another runtime
});
```

Both replay-store implementations use atomic upserts (`INSERT … WHERE NOT EXISTS` on Sql Server, `ON CONFLICT DO NOTHING` on Postgres) so concurrent replicas race correctly without a serialisable transaction. Tables are created by the existing migrators with idempotent `IF NOT EXISTS` guards.

Expired nonces are deleted every minute. The rows of `WebhookRejections` are kept until you delete them; see
[Retention](production-checklist.md#retention).

**PostgreSQL connection string format:**

```json
{
  "ConnectionStrings": {
    "FlowOrchestratorPg": "Host=localhost;Database=floworch;Username=app;Password=secret"
  }
}
```

---

## In-Memory

```bash
dotnet add package FlowOrchestrator.InMemory
```

```csharp
builder.Services.AddFlowOrchestrator(options =>
{
    options.UseInMemory();
    options.UseHangfire();
});
```

> [!WARNING]
> All run data is lost when the process restarts. Use this for local development and unit tests only.

`UseInMemory()` must be called **explicitly** — there is no silent fallback. Calling `AddFlowOrchestrator()` without any storage backend throws `InvalidOperationException` on startup.

---

## Comparing Backends

| Feature | SQL Server | PostgreSQL | In-Memory |
|---|---|---|---|
| Persistence across restarts | Yes | Yes | No |
| Run history and step timeline | Yes | Yes | Yes (current session) |
| Schedule override persistence | Yes | Yes | No |
| Cron expressions | Yes | Yes | Yes |
| Webhook deduplication | Yes | Yes | Session only |
| Testcontainers support | Yes | Yes | — |
| Production-ready | Yes | Yes | No |

---

## Switching storage backend (SQL Server ↔ PostgreSQL)

FlowOrchestrator does not ship a tool that copies a database between SQL Server and PostgreSQL. To switch,
point the host at an empty database on the new backend: its migrator creates the schema at startup, and flow
definitions are re-registered from your manifests. Let in-flight runs finish (or cancel them) on the old backend
first, and drain Hangfire's queues if you use Hangfire; the run history stays readable in the old database for as
long as you keep it.

What was set on the dashboard is not in the new database:

- **Every flow is enabled again**, also those that you had disabled, and their schedules start with the first host.
  Start one host, disable these flows on its dashboard, and only then start the others. A schedule that is due in
  between starts a run. If that must not happen, start the first host with a version of these flows that has no cron trigger.
- Cron overrides and paused schedules have to be set again.
- Idempotency keys start empty: a request that is repeated after the switch starts a second run.

---

## Custom Backend

Implement the five core interfaces (the run store usually implements three of them):

<!-- not compiled: the members are left out -->
```csharp
public sealed class RedisFlowStore : IFlowStore { ... }
public sealed class RedisFlowRunStore : IFlowRunStore, IFlowRunRuntimeStore, IFlowRunControlStore { ... }
public sealed class RedisOutputsRepository : IOutputsRepository { ... }
```

Register them directly on `options.Services`:

```csharp
builder.Services.AddFlowOrchestrator(options =>
{
    options.Services.AddSingleton<IFlowStore, RedisFlowStore>();
    options.Services.AddSingleton<RedisFlowRunStore>();
    options.Services.AddSingleton<IFlowRunStore>(sp => sp.GetRequiredService<RedisFlowRunStore>());
    options.Services.AddSingleton<IFlowRunRuntimeStore>(sp => sp.GetRequiredService<RedisFlowRunStore>());
    options.Services.AddSingleton<IFlowRunControlStore>(sp => sp.GetRequiredService<RedisFlowRunStore>());
    options.Services.AddSingleton<IOutputsRepository, RedisOutputsRepository>();
    options.UseHangfire();      // or UseInMemoryRuntime() / UseAzureServiceBusRuntime(...)
});
```

### Advanced Contracts

For full feature parity (schedule overrides, run control, retention, and concurrency safety), implement these additional interfaces:

| Interface | Feature |
|---|---|
| `IFlowScheduleStateStore` | Cron overrides and paused schedules (`Scheduler.PersistOverrides`). Without it they are kept in memory, on the host where they were set. |
| `IFlowRunControlStore` | Cancel, timeout, and idempotency key state. The engine checks this on every `TriggerAsync` to deduplicate runs and on every `RunStepAsync` to honour cancellation. **Required since 2.0**: the engine fails fast at construction without one. |
| `IFlowRetentionStore` | Background retention sweep. Nothing cascades — every per-run table must be deleted explicitly, including `FlowStepDispatches` and `FlowSignalWaiters`, which carry no foreign key to `FlowRuns`. See [Observability — Retention](observability.md#data-retention) for the full table list. |
| `IFlowManifestPinStore` | [Pinned runs](manifest-pinning.md) (2.2). Without it a host that calls `UseManifestPinning()` does not start. See [below](#pinned-runs-iflowmanifestpinstore). |
| `IFlowSignalStore` | Parked `WaitForSignal` waiter state. Without it the host starts, and every [`WaitForSignal`](wait-for-signal.md) step fails with a message that names the missing store. |
| `IFlowServerStore` | Heartbeats of the hosts, for the [Servers page](dashboard.md#servers). Without it the page says that the storage does not track servers, and a host that pins runs cannot warn about hosts that do not. |
| `IWebhookReplayStore`, `IWebhookRejectionStore` | Nonces and delivery log of the [webhook pipeline](webhook-hardening.md). Without them `AddFlowDashboard()` keeps both in memory, per host. |
| `IFlowRunRuntimeStore` | Step claim/dispatch ledger per run. Implements `TryRecordDispatchAsync` (idempotent INSERT — prevents duplicate dispatch) and `TryClaimStepAsync` (claim exclusion — ensures a step is executed by at most one worker). **Required since 2.0** for every runtime: the engine, the signal dispatcher and the recovery service fail fast at construction when none is registered. |

Register these the same way — directly on `options.Services`.

The SQL Server backend can also hand its deep run search to an index of your own, such as a search engine: register an `IRunSearchIndex`.
A custom backend that replaces `IFlowRunStore` implements the search itself, in `SearchRunsAsync`.

### Members with default implementations — override them

Some interface members ship with default implementations so that a store written against an earlier
version still compiles. None of them will warn you.

**The default leaves a gap.** Override all of these:

| Member | Default | Why override |
|---|---|---|
| `IFlowRunStore.CompleteRunIfActiveAsync(runId, status)` | Calls `CompleteRunAsync` and always answers `true` | A run that has ended is ended a second time, with another status. Write the status only while the run is `Running`, and answer whether this call did it. |
| `IFlowRunStore.ResetCascadeSkippedDependentsAsync(runId, stepKeys)` | Does nothing | After an operator's retry, the steps that were skipped because of the failure stay skipped. Only used by the default of `TryRetryStepAsync`. |
| `IFlowRunControlStore.ExtendDeadlineAsync(runId, newTimeoutAtUtc)` | Does nothing | A step that is retried after its run has timed out is skipped again at once, because the old deadline still stands. |
| `IFlowRunControlStore.ReleaseIdempotencyKeyAsync(…)` | Does nothing | When a trigger fails, its key goes on pointing at the run that was closed, and the same request can be refused when it is sent again. Delete the key while it belongs to that run. |
| `IFlowRunRuntimeStore.ReleaseStepClaimAsync(runId, stepKey)` | Does nothing | With leases turned off (`StepLeaseDuration = null`), a step that polls or waits keeps its first claim and never runs again. Delete the claim. |
| `IFlowRunStore.TryRecordLeasedStepStartAsync(lease, …)` (2.2) | Calls `RecordStepStartAsync` and checks nothing | A worker can be held up between taking a lease and this call for longer than the lease lasts. Its late start then puts a step that another worker has finished back to `Running`, and nothing finishes it again. Check the fence and that the step has no terminal status, and write the start, in one transaction. |
| `IFlowRunStore.TryRecordDispatchAsync`, `AnnotateDispatchAsync` and `ReleaseDispatchAsync` with a `token` (2.2) | Call the methods without one | The worker that sent a step can be late to say so. When the step has run, failed and been retried by then, it marks the retry as sent. If the queue refused the retry, nobody sends it again. Keep the token with the dispatch-ledger row, ignore an annotation or a release with another one, and do not release a row that has a job id. Return the token from `LeaseUnsentDispatchesAsync`, with a new one for a row that has none, and store `StepRetry.DispatchToken`. All or none. |
| `IFlowRunStore.RenewDispatchAsync(runId, stepKey, token)` (2.2) | Calls `ReleaseDispatchAsync` and `TryRecordDispatchAsync` one after the other | Between the two, a loop that is starting its iterations finds a waiting step without a row, and sends it as well: two messages then check it in turn. Update the row in one statement, or insert it when there is none. |
| `IFlowSignalStore.DeliverSignalAsync(runId, signalName, payloadJson, dispatchToken)` (2.2) | Calls the method without the token | The signal dispatcher then marks the step as "to be sent" in a call of its own. When the process ends between the two, nobody knows that a step sleeps whose signal has come. Store the payload and, in the same transaction, do for the step what `RenewDispatchAsync` does, and set `IsDispatchRecorded` on the result. Only possible when the signals are in the same database as the runs. |
| `IFlowRunStore.LeaseUnsentDispatchesAsync(registeredFlowIds, …)` and `IFlowRunRuntimeStore.LeaseExpiredStepLeasesAsync(registeredFlowIds, …)` (2.2) | Call the methods without `registeredFlowIds` | A host that does not know a flow leases its steps and cannot send them, and the hosts that do know it have to wait for the next window. Only take the rows of runs whose flow is in `registeredFlowIds`. |
| `IFlowRunStore.TryCompleteRunAsync(completion)` (2.1) | Calls `CompleteRunIfActiveAsync` and checks nothing else | The engine reads the steps, decides that the run is over, and calls this. When an operator retries a step in between, the run is completed while the step runs again. Compare the steps with `DecidedOn` and write the status in one transaction that serialises with a retry of the same run: lock the run's row first in both. |
| `IFlowRunStore.TryRetryStepAsync(retry)` (2.1) | Calls `RetryStepAsync`, `ResetCascadeSkippedDependentsAsync` and `TryRecordDispatchAsync` one after the other | When the store or the process fails in between, the step stays `Running` with nobody to run it, or the engine has to undo the retry. Do all of it in one transaction, write the dispatch-ledger row anew without a job id, and return `ResetAndRecorded`. `LeaseUnsentDispatchesAsync` must then find a `Running` step that nobody has claimed. |
| `IFlowRunRuntimeStore.TryRecordSkippedStepAsync(skip)` (2.1) | Claims the step, records the skip, and gives the claim back when that fails | With two writes, a step can be left claimed by nobody when the store fails in between, and a step can stay skipped because of a failure that has been retried since. Write the claim, the step row and the attempt row in one transaction, and only while `RuledOutBy` still has its status. |

**The default is correct, but slow:**

| Member | Default | Why override |
|---|---|---|
| `IFlowRunControlStore.GetRunsDueToEndAsync(now)` (2.3) | Returns `null`: there is no such query | The timeout sweep of every host, every 30 seconds, then reads all active runs with their trigger payloads, and the control record of each. Return only the runs that are `Running` and past their deadline, timed out or cancelled. Compare the deadlines with `now`, not with the clock of the database: the hosts set them by their own clock. Only used when one object is registered as both `IFlowRunStore` and `IFlowRunControlStore`. |
| `IFlowRunRuntimeStore.IsStepClaimedAsync(runId, stepKey)` | Calls `GetClaimedStepKeysAsync` and scans the result | Claims are deliberately never released on terminal status, so the claim set holds one key per executed step and grows with the run. The default therefore fetches every key to answer a single-key question — **on every signal delivery**. Override with a point lookup on the `(RunId, StepKey)` primary key. |
| `IFlowRunStore.GetRunAsync(runId)` | Calls `GetRunDetailAsync` | `GetRunDetailAsync` issues three queries and returns every step and attempt row *including* their unbounded JSON columns. Callers that need only the run header — the signal dispatcher, several dashboard endpoints — then pay for the whole graph. On SQL Server this read has been observed to time out on a 150-iteration `ForEach` under load. Override with a single-row read. |
| `IFlowRunStore.GetStepAsync(runId, stepKey)` | Calls `GetRunDetailAsync` and searches the result | Asked for every `@steps('key').status` and `.error` expression, and for each retry. Override with a read of one row. |
| `IFlowRunStore.IsStepDispatchedAsync(runId, stepKey)` | Calls `GetDispatchedStepKeysAsync` and searches the result | A `ForEach` asks on every completed step, and the ledger has one row for each step of the run. Override with a lookup on the primary key. |
| `IFlowRunStore.SearchRunsAsync(query)` | Calls `GetRunsPageAsync`, more than once when runs started at the same time | The run list of the dashboard asks for it every 5 seconds. Override with one query. |

**The default leaves something out of the dashboard:**

| Member | Default | What is missing |
|---|---|---|
| `IFlowRunStore.GetRunTimeseriesAsync(…)` | Returns no buckets | The charts of the overview page |
| `IFlowRunStore.GetDerivedRunsAsync(sourceRunId)` | Returns nothing | The runs that were re-run from a run |
| `IFlowRunStore.RecordStepStartAsync(…, serverId)` | Leaves out `serverId` | The server that ran an attempt |
| `IFlowRunRuntimeStore.RecordSkippedStepAsync(…, evaluationTraceJson)` | Leaves out the trace | The evaluated `When` clause of a skipped step. Only used by the default of `TryRecordSkippedStepAsync` |

The built-in SQL Server, PostgreSQL and in-memory stores override all of them.

> [!IMPORTANT]
> A **decorator** around a store, for example one that adds logging or metrics, must forward these members too. If it does not,
> the engine gets the default implementation of the interface instead of the store's own.

### Pinned runs: `IFlowManifestPinStore`

Implement it on the class that implements `IFlowRunStore`, because its writes share transactions with the run and its steps, and register it as a singleton.
The comments on the interface say what each member guarantees. Four things are easy to get wrong:

- **The pin is part of the run's row** and is written in the insert that creates the run. A run without its pin would silently follow the latest manifest.
- **A park belongs to a step that is waiting.** `ParkStepAsync` must refuse a step that runs or has ended, and a message whose park is over (`ParkEnded`); check
  that under the lock that a claim of the same step takes. `TryClaimParkedStepAsync` claims the step only while the park has the given id, in one transaction.
- **Retry deletes the step's park**, in the transaction that resets the step, and the sweeps for unsent and expired steps leave parked steps out.
- **Retention deletes the parks** of a run with the run.

`tests/shared/ManifestPinStoreContract.cs` in the repository is the test suite the built-in stores pass; run it against yours.

> [!IMPORTANT]
> **A decorator of `IFlowRunStore` or `IFlowRunRuntimeStore` does not see everything a pinned run does.** Such a run is created by `StartPinnedRunAsync`, not by `StartRunAsync`, and a parked step is
> claimed by `TryClaimParkedStepAsync`. If your decorator does something when a run starts (an audit record, a tenant, encryption of the trigger payload), wrap `IFlowManifestPinStore` as well, or
> it is skipped for pinned flows without a word.

---

## Hangfire Storage vs FlowOrchestrator Storage

These are **completely independent** stores:

- **Hangfire storage** — holds job queue, server heartbeats, retry state. Configured on `AddHangfire(...)`.
- **FlowOrchestrator storage** — holds flow definitions, run history, step outputs. Configured on `options.UseSqlServer(...)` / `UsePostgreSql()` / `UseInMemory()`.

For a backup they belong together: one says which steps were sent, the other has their jobs. Put both into the same database if you can, so that a restore brings them back to the same moment. See
[Backup recipe](production-checklist.md#backup-recipe).

They can also be on different systems:

```csharp
// Hangfire on SQL Server, FlowOrchestrator on PostgreSQL
builder.Services.AddHangfire(c => c.UseSqlServerStorage(sqlConnStr));
builder.Services.AddFlowOrchestrator(options =>
{
    options.UsePostgreSql(pgConnStr);
    options.UseHangfire();
});
```
