# Architecture

FlowOrchestrator is a runtime-agnostic workflow engine. The core execution logic lives in `FlowOrchestrator.Core` and is completely independent of any background-job framework. Hangfire is one of several runtime adapters — the engine talks to runtimes through `IStepDispatcher`, not directly to Hangfire APIs.

## Layer Diagram

```
┌─────────────────────────────────────────────────────────┐
│  Your Application Code                                   │
│  IFlowDefinition  ·  IStepHandler<T>                    │
└────────────────────────┬────────────────────────────────┘
                         │ AddFlowOrchestrator()  — ships in FlowOrchestrator.Core   
┌────────────────────────▼────────────────────────────────┐
│  FlowOrchestrator.Core   (engine layer)                  │
│                                                          │
│  FlowOrchestratorEngine — TriggerAsync / RunStepAsync    │
│  DefaultStepExecutor    — input resolution + dispatch    │
│  FlowGraphPlanner       — DAG evaluation                 │
│  FlowTimeoutEnforcementHostedService — timeout sweep     │
│  FlowRunRecoveryHostedService — re-dispatch on startup   │
│  FlowUnsentDispatchRecoveryHostedService — resend lost   │
│  FlowSyncHostedService  — flow upsert + cron sync        │
│  RecurringTriggerSync   — effective cron, every runtime  │
│  FlowRegistry           — O(1) flow lookup by id         │
│  ForEachStepHandler     — built-in loop execution        │
└──────┬────────────────────────────────┬─────────────────┘
       │ IStepDispatcher                │ IFlowStore / IFlowRunStore
┌──────▼──────────────────────────┐  ┌──▼────────────────────────────────┐
│  Runtime Adapter (choose one)   │  │  Storage Backend (choose one)      │
│  FlowOrchestrator.Hangfire      │  │  FlowOrchestrator.SqlServer        │
│    HangfireStepDispatcher       │  │  FlowOrchestrator.PostgreSQL       │
│  FlowOrchestrator.InMemory      │  │  FlowOrchestrator.InMemory         │
│    InMemoryStepDispatcher       │  └───────────────────────────────────┘
│  FlowOrchestrator.ServiceBus    │
│    ServiceBusStepDispatcher     │
└─────────────────────────────────┘
┌────────────────────────────────────────────────────────────────┐
│  FlowOrchestrator.Dashboard                                     │
│  REST API (/flows/api/**)  ·  SPA at /flows                     │
└────────────────────────────────────────────────────────────────┘
```

## Package Responsibilities

