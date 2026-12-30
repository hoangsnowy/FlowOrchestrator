# Testing flows with `FlowOrchestrator.Testing`

`FlowOrchestrator.Testing` is a lightweight in-process helper that lets you write integration tests for your flows without spinning up ASP.NET, Hangfire, or a real database. A single `FlowTestHost.For<TFlow>()…BuildAsync()` call wires up the in-memory storage and runtime, registers your handlers, and returns a host you can trigger and assert on.

```csharp
await using var host = await FlowTestHost.For<MyFlow>()
    .WithHandler<MyHandler>("MyStep")
    .BuildAsync();

var result = await host.TriggerAsync(body: new { orderId = "ord_123" });

Assert.Equal(RunStatus.Succeeded, result.Status);
Assert.Equal(StepStatus.Succeeded, result.Steps["my_step"].Status);
```

## Install

```bash
dotnet add package FlowOrchestrator.Testing
```

The package depends on `FlowOrchestrator.Core` and `FlowOrchestrator.InMemory`, so you don't need to add those separately. It has no Hangfire dependency — the test host runs entirely on the in-memory runtime. It's framework-agnostic — use it from xUnit, NUnit, MSTest, or anything else.

## Builder API

Every `With*` call returns the same builder for chaining; `BuildAsync()` returns a started host.

| Method | Purpose |
|---|---|
| `WithHandler<THandler>("StepType")` | Registers a step handler the same way `services.AddStepHandler<T>()` does. |
| `WithService<TService>(instance)` | Registers a fake or pre-built singleton (e.g. an `IOrderRepository` test double). |
| `WithService<TService, TImpl>()` | Registers a singleton implementation resolved from DI. |
| `WithLogging(builder => ...)` | Configures the logging pipeline (defaults to silent). |
| `WithSystemClock(now)` | Freezes the clock used by the in-memory cron dispatcher. |
| `WithFastPolling(maxDelay = null)` | Caps polling reschedule delays so a 30s manifest interval collapses to ~100ms in tests. Only the delay changes: the claim guard and every store behaviour stay those of production. |
| `WithCustomConfiguration(opts => ...)` | Escape hatch for advanced `FlowOrchestratorBuilder` tweaks. |

## Triggering a run

```csharp
// Manual trigger (default)
var result = await host.TriggerAsync(
    triggerKey: "manual",
    body: new { orderId = "ord_123" },
    headers: new Dictionary<string, string> { ["X-Correlation-Id"] = "abc" },
    timeout: TimeSpan.FromSeconds(10));

// Webhook trigger — sugar over TriggerAsync with type = "Webhook"
var webhookResult = await host.TriggerWebhookAsync(
    slug: "webhook",   // the key of the trigger in the manifest
    body: new { orderId = "ord_123" },
    headers: new Dictionary<string, string> { ["X-Request-Id"] = "req-1" });
```

`TriggerWebhookAsync` drops the headers the dashboard webhook endpoint never captures — `Authorization`,
`Cookie`, `Set-Cookie`, `X-Webhook-Key`, `Proxy-Authorization` and the transport headers
(`TriggerHeaderPolicy`) — so `@triggerHeaders()` sees what a production run would.

In spite of its name, `slug` is the **key** of the trigger in the manifest, not its `webhookSlug`. The call goes straight to the
engine: it does not look the slug up, and the secret, the signature and the other checks of the endpoint are not part of it. A key
that the manifest does not have is not refused either, so a typing error does not fail the test.

The host polls `IFlowRunStore` until the run reaches a terminal status or `timeout` elapses. The default timeout is 30 seconds. `result.TimedOut` is `true` when the timeout fired before completion.

## Result API

