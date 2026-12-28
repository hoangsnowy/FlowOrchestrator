# Core Concepts

## Flow

A flow is a named, versioned workflow definition. It is the top-level unit that FlowOrchestrator manages, schedules, and monitors.

### IFlowDefinition

```csharp
public interface IFlowDefinition
{
    Guid Id { get; }
    string Version { get; }
    FlowManifest Manifest { get; set; }
}
```

| Property | Purpose |
|---|---|
| `Id` | Stable identifier used as the database primary key and job routing key across all runtime adapters. **Never change after deployment.** |
| `Version` | Display label shown in the dashboard. Increment it when the manifest structure changes significantly. |
| `Manifest` | Declares all triggers and steps for this flow. |

### Why the ID must be stable

The `Id` is persisted in `FlowDefinitions` and referenced by `FlowRuns`; step and output rows hang off the `RunId` rather than the flow `Id`. Changing it after flows have run creates orphaned records and breaks the run history view. Use a hardcoded `new Guid("...")` literal, not `Guid.NewGuid()`.

---

## FlowManifest

```csharp
public sealed class FlowManifest
{
    public FlowTriggerCollection Triggers { get; set; }
    public StepCollection Steps { get; set; }
}
```

`Triggers` and `Steps` are both string-keyed dictionaries. The key is the logical name used in `runAfter` references and in run history.

### Step keys

- A key must not be empty, and must not contain `.` or `:`. Both characters have a meaning in the keys of a run, such as `process_orders.0.validate`.
- Two keys of the same scope must not differ only in upper and lower case. (The scopes are the flow itself, and the body of each `ForEach`.)
- A key may have up to 250 characters. Inside a loop, the keys of the loops around it count as well.
- **Inside the body of a `ForEach`, a key must not be a number**, such as `"1"`: it would be read as the number of an iteration.

The host checks these rules when it starts, and does not start with a flow that breaks one. But **inside a loop** it does not notice an empty key, a number or a `.`, and such a step does not run as you expect.

---

## TriggerMetadata

Each entry in `Manifest.Triggers` declares one trigger:

```csharp
new TriggerMetadata
{
    Type = TriggerType.Cron,
    Inputs = new Dictionary<string, object?> { ["cronExpression"] = "0 9 * * 1-5" }
}
```

