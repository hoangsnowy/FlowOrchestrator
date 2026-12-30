# Step Handlers

A step handler is a class that performs the work for one step in a flow. Each handler is registered by name, and the manifest references that name in `StepMetadata.Type`. The samples on this page use these namespaces:

```csharp
using FlowOrchestrator.Core.Abstractions;    // IFlowDefinition, StepStatus
using FlowOrchestrator.Core.Configuration;   // AddStepHandler()
using FlowOrchestrator.Core.Execution;       // IStepHandler<T>, IExecutionContext, StepResult<T>
using FlowOrchestrator.Core.Storage;         // IOutputsRepository
```

## The IStepHandler Contract

```csharp
public interface IStepHandler<TInput>
{
    ValueTask<object?> ExecuteAsync(
        IExecutionContext ctx,
        IFlowDefinition flow,
        IStepInstance<TInput> step);
}
```

The method receives:

| Parameter | Type | Description |
|---|---|---|
| `ctx` | `IExecutionContext` | Run-scoped context: `RunId`, `PrincipalId`, `TriggerData`, `TriggerHeaders`, `JobId`. `PrincipalId` is the user who started the run from the dashboard, and is not always there: see [Core Concepts](core-concepts.md#iexecutioncontext) |
| `flow` | `IFlowDefinition` | The flow definition being executed |
| `step` | `IStepInstance<TInput>` | The deserialized step inputs and metadata |

Return `object?` — whatever you return is serialized to JSON and stored as the step output.

## Defining an Input Class

Input properties map directly to keys in `StepMetadata.Inputs`. FlowOrchestrator deserializes the resolved inputs (after expression evaluation) into your input class before calling `ExecuteAsync`.

```csharp
public sealed class SendEmailInput
{
    public string? To { get; set; }
    public string? Subject { get; set; }
    public int? Attempts { get; set; }      // null when the input is missing
    public object? Body { get; set; }       // any JSON value; from an expression it is a JsonElement
}
```

Give a property the type that you need: values from expressions are converted like literals. Use `object?` only when the type is not known in advance. A value that cannot be converted fails the step.

> [!WARNING]
> Texts with numbers are read with the invariant culture. The point is the decimal separator, and the comma is only a thousands separator: `"12.50"` becomes `12.5`, but `"12,50"` becomes `1250`. Send amounts as JSON numbers, or with a point.

See [Expressions](expressions.md#receiving-expressions-in-handlers) for more about types, and for the [inputs in which expressions are evaluated](expressions.md#where-expressions-are-evaluated).

## Minimal Handler Example

```csharp
public sealed class LogMessageHandler : IStepHandler<LogMessageInput>
{
    private readonly ILogger<LogMessageHandler> _logger;

    public LogMessageHandler(ILogger<LogMessageHandler> logger) => _logger = logger;

    public ValueTask<object?> ExecuteAsync(
        IExecutionContext ctx,
        IFlowDefinition flow,
        IStepInstance<LogMessageInput> step)
    {
        var msg = step.Inputs.Message ?? step.Key;

        _logger.LogInformation(
            "[Flow {RunId}] {Step}: {Message}",
            ctx.RunId, step.Key, msg);

        return ValueTask.FromResult<object?>(new { Logged = msg });
    }
}

public sealed class LogMessageInput
{
    public string? Message { get; set; }
}
```

## Registration

Register handlers in `Program.cs` or a startup extension. The string name must be the one in `StepMetadata.Type`; upper and lower case do not matter. When two handlers have the same name, the first one is used.

```csharp
builder.Services.AddStepHandler<LogMessageHandler>("LogMessage");
builder.Services.AddStepHandler<SendEmailHandler>("SendEmail");
builder.Services.AddStepHandler<QueryDatabaseHandler>("QueryDatabase");
```

Handlers are resolved from DI per-job execution, so they can receive constructor-injected services (`ILogger`, `HttpClient`, `DbConnectionFactory`, etc.).

**Register the handlers on every host that runs steps.** When the type of a step has no handler:

- The host logs a warning when it starts (EventId 5036) that names the flow and the missing types. It starts all the same, because a host that only shows the dashboard does not need the handlers.
- The step **fails** with `No handler registered for type '…'` (EventId 2002, Error). After you have deployed the handler, you can retry the step from the dashboard.

For flows that are [pinned](manifest-pinning.md), a missing handler stops the host at startup.

## Returning Typed Output

Return a plain object or a `StepResult<T>` to explicitly control status and downstream availability:

```csharp
// Plain object — status is inferred as Succeeded
return new { OrderId = orderId, Status = "Validated" };

// Explicit StepResult — gives you control over Key, Status, and failure reason
return new StepResult<OrderResult>
{
    Key = step.Key,
    Value = new OrderResult { OrderId = orderId, Approved = true }
};

// Explicit failure
return new StepResult<OrderResult>
{
    Key = step.Key,
    Status = StepStatus.Failed,
    FailedReason = $"Order {orderId} rejected: insufficient inventory"
};
```

| Status | Meaning |
|---|---|
| `Succeeded` | The default. The steps after this one can run. |
| `Failed` | The step failed, for the reason in `FailedReason`. |
| `Skipped` | The handler decided that there is nothing to do. The steps after this one follow their `RunAfter`. |
| `Pending` | Run this step again after `DelayNextStep` (10 seconds when it is not set). See [Polling Steps](polling.md). |

> [!IMPORTANT]
> Never return `StepStatus.Running`. It is reserved for `ForEach`, and the step is recorded as `Failed` (since 2.4.1; before, the step did not end, and the run stayed `Running`). Return `Pending` when the work is not finished yet.

## Errors and Retries

An exception in a handler fails the step, with the exception as the reason. **There is no automatic retry**, on any runtime: a failed step stays `Failed` until somebody retries it from the dashboard or its API.

Handle short failures, such as a timeout of an API, inside the handler, for example with the resilience handlers of `HttpClient`. To wait for a longer time, return `Pending`.

There is also no time limit for a step: a handler that hangs keeps its step `Running`, and the timeout of a run does not interrupt it. Set timeouts in the handler.

> [!IMPORTANT]
> **A step has one recorded outcome, but its handler can run more than once, and two runs of it can overlap for a while:** after a crash, when a host loses the database and cannot
> renew its hold on the step (the first handler is not told, and goes on), or when the output cannot be saved. Give the system that you call a key that is the same each time, such as `RunId` + `step.Key`, so that it
> recognises a repeated request.

## Reading Upstream Outputs

Downstream handlers can read outputs from any previous step in the same run using `IOutputsRepository`:

```csharp
public sealed class SaveResultInput
{
    public string FetchStepKey { get; set; } = "fetch_orders";
}

public sealed class SaveResultHandler : IStepHandler<SaveResultInput>
{
    private readonly IOutputsRepository _outputs;

    public SaveResultHandler(IOutputsRepository outputs) => _outputs = outputs;

    public async ValueTask<object?> ExecuteAsync(
        IExecutionContext ctx,
        IFlowDefinition flow,
        IStepInstance<SaveResultInput> step)
    {
        // Read the output of a previous step by its step key, deserialised to a CLR type
        var orders = await _outputs.GetStepOutputAsync<List<Order>>(
            ctx.RunId, step.Inputs.FetchStepKey);

        if (orders is null)
            throw new InvalidOperationException("Upstream step output not found.");

        // ... save logic
        return new { Saved = orders.Count };
    }
}
```

(The non-generic `GetStepOutputAsync(runId, stepKey)` returns `object?` holding a boxed `JsonElement`; the generic extension in `OutputsRepositoryTypedExtensions` does the conversion for you.)

## Accessing Execution Context from DI

If your handler calls a service that needs the run context (e.g., an audit logger), inject `IExecutionContextAccessor`:

```csharp
public sealed class AuditLogger
{
    private readonly IExecutionContextAccessor _accessor;

    public AuditLogger(IExecutionContextAccessor accessor) => _accessor = accessor;

    public void Log(string action)
    {
        var runId = _accessor.CurrentContext?.RunId;
        // ...
    }
}
```

Register such a service as scoped or transient, not as a singleton: the accessor belongs to the scope of one step.

```csharp
builder.Services.AddScoped<AuditLogger>();
```

## Cancellation Semantics

Cancellation is a **run-level latch checked by the engine at step boundaries**, not a token handed to your handler. `IExecutionContext` carries no `CancellationToken`, and `IStepHandler.ExecuteAsync` receives no token parameter.

When a run is cancelled (or times out), `RunStepAsync` resolves the run-control state *before* invoking the handler. If the run is `Cancelled` or `TimedOut`, the engine records that step as `Skipped`, completes the run with the terminal status, and returns without calling the handler at all.

The consequence: **a handler that is already executing runs to completion.** Cancellation takes effect at the *next* step boundary. If a handler performs long-running work that must be interruptible, give it its own timeout (e.g. an `HttpClient.Timeout` or a `CancellationTokenSource` you create inside the handler) rather than relying on the engine.

## Polling Handlers

For steps that need to wait for an external system, use `PollableStepHandler<T>` instead of `IStepHandler<T>` directly. See [Polling Steps](polling.md).