```csharp
var result = await host.TriggerAsync();

Guid runId = result.RunId;              // the id that the engine assigned
RunStatus status = result.Status;       // Succeeded, Failed, Cancelled, TimedOut, Skipped or Running
                                        // (Skipped: every leaf step was skipped, e.g. by a false When clause)
TimeSpan waited = result.Duration;      // how long TriggerAsync waited
bool gaveUp = result.TimedOut;          // true when the timeout of the test host passed (the run may still be in flight)
var timeline = result.Events;           // run and step started, completed, failed, pending, skipped; derived from the step attempts

var step = result.Steps["my_step"];
StepStatus stepStatus = step.Status;    // how the step ended
JsonElement output = step.Output;       // what the handler returned
JsonElement inputs = step.Inputs;       // the inputs after expressions were resolved
string? reason = step.FailureReason;    // the text of the exception when it failed
int attempts = result.AttemptCount("my_step");   // all attempts, with retries
```

## Patterns

### 1. Happy path

```csharp
[Fact]
public async Task OrderFulfillment_succeeds_for_valid_order()
{
    await using var host = await FlowTestHost.For<OrderFulfillmentFlow>()
        .WithHandler<FetchOrdersHandler>("FetchOrders")
        .WithHandler<SubmitToWmsHandler>("SubmitToWms")
        .WithService<IOrderRepository>(new FakeOrderRepository())
        .BuildAsync();

    var result = await host.TriggerAsync(body: new { orderId = "ord_123" });

    Assert.Equal(RunStatus.Succeeded, result.Status);
    Assert.Equal(StepStatus.Succeeded, result.Steps["submit_to_wms"].Status);
}
```

### 2. Failure path — exception is captured, not thrown

A handler that throws does **not** propagate the exception out of `TriggerAsync`. The engine catches it, records the step as `Failed`, and the run as `Failed`. Assert on the result:

```csharp
[Fact]
public async Task Order_with_invalid_total_marks_run_Failed()
{
    await using var host = await FlowTestHost.For<MyFlow>()
        .WithHandler<ThrowingHandler>("MyStep")
        .BuildAsync();

    var result = await host.TriggerAsync();

    Assert.Equal(RunStatus.Failed, result.Status);
    Assert.Contains("expected reason", result.Steps["my_step"].FailureReason!);
}
```

### 3. Manual retry

The engine does not auto-retry on failure. Trigger, observe the failure, then call `IFlowOrchestrator.RetryStepAsync` to re-run the `Failed` step. The call only dispatches the new attempt (it returns a `StepRetryResult`), so wait for the run afterwards:

```csharp
using var scope = host.Services.CreateScope();
var orchestrator = scope.ServiceProvider.GetRequiredService<IFlowOrchestrator>();

var first = await host.TriggerAsync();
Assert.Equal(RunStatus.Failed, first.Status);

await orchestrator.RetryStepAsync(new MyFlow().Id, first.RunId, "flaky_step");
var second = await host.WaitForRunAsync(first.RunId, TimeSpan.FromSeconds(30));

Assert.Equal(2, second.AttemptCount("flaky_step"));
Assert.Equal(RunStatus.Succeeded, second.Status);
```

### 4. Polling — collapse manifest interval to ~100ms

`PollableStepHandler<T>` reads `pollIntervalSeconds` from the manifest input. Without help, a `pollIntervalSeconds = 30` in production becomes a 30-second wait per attempt in tests. `WithFastPolling()` clamps the dispatcher's reschedule delay so attempts run back-to-back:

```csharp
await using var host = await FlowTestHost.For<MyPollingFlow>()
    .WithHandler<MyPollingHandler>("MyPolling")
    .WithFastPolling()                      // 30s manifest → ~100ms in tests
    .BuildAsync();

var result = await host.TriggerAsync();

Assert.Equal(RunStatus.Succeeded, result.Status);
```

You can pass a custom cap: `WithFastPolling(TimeSpan.FromMilliseconds(50))`.

> `WithFastPolling()` shortens every delay after which a step is sent again, also that of a `WaitForSignal` step that checks its deadline. Everything else is as in production.