| Type | Required Inputs | How it fires |
|---|---|---|
| `TriggerType.Manual` | — | Dashboard button or `POST /flows/api/flows/{id}/trigger` |
| `TriggerType.Cron` | `cronExpression` | Recurring job registered with the active runtime adapter on the given cron schedule |
| `TriggerType.Webhook` | `webhookSlug`. To protect it: `webhookSecret`, or `webhookSignatureScheme` together with `webhookHmacKey` | `POST /flows/api/webhook/{webhookSlug}` — see [Triggers](triggers.md#webhook) and [Webhook Hardening](webhook-hardening.md) |

A flow can declare multiple triggers in the same manifest. Any of them can start a run independently.

The dashboard button and the trigger endpoint work for every flow, also for one that declares no `Manual` trigger. Such a run always has the trigger key `manual`.

---

## StepMetadata

Each entry in `Manifest.Steps` declares one step:

```csharp
new StepMetadata
{
    Type = "LogMessage",              // resolves to a registered IStepHandler
    RunAfter = new RunAfterCollection
    {
        ["previous_step"] = [StepStatus.Succeeded]
    },
    Inputs = new Dictionary<string, object?>
    {
        ["message"] = "@triggerBody()?.orderId"  // expression resolved at runtime
    }
}
```

| Field | Purpose |
|---|---|
| `Type` | Name used to look up the handler registered with `AddStepHandler<T>("Name")`. A step whose type has no handler fails. Built-in step types include `ForEach` (see [ForEach Loops](foreach.md)) and `WaitForSignal` (see [WaitForSignal](wait-for-signal.md)). |
| `RunAfter` | Zero or more step keys → required statuses, optionally combined with a `When` boolean expression. Empty = entry step (runs immediately after trigger). See [Conditional Execution](conditional-execution.md) for the full syntax. |
| `Inputs` | Key-value pairs passed to the handler. Values may be literals or `@` expressions — see [Expressions](expressions.md). For nested values use `Dictionary<string, object?>` and lists: expressions in other types are not evaluated. |

### LoopStepMetadata

For ForEach loops, use `LoopStepMetadata` (extends `StepMetadata`):

```csharp
new LoopStepMetadata
{
    Type = "ForEach",
    ForEach = "@triggerBody()?.orderIds",  // collection source
    ConcurrencyLimit = 2,                  // max parallel iterations
    Steps = new StepCollection             // child steps per iteration
    {
        ["validate_item"] = new StepMetadata { Type = "ValidateOrder" }
    }
}
```

See [ForEach Loops](foreach.md) for the full reference.

---

## RunAfter Semantics

`RunAfter` controls when a step becomes ready:

```csharp
// Run after step_a AND step_b both succeed
RunAfter = new RunAfterCollection
{
    ["step_a"] = [StepStatus.Succeeded],
    ["step_b"] = [StepStatus.Succeeded]
}
```

```csharp
// Run after step_a succeeds OR fails. Not when step_a was skipped: then this step is skipped too.
RunAfter = new RunAfterCollection
{
    ["step_a"] = [StepStatus.Succeeded, StepStatus.Failed]
}
```

```csharp
// Run after step_a has ended in any way: succeeded, failed or skipped
RunAfter = new RunAfterCollection
{
    ["step_a"] = []
}
```

An entry step has no `RunAfter`. It runs as soon as the flow is triggered.

When multiple predecessors are listed, **all** must reach one of their declared statuses before the step becomes ready (AND-join semantics). This enables fan-in after parallel branches.

A step becomes ready only when its predecessors have ended. When one of them has ended in a status that is not listed, the step is `Skipped`.

**A key in `RunAfter` must name a step of the same scope.** A step of the flow names another step of the flow, and a step inside a `ForEach` names another step of the same loop body.

- To wait for a loop, name the loop (`["process_orders"]`), not a step inside it (`["process_orders.validate_order"]`). The host accepts the second form, but the condition is never met and the step does not run.
- A step inside a loop cannot name a step outside: the host does not start. Put that dependency on the loop itself.

`RunAfterCondition` also supports a `When` boolean expression evaluated against trigger payload and upstream step outputs. An entry step can have one too, under the empty key `[""]`. A step whose `When` evaluates to `false` is recorded as `Skipped` and the dashboard surfaces the evaluation trace under the **Why skipped** panel. See [Conditional Execution](conditional-execution.md).

---

## Step Statuses

| Status | Meaning |
|---|---|
| `Pending` | Waiting for predecessors, or polling (reschedule pending) |
| `Running` | The runtime adapter is executing this step. A `ForEach` step is also `Running` while its iterations are at work. |
| `Succeeded` | Handler returned without error |
| `Failed` | Handler threw an exception, or returned `StepStatus.Failed`. Also: no handler is registered for the type of the step, its inputs could not be read, or a `WaitForSignal` or polling step has timed out. A failed step can be retried from the dashboard; the engine does not retry it by itself. |
| `Skipped` | The step did not run. A predecessor ended in a status not listed in its `RunAfter`, or its `When` condition evaluated to `false` (see [Conditional Execution](conditional-execution.md)), or the run was cancelled or timed out before the step began. A handler can also return `Skipped` itself. The dashboard displays this as **Blocked**. |

A handler returns `Succeeded`, `Failed`, `Skipped` or `Pending`. It must not return `StepStatus.Running`: see [Step Handlers](step-handlers.md#returning-typed-output).

---

## Run Statuses

| Status | Meaning |
|---|---|
| `Running` | At least one step is still executing or pending |
| `Succeeded` | All steps have ended, and every step that failed was handled (see below) |
| `Failed` | At least one step failed and was not handled, or the trigger failed before the first step |
| `Cancelled` | Cancellation was requested, and the steps that were running have ended |
| `TimedOut` | The run exceeded its timeout: `RunControl.DefaultRunTimeout`, or `runTimeoutSeconds` in its payload (see [Triggers](triggers.md#per-run-timeout-override)) |
| `Skipped` | Every leaf step of the run was skipped — all paths were blocked by unmet `runAfter` statuses or by `When` conditions evaluating to `false`. The dashboard displays this as **Blocked**. |

**A failed step is handled when a step that names it in `RunAfter` has succeeded.** One failed step that nobody handles makes the run `Failed`, even if all other branches succeed. This is also true for a step inside a loop:
the loop itself succeeds and the steps after it run, but the run ends `Failed`. To handle such a failure, put the recovery step into the loop body.

---

## RunId

A `RunId` is a `Guid` generated by `FlowOrchestratorEngine.TriggerAsync` for every new run. It scopes everything:

- Trigger headers and body
- Step statuses and attempt records
- Step inputs and outputs (`IOutputsRepository`)
- Control state (timeout, cancellation, idempotency)

Downstream steps access it via `IExecutionContext.RunId`.

---

## IExecutionContext

The execution context is available in every `IStepHandler.ExecuteAsync` call:

```csharp
public interface IExecutionContext
{
    Guid RunId { get; set; }
    string? PrincipalId { get; set; }
    object? TriggerData { get; set; }
    IReadOnlyDictionary<string, string>? TriggerHeaders { get; set; }
    string? JobId { get; set; }
}
```

| Property | Value |
|---|---|
| `RunId` | The run. |
| `PrincipalId` | The user name of the caller, for a run started or re-run from the dashboard or its API by a signed-in user. `null` for anonymous callers, webhooks and cron. |
| `TriggerData`, `TriggerHeaders` | The payload and the headers of the trigger. |
| `JobId` | The id of the job or message that runs the step now. |

> [!IMPORTANT]
> `PrincipalId` is not stored with the run. It is `null` after a step was retried, after a signal has woken the run, and after a host has recovered it. Do not use it for an audit log or an authorization check in a later step.
> Read it in the first step and return it as part of the output if you need it later.

Trigger data can be read strongly typed via the `ExecutionContextTypedExtensions` helpers `ctx.GetTriggerDataAs<T>()` and `ctx.TryGetTriggerDataAs<T>(out var value)`.

It is also injectable from DI via `IExecutionContextAccessor.CurrentContext` for services called indirectly from a step. The accessor is a scoped service, with one scope per step, so the services that use it have to be scoped or transient.
