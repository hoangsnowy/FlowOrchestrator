# Polling Steps

The polling pattern lets a step wait for an external system to reach a desired state without holding a thread. Instead of sleeping in a loop, the step returns `StepStatus.Pending` and the runtime reschedules the job after a configurable delay via `IStepDispatcher.ScheduleStepAsync`.

## The Problem

Blocking a thread while waiting for an external API is expensive and ties up worker threads. With polling, each check-in is a short-lived execution that re-schedules itself via the runtime adapter:

```
Attempt 1 → response: { "status": "processing" } → Pending → wait 10s
Attempt 2 → response: { "status": "processing" } → Pending → wait 10s
Attempt 3 → response: { "status": "accepted"   } → Succeeded → continue
```

## PollableStepHandler\<TInput\>

Extend this abstract base class instead of `IStepHandler<T>` directly:

```csharp
public sealed class CheckJobStatusHandler
    : PollableStepHandler<CheckJobStatusInput>
{
    private readonly HttpClient _http;

    public CheckJobStatusHandler(IHttpClientFactory factory)
        => _http = factory.CreateClient("ExternalApi");

    protected override async ValueTask<(JsonElement Result, bool IsJson)> FetchAsync(
        IExecutionContext ctx,
        IFlowDefinition flow,
        IStepInstance<CheckJobStatusInput> step)
    {
        using var response = await _http.GetAsync($"/jobs/{step.Inputs.JobId}");
        if (step.Inputs.PollEnabled && (int)response.StatusCode >= 500)
        {
            // The other system is not available for the moment: an empty result meets no condition, so the step polls again.
            return (JsonSerializer.SerializeToElement<object?>(null), true);
        }

        response.EnsureSuccessStatusCode();   // anything else, such as a 404, fails the step

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        return (doc.RootElement.Clone(), true);
    }
}
```

> [!IMPORTANT]
> **An exception from `FetchAsync` ends the polling and fails the step,** however much of the timeout is left, and nothing retries it by itself. Catch the failures that you expect to pass, such as a timeout or a `503`, and return an empty result as in the sample.

The base class manages:
- Poll start time tracking across reschedules
- Attempt counting
- Condition evaluation against the response
- Timeout enforcement
- Returning `StepStatus.Pending` with `DelayNextStep` — the engine then calls `IStepDispatcher.ScheduleStepAsync(delay)` to run the step again via the active runtime adapter
- Guarding `pollConditionPath` against non-JSON responses — return `IsJson: false` from `FetchAsync` when the body could not be parsed as JSON. If a `pollConditionPath` is configured the step fails immediately with `Polling with 'pollConditionPath' requires a JSON response body.` instead of polling to timeout; with no condition path the raw result is used as-is.

## Input Class

Your input class must implement `IPollableInput`:

```csharp
public sealed class CheckJobStatusInput : IPollableInput
{
    // Your custom fields
    public string? JobId { get; set; }

    // --- Required by IPollableInput ---
    [JsonPropertyName("pollEnabled")]
    public bool PollEnabled { get; set; } = true;

    [JsonPropertyName("pollIntervalSeconds")]
    public int PollIntervalSeconds { get; set; } = 10;

    [JsonPropertyName("pollTimeoutSeconds")]
    public int PollTimeoutSeconds { get; set; } = 120;

    [JsonPropertyName("pollMinAttempts")]
    public int PollMinAttempts { get; set; } = 1;

    [JsonPropertyName("pollConditionPath")]
    public string? PollConditionPath { get; set; }

    [JsonPropertyName("pollConditionEquals")]
    public object? PollConditionEquals { get; set; }

    // Internal state — managed by PollableStepHandler, persisted between attempts
    [JsonPropertyName("pollStartedAtUtc")]
    public string? PollStartedAtUtc { get; set; }

    [JsonPropertyName("pollAttempt")]
    public int? PollAttempt { get; set; }
}
```