| Package | Responsibility |
|---|---|
| `FlowOrchestrator.Core` | Engine, abstractions, DAG planning, `FlowOrchestratorEngine`, `IStepDispatcher`, `DefaultStepExecutor`, `PollableStepHandler<T>`, storage *interfaces* (`IFlowStore` / `IFlowRunStore` / `IOutputsRepository`), the `AddFlowOrchestrator()` DI entry point, `FlowRegistry`, `FlowSyncHostedService` (startup flow validate + upsert + cron wiring), `RecurringTriggerSync` (effective cron for every runtime), retention sweep, in-process `InMemoryFlowScheduleStateStore` default. No Hangfire and no Newtonsoft.Json dependency. |
| `FlowOrchestrator.Hangfire` | Hangfire runtime adapter, selected with `options.UseHangfire()`: `HangfireStepDispatcher` (slim `HangfireStepEnvelope` job argument), `HangfireRecurringTriggerDispatcher` / `Inspector` (Hangfire recurring jobs), `HangfireFlowOrchestrator` job target, W3C trace-context job filter |
| `FlowOrchestrator.InMemory` | Channel-based in-process runtime + storage: `InMemoryStepDispatcher`, `InMemoryStepRunnerHostedService`, `PeriodicTimerRecurringTriggerDispatcher` (Cronos cron parser), full `InMemoryFlowStore` / `InMemoryFlowRunStore` / `InMemoryOutputsRepository` |
| `FlowOrchestrator.ServiceBus` | Azure Service Bus adapter (v1.22+): `ServiceBusStepDispatcher` (topic + per-flow subscription), `ServiceBusFlowProcessorHostedService` (one processor per enabled flow), `ServiceBusRecurringTriggerHub` + `ServiceBusCronProcessorHostedService` (self-perpetuating scheduled cron messages), `ServiceBusTopologyManager` (admin-client topology auto-create) |
| `FlowOrchestrator.SqlServer` | Dapper + SQL Server persistence, auto-migration of the full schema on startup; the tables are listed in [Storage Backends](storage.md#sql-server) |
| `FlowOrchestrator.PostgreSQL` | Dapper + Npgsql PostgreSQL persistence, auto-migration |
| `FlowOrchestrator.Dashboard` | REST API endpoints + embedded SPA (HTML/JS/CSS) served at a configurable base path |

> [!NOTE]
> Since 2.0 `AddFlowOrchestrator()` ships in `FlowOrchestrator.Core`. Only Hangfire hosts reference `FlowOrchestrator.Hangfire`; the SQL Server, PostgreSQL, InMemory, Service Bus, Dashboard and Testing packages carry no Hangfire or Newtonsoft.Json dependency.

## Execution Flow

The sequence from trigger to completion:

1. **Trigger** — A call to `FlowOrchestratorEngine.TriggerAsync()` first consults `IFlowStore.GetByIdAsync(flowId).IsEnabled`; when `false`, the call silent-skips and returns `new FlowTriggerResult(RunId: null, Disabled: true)` without dispatching (the HTTP layer surfaces that as `409`/`403`, not as a silent `200`) (EventId 1010 `TriggerRejectedDisabledFlow` warning). Otherwise it checks the idempotency key, generates a `RunId`, persists trigger headers/body, and calls `IFlowGraphPlanner.CreateEntrySteps()` to build every entry-step instance. Each entry step is dispatched via `IStepDispatcher.EnqueueStepAsync()`, guarded by `TryRecordDispatchAsync` to prevent duplicate dispatch.

2. **Claim** — The runtime adapter (Hangfire job, InMemory channel consumer, or Service Bus message processor) calls `FlowOrchestratorEngine.RunStepAsync`. The engine calls `TryAcquireStepLeaseAsync` first — if another worker has this step, or it is over, the current call exits silently (the "Execute once" half of the **Dispatch many, Execute once** invariant).

3. **Dispatch** — `DefaultStepExecutor` resolves `@triggerBody()` / `@triggerHeaders()` expressions against the persisted trigger data, then calls `IStepHandler.ExecuteAsync`. A step whose type has no handler on this host fails; the host names such types when it starts (EventId 5036).

4. **Execute** — The handler runs business logic and returns an output object (or a `StepResult<T>` to control status explicitly).

5. **Persist output** — The output is serialized and stored in `IOutputsRepository`. Step status is updated in `IFlowRunStore`.

6. **Advance** — `FlowGraphPlanner.Evaluate` evaluates `runAfter` conditions. If one or more steps are now unblocked, they are dispatched via `IStepDispatcher`. If a step returned `StepStatus.Pending`, the engine calls `ReleaseDispatchAsync` then `IStepDispatcher.ScheduleStepAsync(delay)` to reschedule. If all steps are complete, the run is marked `Succeeded`, `Failed` or `Skipped`; a run that was cancelled or is past its deadline ends as `Cancelled` or `TimedOut`.

7. **On failure** — The dashboard exposes a **Retry** button that calls `FlowOrchestratorEngine.RetryStepAsync()`. Only a `Failed` step can be retried: the store resets it with a compare-and-swap (so of two concurrent retries one wins and the other gets `409`, or `400` when the step is no longer `Failed` by then), and the engine re-dispatches it through `IStepDispatcher` from the failure point; the handler runs on the runtime, not in the request. Preceding outputs are preserved.

## Startup Sequence

`FlowSyncHostedService` runs on `IHostedService.StartAsync`:

1. Validates each registered `IFlowDefinition` via `IFlowGraphPlanner.Validate` — an invalid manifest throws `InvalidOperationException` and fails startup — then calls `IFlowStore.SaveAsync` to upsert the flow record in the database.
2. Synchronises cron triggers through `IRecurringTriggerSync.SyncTriggersAsync(flowId, isEnabled)`. Core's single `RecurringTriggerSync` resolves the effective cron — removed for disabled flows and dashboard-paused schedules, the persisted override from `IFlowScheduleStateStore` when `Scheduler.PersistOverrides = true`, else the manifest cron — and hands it to the runtime's `IRecurringTriggerDispatcher` (Hangfire `IRecurringJobManager`, the in-process `PeriodicTimer` registry, or Service Bus scheduled messages). Job ids come from `RecurringTriggerJobId` (`flow-{flowId}-{triggerKey}`).

`FlowRunRecoveryHostedService` also runs on startup. It sends the steps that were ready and had not been sent when the previous process ended. A step that had been sent is left to the queue of the runtime; only the in-memory runtime, whose queue is lost, has it sent again. Recovery is a scheduling path, so it applies the same rules as the graph continuation before dispatching: a ready step whose `When` clause is false is recorded `Skipped` (with its evaluation trace) instead of running, a step whose prerequisites finished in an unaccepted status is skipped, and a dispatch that throws is logged without abandoning the run's other steps.

`FlowUnsentDispatchRecoveryHostedService` sends steps whose first sending got lost. The engine writes a record of each step before it hands the step to the runtime, and adds the id of the job or message afterwards. A record that still has no id after `FlowRunControlOptions.UnsentDispatchTimeout` (60 s by default) means that the process died, or that the sending never returned. The service then sends the step again. When the first message did arrive after all, the execution claim stops the second one.

It looks when the host starts, and then twice in each timeout, at least every 30 s. It only looks at the flows that its host has registered (since 2.2), and of several hosts one takes a record (`IFlowRunStore.LeaseUnsentDispatchesAsync`). A signal uses the same record (since 2.2): storing it marks the waiting step as not sent, so the service also wakes a step whose signal is there and whose message got lost.

`FlowStepLeaseHostedService` covers a worker that dies while it **holds** a step. Every step is claimed under a lease (`FlowRunControlOptions.StepLeaseDuration`, default 60 s) that the process running it renews every `StepLeaseRenewInterval` (20 s). When the worker is killed — mid-handler, between its claim and its start write, or between its handler and its completion write — nobody renews the lease and it expires. The runtime's own redelivery (Hangfire's invisibility timeout, a Service Bus lock expiry) then takes the expired lease over and runs the step again; and because that redelivery can come while the lease is still live and then never again, the service also sweeps, every half lease, for steps whose lease expired without a terminal status and hands them to the runtime (`IFlowRunRuntimeStore.LeaseExpiredStepLeasesAsync`, atomic across replicas). In 1.x such a claim never expired and the run stayed `Running` until an operator intervened.