### 5. Cron — freeze the clock and fast-forward

Let a handler of the test say when the job has fired:

```csharp
public sealed class SignallingHandler(TaskCompletionSource fired) : IStepHandler
{
    public ValueTask<object?> ExecuteAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step)
    {
        fired.TrySetResult();
        return ValueTask.FromResult<object?>(null);
    }
}
```

```csharp
var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

await using var host = await FlowTestHost.For<HelloWorldFlow>()   // cronExpression = "*/1 * * * *"
    .WithService(fired)
    .WithHandler<SignallingHandler>("LogMessage")
    .WithSystemClock(new DateTimeOffset(2026, 4, 30, 10, 0, 0, TimeSpan.Zero))
    .BuildAsync();

await host.FastForwardAsync(TimeSpan.FromMinutes(1));

await fired.Task.WaitAsync(TimeSpan.FromSeconds(30));
```

> The in-memory cron dispatcher polls every real second. `FastForwardAsync` advances the frozen clock instantly, but the job fires at the next tick, up to a second later.

### 6. Substituting external HTTP calls

Give the step an `IHttpClientFactory` whose clients answer from the test. No package is needed for that:

```csharp
public sealed class StubHttpClientFactory(string json) : HttpMessageHandler, IHttpClientFactory
{
    public HttpClient CreateClient(string name)
        => new(this, disposeHandler: false) { BaseAddress = new Uri("https://api.example.com") };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
}
```

```csharp
await using var host = await FlowTestHost.For<MyFlow>()
    .WithHandler<CallExternalApiStep>("CallExternalApi")
    .WithService<IHttpClientFactory>(new StubHttpClientFactory("{\"id\":1}"))
    .BuildAsync();
```

### 7. A deploy while a run is in flight

What does the next version of a flow do to the runs that are waiting? Start a run, stop at the step where it waits, and deploy the new version over the same stores.
Both versions are flow classes with the same `Id`:

```csharp
await using var before = await FlowTestHost.For<OrderFlowV1>()
    .WithHandler<ChargeHandler>("Charge")
    .WithCustomConfiguration(o => o.UseManifestPinning(pin => pin.PinAll()))   // or without, to see what an unpinned run does
    .BuildAsync();

var runId = await before.StartRunAsync(body: new { orderId = "ord_123" });
await before.WaitForStepAsync(runId, "approve", StepStatus.Pending);

await using var after = await before.DeployAsync<OrderFlowV2>(host => host
    .WithHandler<ChargeHandler>("Charge")
    .WithCustomConfiguration(o => o.UseManifestPinning(pin => pin.PinAll())));

await after.SignalAsync(runId, "approved", new { by = "ann" });
var result = await after.WaitForRunAsync(runId, TimeSpan.FromSeconds(30));

Assert.Equal(StepStatus.Succeeded, result.Steps["charge"].Status);
```

`DeployAsync` stops the first host, as a deploy does. Nothing but the stores and a frozen clock is carried over (`WithSystemClock` on the new host moves that clock on), so register the handlers again: leaving one out is
how you find out what a missing handler does. The step of an unpinned run fails, and that of a pinned run is parked. A host that pins a flow needs the handlers of its own version to start. `StartRunAsync`, `WaitForStepAsync` and `SignalAsync` are useful without a deploy, too.

## Anti-pattern: real `pollIntervalSeconds` in tests

Don't rely on production poll intervals (10s+) in tests — they make every test slow and flaky. Always pair pollable flows with `WithFastPolling()`. If you genuinely need to assert behaviour over real time, write a separate slow-test category and tag it accordingly.

## Disposal

`FlowTestHost<TFlow>` is `IAsyncDisposable`. Use `await using` to guarantee the host stops cleanly between tests:

```csharp
await using var host = await FlowTestHost.For<MyFlow>().BuildAsync();
```

After disposal, calls to `TriggerAsync` throw `ObjectDisposedException`.
