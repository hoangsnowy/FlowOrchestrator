# Versioning Flows in Production

Once a flow has run in production, its definition is no longer a free-form artifact —
every change must be reasoned about against in-flight runs, the run history, and the
recurring-job state stored by the runtime. This page states exactly what an in-flight run
does when you deploy a changed manifest, and the rule-set for changing a deployed flow safely.

## The Mental Model — Three Layers of Version

FlowOrchestrator separates *identity*, *display*, and *shape*:

| Layer | Type | Mutability | Effect of changing |
|---|---|---|---|
| **Flow `Id`** | `Guid` | **Immutable** — never change after first deploy. | All historical runs, recurring jobs, dispatch ledger entries, and webhook routes are keyed by `Id`. Changing it orphans every existing record and creates a new flow. |
| **Flow `Version` string** | `string` | Free-form display label. | Cosmetic only, also for a [pinned](manifest-pinning.md) flow. Bump it whenever you ship a meaningful change so the dashboard and run history make the timeline legible. The engine does not read it. |
| **Manifest shape** | `FlowManifest` | Mutable, but each change has consequences. | The actual graph — triggers, steps, `RunAfter`, `When`, `Inputs`. The rest of this page is about what a change does to runs that are already in flight. |

> [!IMPORTANT]
> The `Id` is stored in the database and used to route Hangfire jobs and webhook callbacks across all runtimes. **Never change it** — see [Getting Started](getting-started.md#define-your-first-flow).

---

## The Rule — In-Flight Runs Follow the Latest Manifest

> [!IMPORTANT]
> **Unless you pin the flow, a run does not remember the manifest it was started under.**
> [Pinning](manifest-pinning.md) (2.2) is opt-in; without it, everything on this page applies. Every time the engine decides what a run does next — the continuation after each step
> completes, startup recovery, a signal resume — it evaluates the run's recorded step statuses
> against the manifest **the deciding worker has loaded now**. Runs started before a deploy
> continue under the new graph from the first decision taken after it.

Concretely, from that moment on:

- **A step of the new manifest whose `runAfter` prerequisites are satisfied by the run's recorded
  statuses is ready, and it runs** — even when it was added after those prerequisites completed,
  and even when steps that were meant to follow it have already run. A step with no `runAfter`
  (an entry step) is always satisfied, so a **new entry step runs in every in-flight run**.
- A step whose prerequisites finished in a status its `runAfter` does not accept is recorded
  `Skipped`, exactly as for a new run. `When` clauses are evaluated when the step is scheduled,
  against the new manifest.
- **A step that is no longer in the manifest is never dispatched again.** Its recorded rows stay
  in the run's history. If it was already queued when the deploy landed, the worker that picks it
  up records it `Skipped` (reason `Step metadata not found.`) without running the handler, and
  the run moves on.
- Recorded statuses are never re-evaluated: a step that already ran is not re-run, and a step that
  was already recorded `Skipped` stays skipped, even if the new manifest would decide differently.

The same change produces the same outcome on every runtime (Hangfire, in-memory, Service Bus) and
on every path — the next step's continuation, startup recovery, or a recovery that redelivers the
in-memory runtime's lost queue.

### What each kind of change does to a run that is in flight

The run below was parked at a `WaitForSignal` step `wait` of the v1 graph `s1 → wait → s3 → s4`
when v2 was deployed, and was signalled afterwards. The stress harness runs the same shape in its
`deploy-mid-run` scenario. Unit tests cover added, inserted, renamed and removed steps, new edges and new entry steps
(`InFlightManifestChangeTests`), and changed loops (`InFlightLoopBodyChangeTests`).

| v2 change | What the in-flight run does |
|---|---|
| **Append** `s5` after `s4` | Runs `s5` after `s4`. Ends `Succeeded`. |
| **Insert** `mid` between `wait` and `s3` (`s3` now runs after `mid`) | Runs `mid`, then `s3`, then `s4`. A run that had *already passed* `wait` when the deploy landed also runs `mid`, on the next decision taken for it, because its prerequisite is met — even though `s3` may already have run. |
| **Rename** `s3` → `s3b` | Runs `s3b` and `s4`; `s3` never runs. If `s3` was already queued, it is recorded `Skipped` and `s3b` runs. **A run that had already run `s3` runs `s3b` as well**, because its prerequisite is met. |
| **Remove** `s3` (`s4` now runs after `wait`) | Runs `s4` after `wait`. If `s3` was already queued, it is recorded `Skipped`. |
| **Remove or rename a `WaitForSignal` step** the run is parked on | The step stays `Pending` until it is next delivered: when its signal arrives, or at its timeout. It is then recorded `Skipped` without running, and the run continues under the new graph. (Up to 2.0.1 the signal was accepted but did not resume the run.) |
| **Remove, rename or replace a `ForEach`** while the run is inside it | The loop and its queued iterations are recorded `Skipped`, then the run follows the new graph. A renamed loop starts again from its first item. A step that needs the old loop to succeed is `Skipped`. (Up to 2.0.1 such a run stayed `Running` for ever.) |
| **Add, rename or reorder steps in a `ForEach` body** while the run is inside the loop | Runs the new steps in every iteration, including the ones that had already finished, one per free `ConcurrencyLimit` slot. (Up to 2.0.1 the run could stay `Running` until the next restart.) For the rest of that loop the engine reads the whole run once per iteration, so a very long loop gets slower until it ends. While old and new workers both run the loop, a limit of 2 or more can be exceeded by one for a moment; a limit of 1 cannot. |
| **New `runAfter`**: `side` after the already-completed `s1`; `s4` after `s3` + `side` | Runs `side` straight away (its prerequisite completed before it existed), then `s4` once both `s3` and `side` succeeded. Ends `Succeeded`. |
| **New entry step** `e0` | Runs `e0` in the in-flight run. Ends `Succeeded`. |
| **New or changed `When`** on an edge | Applied to any step scheduled after the deploy; steps already scheduled or recorded are not re-judged. |
| **Changed `Type`** of a step | A step that starts on a worker running the new manifest runs the new handler. |
| **Changed `Inputs`** | A step that a worker with the new manifest sends gets the new inputs. A step that was **sent before** keeps the inputs it was sent with. If you have changed one of its expressions meanwhile, the handler gets the text of the old expression and not its value, because an expression is only resolved while the manifest still has the same text. A step that polls keeps the values that its first attempt has resolved. |

If in-flight runs of a flow are to keep the graph they started with, [pin the flow](manifest-pinning.md).

### During a rolling deploy

While replicas are being restarted one by one, old and new versions consume the same queue at the
same time. Two things follow, and both are deterministic:

- **Whichever replica takes a decision applies its own manifest.** A step that completes on a
  not-yet-restarted replica is continued under the old graph; one that completes on a restarted
  replica, under the new one. A run that is active through the deploy window can therefore take
  some decisions under each version.
- **A replica never decides a step it does not know.** Every host writes its manifest to the flow
  store at startup, so the store holds the manifest of the most recently started replica. When a
  replica is handed a step that is not in its own manifest and the stored manifest differs from
  its own, another version is live: the replica hands the step back to the runtime (redelivered
  after 5 s, EventId `3020`) without claiming it or writing a status, and the run stays open until
  a replica that knows the step runs it. Only a replica whose manifest matches the stored one
  records an unknown step `Skipped` as removed (EventId `3021`). Once the deploy has finished, and
  the last replica to start was one of the new version, the store agrees with every replica, and every
  handed-back step is decided on its next delivery.

  **After a rollback, restart one replica of the old version** if none was restarted by it. In a
  surge deploy that fails, the old replicas have run all the time: the manifest of the failed version
  is still the stored one, so they hand its new steps back for ever, and the runs that have such a
  step stay `Running`. A replica that starts stores its manifest, and
  these steps are then recorded `Skipped`.

  A host stores its manifest before it sends the first step of a flow. (Up to 2.3.0 a new host could
  send steps for as long as its start took, about two seconds with Service Bus, and an old replica
  that got a newly added one recorded it `Skipped`.) What counts is the replica that started **last**:
  if one of the old version is started again during the deploy, by a crash or by autoscaling, its
  manifest is the stored one until the next new replica starts, and old replicas record newly added
  steps `Skipped`. [Pin the flow](manifest-pinning.md) if that matters.

  Before 2.0, a not-yet-restarted replica handed a newly added step recorded it `Skipped`
  immediately. Its dependents were then cascade-skipped and the run could end `Skipped` with the
  new step never having run, while the in-memory runtime (single process, no mixed window) ran
  the same step — the divergence the stress harness found.

---

## Safe Changes — Deploy at Any Time

These changes behave the same for in-flight runs as for new runs, with no surprises:

- **Appending a step** after the current last step of a path. In-flight runs that have not yet
  completed the upstream step run it too; runs that already completed the upstream step run it
  on the next decision taken for that run — so a run that is still active picks it up, a run that
  has already finished does not.
- **Adding a new trigger** (manual, cron, webhook). Existing triggers are unaffected. A webhook URL with the id of the flow
  uses the *first* webhook trigger in the manifest, so add another one after it, and give it a `webhookSlug`.
- **Changing a cron expression.** Each host registers it when it starts. An override that was set for this schedule wins
  over the manifest; see [the note below](#caution-changes--decide-whether-in-flight-runs-should-see-them).
- **Changing the handler implementation.** Handlers are registered at runtime via
  `AddStepHandler<T>("StepType")` — they are not part of the persisted manifest.
- **Changing literal `Inputs` values** of a step that is never queued for long (not a polling or
  `WaitForSignal` step).
- **Bumping the `Version` string.**

---

## Caution Changes — Decide Whether In-Flight Runs Should See Them

Each of these is applied to in-flight runs by the rule above. Deploy freely if that outcome is what
you want; otherwise drain first, or ship a new flow.

| Change | What in-flight runs do | When to drain |
|---|---|---|
| Inserting a step in the middle of a path | A run that already passed the insertion point runs the new step immediately, out of its intended order (after steps that were meant to follow it). | When the new step must run before its successors — a validator, a guard, a reservation. |
| Adding an entry step, or a step after an early step most runs have passed | Runs once in every in-flight run. | When the step has side effects that must not happen twice or late (sending a message, charging). |
| Changing `RunAfter` of an existing step | Steps not yet scheduled are judged by the new edges; scheduled ones are not re-judged. | When a step must not start before a prerequisite you are adding. |
| Adding or changing a `When` clause | Applies only to steps scheduled after the deploy, so runs triggered moments apart can branch differently. | When every run must branch on the same condition. |
| Changing a step's `Type` | A step that has not started runs the new handler with inputs persisted under the old one. | When the new handler cannot read the old inputs. |
| Changing an expression in `Inputs` | A step that is in the queue at that moment gets the text of the old expression, not its value. A step that polls keeps the values it has. | When steps can be waiting in the queue during the deploy. |
| Removing a step that runs may be parked on | The parked or queued step is recorded `Skipped`; its dependents follow the new graph. | When the step's work must complete for runs already in it. |
| Renaming a step | The same, and a run that has already run the step under its old key runs it again under the new one. | When the step must not run twice. |

The drain procedure (mirrors the *Production Checklist*):

1. In the dashboard, pause every cron trigger for the flow.
2. Wait for `GET /flows/api/runs/active` to contain no runs for that flow (the endpoint takes no
   `flowId` filter — filter the array client-side).
3. Deploy the change.
4. Resume the cron triggers. They use the cron expression of the new version, unless you have set an override.

Webhook and manual triggers cannot be paused. Stop their callers, or use one of the two ways in the next section.

> [!NOTE]
> - The pause has to survive the restart: keep `Scheduler.PersistOverrides = true`, the default. With `false`, the new hosts start the
>   paused schedules at once.
> - An override wins over every later deploy. To remove it, set the cron expression of the manifest
>   (`PUT /flows/api/schedules/{jobId}/cron`).
> - **Up to 2.3, pausing a schedule stored its cron expression as an override.** A schedule that was paused with such a version
>   therefore keeps its old expression after a deploy. This is corrected when you pause or resume it again with 2.4, as long
>   as the manifest still has that expression. When the manifest has another one by then, set the expression of the
>   manifest as above.

### Changes that must not reach in-flight runs

**[Pin the flow](manifest-pinning.md)** (2.2). Its runs finish on the steps they started with, and new runs get the new ones.
Only runs that start after pinning is turned on are pinned, so turn it on a deploy ahead.

For runs that are not pinned, when draining is not possible either (for example a webhook-driven flow
whose callers cannot be paused), ship the change as a **new flow with a new `Id`**: route new triggers to
it and leave the old flow registered until its runs have drained. Each flow then has exactly one
graph, and the old one keeps running the runs it started.

---

## Breaking Changes — Migrate Explicitly

These changes remove something that runs, schedules or the history refer to. Do them step by step.

### Removing a step that has historical runs

You can delete the step from the manifest. The rows of past runs stay, and the run detail page shows them with their inputs, outputs and
errors. Two things are different afterwards:

- The graph of an old run is drawn from the current manifest, so the step is missing there. The step list, the timeline and
  the Gantt chart still have it. The graph of a [pinned](manifest-pinning.md) run keeps the step.
- A `Failed` step that the manifest no longer has cannot be retried, except in a pinned run. Retry such steps before you deploy.

What happens to runs in flight is in [the table above](#what-each-kind-of-change-does-to-a-run-that-is-in-flight).

To stop a step without deleting it, guard it with a false `When` clause on its `RunAfter` edge:

```csharp
["submit_to_wms"] = new StepMetadata
{
    Type = "CallExternalApi",
    RunAfter = new RunAfterCollection
    {
        ["fetch_orders"] = new RunAfterCondition { Statuses = [StepStatus.Succeeded], When = "false" }
    }
}
```

New runs, and runs in flight that have not reached the step, record it `Skipped`. A step after it that needs it to be
`Succeeded` is skipped too. For an entry step, put the clause on the trigger:
`RunAfter = new RunAfterCollection { [""] = new RunAfterCondition { When = "false" } }`. This needs 2.4, and does not work inside a `ForEach`.

### Renaming a step key

A step key (`"submit_to_wms"`) is part of the persisted run record, so for the engine a rename is a removal and an addition. The
history keeps the old key.

**A run in flight that has already run the step runs it again under its new key.** So rename only

- when no run is in flight: [drain the flow](#caution-changes--decide-whether-in-flight-runs-should-see-them); or
- in a flow that is [pinned](manifest-pinning.md): its runs in flight keep the old key; or
- when it does no harm that the step runs twice.

### Changing the flow `Id`

Don't. The `Id` is the join key for `FlowDefinitions`, `FlowRuns`, `FlowRunControls`,
`FlowIdempotencyKeys` and `FlowScheduleStates` (the recurring-job state); `FlowSteps`,
`FlowOutputs`, `FlowStepDispatches` and `FlowStepClaims` hang off those rows by `RunId`. Changing
the `Id` orphans the whole tree and creates a brand-new flow with no history.

If you genuinely need a clean break (e.g. the original `Id` was generated by `Guid.NewGuid()` and
is now unstable across environments, or a change must not reach in-flight runs) the only safe move is:

1. Define a new flow class with a new fixed `Id`, and leave the old one registered.
2. Cut over triggers (cron, webhook routes) to the new flow.
3. When the old flow has no runs in flight any more, disable it with the dashboard's Disable action or
   `POST /flows/api/flows/{id}/disable`. Its history stays on the dashboard.

### Removing a flow or a cron trigger

A host registers what its code has. It does not delete what is no longer there: the row in `FlowDefinitions`, the schedule in the storage of
Hangfire, and the runs stay. So clean up in this order.

**A flow:**

1. **Disable it** on the dashboard, or with `POST /flows/api/flows/{id}/disable`, while its class is still registered. This removes its schedules and refuses new
   runs. Later it is too late: a host without the class does not know the schedules any more. On Hangfire each tick of such
   a job then fails with `Flow … not found` and is retried by Hangfire.
2. **Wait until it has no runs in flight** (`GET /flows/api/runs/active`), or cancel them. Nobody goes on with a run whose flow no host
   registers. Do not restart Service Bus hosts in the meantime: a host that starts takes no steps of a disabled flow.
3. **Deploy without the class.** The dashboard still lists the flow and its history.
4. Optional: `DELETE FROM FlowDefinitions WHERE Id = '…'` (`flow_definitions`, `id`) takes it off the list, and
   `DELETE FROM FlowScheduleStates WHERE FlowId = '…'` (`flow_schedule_states`, `flow_id`) removes its paused schedules. On Service Bus,
   delete the subscription `flow-{flowId}`.

**A cron trigger**, also one that gets a new key:

1. Deploy the version without it. When the last host of the old version has stopped, its ticks start no run any more.
2. On Hangfire, now remove the recurring job `flow-{flowId}-{triggerKey}` in the Hangfire dashboard. As long as it is there, each tick
   logs EventId 1012 as a warning. On Service Bus, the hosts hand the last message back to the queue for about two
   hours, for a host that may still know the schedule, and then drop it. In memory there is nothing to do.
3. If the schedule was paused, delete its row, or the dashboard goes on listing it:
   `DELETE FROM FlowScheduleStates WHERE JobId = 'flow-{flowId}-{triggerKey}'` (`flow_schedule_states`, `job_id`).

A webhook trigger has no schedule: deploy without it, and its slug answers `404`.

---

## Pre-Deploy Checklist

Before merging a flow change to production, walk through:

- [ ] Run the full test suite using [`FlowTestHost`](testing.md). New step or `When`? Add a test for it.
- [ ] For every added, inserted, removed or rewired step, read the
      [table above](#what-each-kind-of-change-does-to-a-run-that-is-in-flight) and decide whether
      in-flight runs should see it. Look for runs of the flow with the status **Running** on the
      dashboard — if they must not see it, the flow has to be [pinned](manifest-pinning.md) already; else drain, or ship a new flow.
- [ ] For a pinned flow: does a run in flight still need a step type whose handler you are removing? *Pinned versions* on the
      flow's page counts the runs per version.
- [ ] A change of a flow needs no database migration. A new version of the library can bring one; see the
      [upgrade path](production-checklist.md#6-upgrade-path).
- [ ] If the cron schedule changed: is there an override for it? The *Scheduled* page shows the expression that the job runs
      on. An override wins over the manifest, see [the note above](#caution-changes--decide-whether-in-flight-runs-should-see-them).
- [ ] If a flow or a cron trigger is removed: follow [the steps above](#removing-a-flow-or-a-cron-trigger).
- [ ] Is every new step type registered with `AddStepHandler` on each host that runs steps? A host logs EventId 5036 at startup when
      one is missing, and such a step fails.
- [ ] Tag the release with a semantic version and bump the flow's `Version` string so the timeline
      view tells the story.

---

## Worked Example — `OrderFulfillmentFlow` Evolution

The sample at [`samples/FlowOrchestrator.SampleApp/Flows/OrderFulfillmentFlow.cs`](https://github.com/hoangsnowy/FlowOrchestrator/blob/main/samples/FlowOrchestrator.SampleApp/Flows/OrderFulfillmentFlow.cs) is a useful walking example because it has the three patterns most flows have: a query, a polling external call, and a save.

### v1.0 — Initial shape

```csharp
Steps =
{
    ["fetch_orders"]  = new StepMetadata { Type = "QueryDatabase",   /* … */ },
    ["submit_to_wms"] = new StepMetadata { Type = "CallExternalApi",
        RunAfter = { ["fetch_orders"] = [StepStatus.Succeeded] }, /* … */ },
    ["save_result"]   = new StepMetadata { Type = "SaveResult",
        RunAfter = { ["submit_to_wms"] = [StepStatus.Succeeded] }, /* … */ },
}
```

### v1.1 — Safe: append a notification step

We want to ping a Slack channel after every successful run. The new step has no
dependents, so it is a *safe* change — deploy any time. Runs still in flight when v1.1 lands
notify the warehouse too, once their `save_result` succeeds.

```csharp
Steps =
{
    // fetch_orders, submit_to_wms and save_result stay as they are.

    // New — appended after save_result, no existing step depends on it
    ["notify_warehouse"] = new StepMetadata { Type = "NotifySlack",
        RunAfter = { ["save_result"] = [StepStatus.Succeeded] },
        Inputs = { ["channel"] = "#warehouse" } },
}
```

Bump `Version` to `"1.1"`. Done.

### v2.0 — Caution: insert a validator in the middle

We've decided every order must be validated before submission. The new step
`validate_order` sits *between* `fetch_orders` and `submit_to_wms`.

```csharp
Steps =
{
    // fetch_orders, save_result and notify_warehouse stay as they are.

    // NEW step inserted into the existing path
    ["validate_order"] = new StepMetadata { Type = "ValidateOrder",
        RunAfter = { ["fetch_orders"] = [StepStatus.Succeeded] } },

    // CHANGED — submit_to_wms now waits on validate_order, not fetch_orders
    ["submit_to_wms"] = new StepMetadata { Type = "CallExternalApi",
        RunAfter = { ["validate_order"] = [StepStatus.Succeeded] }, /* … */ },
}
```

This is a *caution* change — an inserted step and a modified `RunAfter`. An in-flight run that
already passed `fetch_orders` — for example one whose `submit_to_wms` is still polling the WMS —
runs `validate_order` on its next decision, **after** the order was already submitted. Validating
after the fact is not what v2.0 means, so drain:

1. Pause the cron triggers of `OrderFulfillmentFlow`, and stop the callers of its webhook. A webhook cannot be paused.
2. Wait for `GET /flows/api/runs/active` to contain no runs for this flow — the endpoint takes no `flowId` filter, so filter the returned array client-side (or use `GET /flows/api/runs?flowId=…` and check for `Running` entries).
3. Bump `Version` to `"2.0"`, and deploy.
4. Resume the cron triggers and the callers.

If the flow is [pinned](manifest-pinning.md), none of this is needed: deploy, and the runs in flight finish as v1.1.

If you cannot drain an unpinned flow (e.g. it is webhook-driven and webhooks cannot be paused),
ship v2.0 as a new flow with a new `Id` and route new webhooks there — leaving v1.1 to drain
naturally under its own graph.