> [!NOTE]
> Step inputs are round-tripped through `System.Text.Json` between execution attempts (across rescheduled jobs or channel messages) using Web defaults — camelCase on write, case-insensitive matching on read — so `[JsonPropertyName]` is **optional**: `PollStartedAtUtc` survives as `pollStartedAtUtc` without it. Add the attribute only when you want an explicit wire name; `CallExternalApiStepInput` of the [sample app](https://github.com/hoangsnowy/FlowOrchestrator/tree/main/samples/FlowOrchestrator.SampleApp) uses `__pollStartedAtUtc` / `__pollAttempt` to keep internal poll state visually distinct from user inputs.

## Polling Configuration (Manifest Inputs)

Configure polling behaviour in `StepMetadata.Inputs`.

**The defaults come from your input class,** not from the library. The table shows those of the class above. A class that declares the properties without a value has `PollEnabled = false`, and its step succeeds with the first response, whatever is in it.

| Input Key | Type | Default in the class above | Description |
|---|---|---|---|
| `pollEnabled` | `bool` | `true` | When `false`, `FetchAsync` runs once and the result is returned directly |
| `pollIntervalSeconds` | `int` | `10` | Seconds between poll attempts. On Hangfire the time is longer, see [below](#how-exact-the-interval-is) |
| `pollTimeoutSeconds` | `int` | `120` | Total time before the step fails with `StepStatus.Failed` and reason `Polling timed out after {n} seconds.` |
| `pollMinAttempts` | `int` | `1` | Minimum number of attempts before a positive condition is accepted |
| `pollConditionPath` | `string?` | — | Dot-notation JSON path evaluated against the response |
| `pollConditionEquals` | `object?` | — | Expected value at the path. Compared by case-insensitive string equality after normalisation, so `"accepted"`, `42` and `true` all work. If omitted, any non-empty value at the path succeeds. |

```csharp
["check_job"] = new StepMetadata
{
    Type = "CheckJobStatus",
    Inputs = new Dictionary<string, object?>
    {
        ["jobId"]               = "@triggerBody()?.jobId",
        ["pollEnabled"]         = true,
        ["pollIntervalSeconds"] = 15,
        ["pollTimeoutSeconds"]  = 300,
        ["pollMinAttempts"]     = 2,
        ["pollConditionPath"]   = "status",
        ["pollConditionEquals"] = "accepted"
    }
}
```

### How exact the interval is

| Runtime | Next attempt |
|---|---|
| Hangfire | After the interval, **plus up to 15 seconds**. Hangfire looks for delayed jobs every `BackgroundJobServerOptions.SchedulePollingInterval`, 15 seconds by default |
| InMemory, Azure Service Bus | After the interval, as soon as the runtime is free to take the step |

With an interval of 10 seconds, a step on Hangfire polls about every 15 seconds. To get shorter intervals, lower the setting for the whole server:

```csharp
builder.Services.AddHangfireServer(o => o.SchedulePollingInterval = TimeSpan.FromSeconds(5));
```

It applies to all delayed and recurring jobs of the application, and costs a few queries per server each time.

## Condition Evaluation

Given a response `{ "id": 1, "status": "accepted" }`:

- `pollConditionPath = "status"`, `pollConditionEquals = "accepted"` → **matches** when `status == "accepted"`
- `pollConditionPath = "id"` (no `pollConditionEquals`) → **matches** when the value at the path is present and non-empty. Any number (including `0`) and any boolean (including `false`) count as a match; only `null`, blank strings, empty arrays and empty objects do not. Use `pollConditionEquals` when you need to exclude `0` / `false`.
- No `pollConditionPath` → the whole response payload is tested for non-empty content; a `null`, `{}`, `[]` or blank-string body does **not** satisfy the condition and polling continues until the timeout.

Nested paths work: `pollConditionPath = "result.state"` evaluates `response.result.state`.

## Timeout Behaviour

If the elapsed time since the first poll attempt exceeds `pollTimeoutSeconds`, the step fails with:

```
StepStatus.Failed
FailedReason: "Polling timed out after 120 seconds."
```

Values are clamped before use: `pollIntervalSeconds` has a floor of 1 s, `pollMinAttempts` a floor of 1, and `pollTimeoutSeconds` is raised to at least `pollIntervalSeconds` — a timeout shorter than one interval is silently promoted to one interval, and the failure message reports the clamped value.

The timeout is checked after each attempt, so the step fails with the first attempt after the deadline.

From the dashboard you can retry the step, which resets the poll clock and starts fresh.

## Disabling Polling

Set `pollEnabled = false` to make a one-shot call. (`CallExternalApi`, here and in the next example, is a step of the sample app. It is not part of the packages.)

```csharp
["fetch_config"] = new StepMetadata
{
    Type = "CallExternalApi",
    Inputs = new Dictionary<string, object?>
    {
        ["path"]        = "/config",
        ["pollEnabled"] = false   // single HTTP call, no retry loop
    }
}
```

## Example: OrderFulfillment WMS Integration

```csharp
// From OrderFulfillmentFlow:
["submit_to_wms"] = new StepMetadata
{
    Type = "CallExternalApi",
    RunAfter = new RunAfterCollection { ["fetch_orders"] = [StepStatus.Succeeded] },
    Inputs = new Dictionary<string, object?>
    {
        ["method"]              = "GET",
        ["path"]                = "/posts/1",
        ["pollEnabled"]         = true,
        ["pollIntervalSeconds"] = 10,
        ["pollTimeoutSeconds"]  = 120,
        ["pollConditionPath"]   = "id"   // succeeds when response.id is non-empty
    }
}
```

`CallExternalApiStep` extends `PollableStepHandler<CallExternalApiStepInput>` and calls the configured HTTP endpoint on each attempt. Polling completes as soon as `response.id` resolves to a non-empty value, and the next step runs.