So a flow that you add or rename is in the database when the first host has started, without a manual step. What you *remove* from the code stays there: see [Removing a flow or a cron trigger](versioning.md#removing-a-flow-or-a-cron-trigger).

## Dispatch Many, Execute Once

This is the core concurrency invariant:

- **`TryRecordDispatchAsync`** — an idempotent dispatch ledger (INSERT once per `RunId + StepKey`). Multiple workers may attempt to enqueue the same step (e.g., when two predecessors complete nearly simultaneously), but only the first INSERT succeeds.
- **`TryAcquireStepLeaseAsync`** — claim exclusion within a run. When `RunStepAsync` is called, the engine acquires the step under a **lease**. If another worker holds a live lease, or the step already reached a terminal status, the call exits without executing the handler. A lease whose worker stopped renewing it is taken over by the next delivery, with a higher **fence**; the fence rejects the completion and the Pending hand-off of the older attempt, so a stalled worker that comes back cannot change the outcome of the new owner. (`TryClaimStepAsync` is the lease-less claim used for skips, and for every step when leases are turned off with `FlowRunControlOptions.StepLeaseDuration = null`.)

**A step has one recorded outcome, but its handler can run more than once.** Two runs of it can also overlap for a while. This happens after a crash, when a host loses the
database and cannot renew its lease (the handler is not told, and goes on), and when the output cannot be saved. So give every system that a handler calls
a key that is the same each time: the run id and the step key (`RunId` + `step.Key`). A late attempt cannot change the recorded status, but it can still overwrite
the stored output.

**Continuation cost.** After a step completes, the engine reads only the statuses of that step's dependents and their dependencies (`GetStepStatusesAsync(runId, keys)`), checks for open work with one indexed existence query (`HasRunningOrPendingStepAsync`), and counts a ForEach loop's settled iterations on the server (`CountSettledIterationsAsync`). The whole status map is read only when a run is about to close. Store rows read per completion are therefore flat in the size of the run (4 per completion at 1 000 ForEach iterations, against 2 003 before 2.0; #189).

## Storage Separation

FlowOrchestrator's storage and (when using the Hangfire adapter) Hangfire's storage are **independent**. A common production setup uses SQL Server for both, but you can mix them:

```csharp
// Hangfire on SQL Server, FlowOrchestrator on PostgreSQL
builder.Services.AddHangfire(c => c.UseSqlServerStorage(hangfireSqlConnStr));
builder.Services.AddFlowOrchestrator(options =>
{
    options.UsePostgreSql(pgConnStr);
    options.UseHangfire();
});
```

Swapping in a custom backend (Redis, DynamoDB, CosmosDB, etc.) requires five contracts at minimum: `IFlowStore`, `IFlowRunStore`, `IFlowRunRuntimeStore` (DAG evaluation and the execution claim guard), `IFlowRunControlStore` (idempotency keys, run deadlines, cancellation), and `IOutputsRepository` (the code-defined flow registry, `FlowRegistry`, is built by Core from your `AddFlow<T>()` registrations). `AddFlowOrchestrator()` throws an `InvalidOperationException` when `IFlowStore` or a runtime (`IStepDispatcher` + `IRecurringTriggerDispatcher`) is missing, and `FlowOrchestratorEngine` throws `InvalidOperationException` on construction when `IFlowRunRuntimeStore` or `IFlowRunControlStore` is missing (the signal dispatcher and the recovery service likewise require `IFlowRunRuntimeStore`) — there is no reduced-functionality fallback. For full functionality also implement `IFlowRetentionStore`, `IFlowSignalStore` (without it `WaitForSignal` steps fail), `IFlowScheduleStateStore` (Core registers the process-local `InMemoryFlowScheduleStateStore` when absent), `IFlowServerStore` and, for pinned runs, `IFlowManifestPinStore`.

## Key Design Decisions

**Runtime-agnostic engine** — all orchestration logic is in `FlowOrchestratorEngine` (`FlowOrchestrator.Core`). It hands steps to a runtime through `IStepDispatcher`, and needs to know nothing else about it. A runtime of your own consists of an `IStepDispatcher`, a worker that calls the engine, and an `IRecurringTriggerDispatcher` with its `IRecurringTriggerInspector` for cron; see [Extending](extending.md#custom-runtime).

A runtime says with `IStepDispatcher.LosesQueuedStepsOnRestart` whether its queue is lost when the process ends. The in-memory runtime answers `true`, and startup recovery then sends the queued steps again. The default is `false`, which is right for every durable queue. A decorator around a dispatcher has to pass the value on.

**Dapper, not EF Core** — all SQL is explicit. No ORM magic, no shadow queries. Queries live in the `SqlServer` / `PostgreSQL` projects and are readable as raw SQL.

**`ValueTask` throughout** — minimises allocations on the synchronous fast-path. Step handlers that return synchronously avoid a `Task` allocation entirely.

**Expression resolution at execution time** — `@triggerBody()?.orderId` is resolved when `RunStepAsync` fires, not when the manifest is parsed. This means the trigger payload is always available regardless of when steps run or are retried.

**No hidden fallbacks** — calling `AddFlowOrchestrator()` without `UseSqlServer()`, `UsePostgreSql()`, or `UseInMemory()` throws an `InvalidOperationException` on startup. Silent defaults lead to hard-to-diagnose production issues.
