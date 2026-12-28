# Extending FlowOrchestrator

FlowOrchestrator has two extension points below the flow-authoring API. Implement **storage** to keep runs in
a database that ships without a built-in provider. Implement a **runtime** to run steps on a queue other than
Hangfire, the in-process channel, or Azure Service Bus. Both plug in through `AddFlowOrchestrator(options => …)`.
Neither needs an internal type: the engine, the planner and the built-in stores are `internal` and are reached
only through the interfaces below.

> Custom step types are not an extension point in this sense. Write an `IStepHandler`; see
> [Step Handlers](step-handlers.md).

## Custom storage

[Storage Backends — Custom Backend](storage.md#custom-backend) lists the interfaces, how to register them,
which are required in 2.0 (`IFlowStore`, `IFlowRunStore`, `IFlowRunRuntimeStore`, `IFlowRunControlStore`,
`IOutputsRepository`), the optional ones (`IFlowManifestPinStore`, `IFlowSignalStore`, `IFlowScheduleStateStore`, `IFlowRetentionStore`,
`IFlowServerStore`, the webhook replay and rejection stores), and the default-implemented members. Override those:
some defaults are only slow, others leave a gap.

What the engine relies on, whatever the database:

- **`TryRecordDispatchAsync` is an idempotent insert.** Two callers recording the same `(runId, stepKey)` get
  exactly one `true`. This is what makes "dispatch many" safe.
- **What is said about a dispatch only counts for its own record** (the overloads with a `token`, since 2.2). Keep the token of `TryRecordDispatchAsync` and
  `StepRetry.DispatchToken` with the record, and let `AnnotateDispatchAsync` and `ReleaseDispatchAsync` with a token do nothing when it differs. The release also leaves a record
  alone that says the step was sent. `LeaseUnsentDispatchesAsync` returns the token of each record (`UnsentDispatch.DispatchToken`), and gives a new one only to a record without one.
  Otherwise a worker that is late can mark a retry as sent that the queue refused. Implement all of these or none.
- **A step that waits always has a record** (`RenewDispatchAsync`, since 2.2): one write puts the record of its next check in the place of the last one. Whoever finds no
  record sends the step as well.
- **A signal and the record that its step is to be sent are one write** (`IFlowSignalStore.DeliverSignalAsync` with a `dispatchToken`, since 2.2), if the signals are in the same
  database. Otherwise a process that ends in between leaves a step asleep whose signal has come.
- **Step leases (`TryAcquireStepLeaseAsync`) and claims (`TryClaimStepAsync`) are exclusive.** At most one
  worker holds a step at a time; a lease that is not renewed expires, so another worker can take a step
  whose worker died. What this means for a handler is [below](#what-a-handler-can-rely-on).
- **A run is completed, and a step is skipped, only while the reason holds** (`TryCompleteRunAsync`,
  `TryRecordSkippedStepAsync`, since 2.1). Both must serialise with `TryRetryStepAsync` of the same run, so that an
  operator's retry comes either before or after them.
- **The start of an attempt is fenced** (`TryRecordLeasedStepStartAsync`, since 2.2), as its outcome is: a worker whose lease was taken over can record neither.
- **A retry is one transaction** (`TryRetryStepAsync`, since 2.1): the step, the skips that followed from its failure, and the
  record that it is to be sent.
- **Status writes are durable before the call returns.** The continuation reads the frontier right after a
  step completes, on any replica.
- **Leases, claims and signals go by one clock.** Use the database server's clock to stamp and to compare them, not each host's.
  The deadline of a run is the exception: the engine sets it by the clock of its host, and hands the current time to
  `GetRunsDueToEndAsync(now)`. Compare with that value.
- **Nothing cascades.** Retention deletes every per-run table explicitly
  ([Observability — Retention](observability.md#data-retention)).

The library's own providers pass one shared contract suite (`tests/shared` in the repository). Run the same
scenarios against your store: concurrent dispatch of one step, two workers racing for one claim, a retry racing the
completion of its run (`RunTransitionStoreContract`), a parked step claimed twice (`ManifestPinStoreContract`), a lease that expires mid-step, a 500-iteration `ForEach`, and a restart with queued work.

### What a handler can rely on

**A step has one recorded outcome, but its handler can run more than once.** Two runs of it can also overlap for a while. This happens after a crash, when a host loses the
database and cannot renew its lease (the handler is not told, and goes on), and when the output cannot be saved. So give every system that a handler calls
a key that is the same each time: the run id and the step key (`RunId` + `step.Key`). A late attempt cannot change the recorded status, but it can still overwrite
the stored output.

This holds with every store and every runtime.

## Custom runtime

A runtime moves step work from the engine to a worker and back. It is three pieces.

### 1. `IStepDispatcher` — hand a step to the queue

`IMyQueue` stands for the client of your queue in these samples.

```csharp
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;

/// <summary>What the worker needs to rebuild the step.</summary>
public sealed record MyStepMessage(
    Guid FlowId, Guid RunId, string? PrincipalId, string StepKey, string StepType,
    DateTimeOffset ScheduledTime, int Index, Dictionary<string, object?> Inputs)
{
    public static MyStepMessage From(IExecutionContext context, IFlowDefinition flow, IStepInstance step) => new(
        flow.Id, context.RunId, context.PrincipalId, step.Key, step.Type,
        step.ScheduledTime, step.Index, new Dictionary<string, object?>(step.Inputs));
}

public interface IMyQueue
{
    /// <summary>Stores the message, delivers it after <paramref name="delay"/>, and returns its id.</summary>
    Task<string> SendAsync(MyStepMessage message, TimeSpan delay, CancellationToken ct);
}

public sealed class MyQueueStepDispatcher(IMyQueue queue) : IStepDispatcher
{
    // The id is shown on the dashboard.
    public async ValueTask<string?> EnqueueStepAsync(
        IExecutionContext context, IFlowDefinition flow, IStepInstance step, CancellationToken ct = default)
        => await queue.SendAsync(MyStepMessage.From(context, flow, step), TimeSpan.Zero, ct);

    // The same message, delivered later: the next look of a step that polls or waits.
    public async ValueTask<string?> ScheduleStepAsync(
        IExecutionContext context, IFlowDefinition flow, IStepInstance step, TimeSpan delay, CancellationToken ct = default)
        => await queue.SendAsync(MyStepMessage.From(context, flow, step), delay, ct);

    // true only when queued messages are lost on restart (an in-process queue). Startup recovery then
    // re-dispatches steps that were recorded as dispatched but never ran.
    public bool LosesQueuedStepsOnRestart => false;
}
```

- **Send all inputs.** The engine adds entries of its own to them, with names that begin with `__`.
- **Leave out the trigger payload and headers.** The engine reads them from the storage before each step.
- **Accept any delay.** A step that waits for a signal without a timeout is looked at again after 24 hours. If your queue cannot wait
  that long, deliver earlier and send the message again with the rest of the time.
- **At-least-once delivery is enough.** The engine deduplicates: a duplicate message for a step that another
  worker holds, or that already finished, exits without running the handler.
- **Do not swallow a failed send.** Throw. The engine then releases the step's dispatch record, so the step is
  dispatched again (by the next continuation or by recovery) instead of being marked as queued when it is not.
  If your send can hang, give it a timeout: a dispatch that never returns is re-sent by the unsent-dispatch
  sweep after `FlowRunControlOptions.UnsentDispatchTimeout`.
- **Carry the trace context** (`Activity.Current`) in the message if your queue supports headers, so a run is
  one trace across workers.

### 2. A worker — run the step

For each message, create a DI scope, find the flow in `FlowRegistry`, rebuild the `IExecutionContext` and `IStepInstance` (the public
`ExecutionContext` and `StepInstance` types), and call the engine:

```csharp
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;

public sealed class MyQueueStepRunner(IServiceScopeFactory scopes, FlowRegistry flows)
{
    /// <summary>Runs one step. Acknowledge the message when this returns; when it throws, have it delivered again.</summary>
    public async Task HandleAsync(MyStepMessage message, string messageId, CancellationToken stoppingToken)
    {
        if (!flows.TryGetFlow(message.FlowId, out var flow))
        {
            // Another host may have it, for example the newer one of a rolling deploy. Never acknowledge the message here.
            throw new InvalidOperationException($"Flow {message.FlowId} is not registered on this host.");
        }

        var context = new FlowOrchestrator.Core.Execution.ExecutionContext
        {
            RunId = message.RunId,
            PrincipalId = message.PrincipalId,
            JobId = messageId
        };
        var step = new StepInstance(message.StepKey, message.StepType)
        {
            RunId = message.RunId,
            PrincipalId = message.PrincipalId,
            ScheduledTime = message.ScheduledTime,
            Index = message.Index,
            Inputs = message.Inputs
        };

        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IFlowOrchestrator>().RunStepAsync(context, flow, step, stoppingToken);
    }
}
```

- **Do not drop a message whose flow this host does not know.** The step is recorded as sent, so nothing sends it again, and its run
  stays `Running` for ever. Let the queue deliver it again, after a delay.
- **One scope per step.** `IExecutionContextAccessor` and handler dependencies are scoped.
- **Set `context.JobId`** to the message id, so the dashboard can link each attempt to the queue. A message that is delivered again
  keeps its id: that is how the engine knows that it is the same one.
- **Acknowledge after the call, not before.** If the worker dies mid-step, the message is redelivered (or the
  lease expires) and the step runs again on a live worker. Handlers are written to be re-runnable.
- **Stop cleanly.** On shutdown, stop taking messages and let in-flight `RunStepAsync` calls finish within the
  host's shutdown timeout; anything cut off is recovered through its lease.

### 3. Cron triggers — `IRecurringTriggerDispatcher` and `IRecurringTriggerInspector`

`IRecurringTriggerDispatcher` registers, updates and removes a flow's cron schedule, and fires a trigger on
demand (`TriggerOnce`, `EnqueueTriggerAsync`). `RegisterOrUpdate` throws `ArgumentException` for an expression that it cannot
parse, and leaves the job as it was. `IRecurringTriggerInspector.GetJobsAsync()` lists the schedules for the dashboard.

Make each firing happen **once across replicas**: use the queue's single delivery or a lock in your store. When a schedule fires,
`IFlowOrchestrator.TriggerByScheduleAsync(flowId, triggerKey, jobId)` starts a run. Each call starts a run of its own, so a message that is
delivered twice starts two. If your queue can do that, use an idempotency key for the tick, as the Hangfire and Service Bus runtimes do:

```csharp
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;

public sealed class MyQueueTickRunner(IServiceScopeFactory scopes, FlowRegistry flows, FlowRunControlOptions runControl)
{
    public async Task HandleAsync(Guid flowId, string triggerKey, DateTimeOffset scheduledFor, string messageId)
    {
        if (!flows.TryGetFlow(flowId, out var flow)
            || !flow.Manifest.Triggers.TryGetValue(triggerKey, out var trigger) || trigger.Type != TriggerType.Cron)
        {
            return; // Removed from the code, or this host is older than the deploy that added it: no run.
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [runControl.IdempotencyHeaderName] = $"{flowId}:{triggerKey}:{scheduledFor.UtcDateTime:O}"
        };
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IFlowOrchestrator>().TriggerAsync(new TriggerContext
        {
            Flow = flow,
            Trigger = new Trigger(triggerKey, "Cron", null, headers),
            JobId = messageId
        });
    }
}
```

Leave `TriggerContext.RunId` empty. The engine makes the id, and closes the run when the trigger fails before its first step.

`AddFlowOrchestrator` registers the runtime-agnostic `IRecurringTriggerSync`, which computes each flow's
effective cron (manifest or persisted override) and calls your dispatcher.

### Registering the runtime

Register all three before `AddFlowOrchestrator` validates the configuration. It throws when the `IStepDispatcher` or the
`IRecurringTriggerDispatcher` is missing. It does not look for the `IRecurringTriggerInspector`; the dashboard needs that one.

`MyQueueCronHub` implements both cron interfaces, and `MyQueueWorker` is a `BackgroundService` that reads the queue and calls the two classes above.

```csharp
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using Microsoft.Extensions.DependencyInjection.Extensions;

public static class MyQueueRuntimeExtensions
{
    public static FlowOrchestratorBuilder UseMyQueueRuntime(this FlowOrchestratorBuilder builder)
    {
        builder.Services.TryAddSingleton<IStepDispatcher, MyQueueStepDispatcher>();
        builder.Services.TryAddSingleton<MyQueueStepRunner>();
        builder.Services.TryAddSingleton<MyQueueTickRunner>();
        builder.Services.TryAddSingleton<MyQueueCronHub>();
        builder.Services.TryAddSingleton<IRecurringTriggerDispatcher>(sp => sp.GetRequiredService<MyQueueCronHub>());
        builder.Services.TryAddSingleton<IRecurringTriggerInspector>(sp => sp.GetRequiredService<MyQueueCronHub>());
        builder.Services.AddHostedService<MyQueueWorker>();
        builder.Servers.RuntimeName ??= "MyQueue";   // shown on the Servers page
        return builder;
    }
}

// Program.cs
builder.Services.AddSingleton<IMyQueue, MyQueue>();   // your client
builder.Services.AddFlowOrchestrator(options =>
{
    options.UseSqlServer(connectionString);
    options.UseMyQueueRuntime();
    options.AddFlow<OrderFulfillmentFlow>();
});
```

The `FlowOrchestrator.InMemory` (`UseInMemoryRuntime`) and `FlowOrchestrator.ServiceBus`
(`UseAzureServiceBusRuntime`) packages are complete examples of both shapes: an in-process queue that loses
messages on restart, and a durable broker with scheduled delivery.

## Compatibility

The interfaces on this page are public API. Within 2.x they only gain members, and a new member ships with a
default implementation, so a store or runtime written against 2.0 keeps compiling. **For a store that is not always enough:** some defaults
lose work in rare cases, for example a retry or a signal, because the interface alone cannot do better. After each upgrade, compare your store with
[the table of these members](storage.md#members-with-default-implementations--override-them). See also the
[Support and Release Policy](support-policy.md).
