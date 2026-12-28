# FlowOrchestrator

**Code-first DAG orchestration for .NET. Runs on Hangfire, in-process, or Azure Service Bus.**

[![CI](https://img.shields.io/github/actions/workflow/status/hoangsnowy/FlowOrchestrator/ci.yml?branch=main&label=CI)](https://github.com/hoangsnowy/FlowOrchestrator/actions/workflows/ci.yml)
[![CodeQL](https://img.shields.io/github/actions/workflow/status/hoangsnowy/FlowOrchestrator/codeql.yml?branch=main&label=CodeQL)](https://github.com/hoangsnowy/FlowOrchestrator/actions/workflows/codeql.yml)
[![Tests](https://img.shields.io/badge/tests-1722%20unit%20%C2%B7%201170%20integration%20%C2%B7%20168%20regression%20%C2%B7%2036%20e2e-brightgreen)](https://github.com/hoangsnowy/FlowOrchestrator/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/FlowOrchestrator.Core?label=NuGet)](https://www.nuget.org/packages/FlowOrchestrator.Core)
[![Downloads](https://img.shields.io/nuget/dt/FlowOrchestrator.Core)](https://www.nuget.org/packages/FlowOrchestrator.Core)
[![.NET](https://img.shields.io/badge/.NET-10.0%20%7C%2011.0-512BD4)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/github/license/hoangsnowy/FlowOrchestrator)](LICENSE)
[![Last Commit](https://img.shields.io/github/last-commit/hoangsnowy/FlowOrchestrator)](https://github.com/hoangsnowy/FlowOrchestrator/commits/main)
[![Stars](https://img.shields.io/github/stars/hoangsnowy/FlowOrchestrator?style=social)](https://github.com/hoangsnowy/FlowOrchestrator)

**[📖 Documentation](https://hoangsnowy.github.io/FlowOrchestrator/)** · **[NuGet](https://www.nuget.org/packages/FlowOrchestrator.Core)** · **[GitHub](https://github.com/hoangsnowy/FlowOrchestrator)**

---

![FlowOrchestrator dashboard: Overview with the "Needs attention" list, runs-per-hour chart and recent runs](https://raw.githubusercontent.com/hoangsnowy/FlowOrchestrator/main/docs/assets/dashboard-overview.jpg)

---

> **What's new in 2.0** — **Hangfire becomes an opt-in runtime**: `AddFlowOrchestrator()` ships in `FlowOrchestrator.Core`, so InMemory and Azure Service Bus hosts no longer pull Hangfire in (Hangfire stays a fully supported runtime). **Targets .NET 10 and .NET 11** (hosts on .NET 8/9 stay on 1.34.x). **Redesigned dashboard**: a dense operator view that leads with what needs attention. **Index-backed run search**: SQL Server quick search 88-178 ms → 5-7 ms, PostgreSQL 16-150 ms → 1-3.5 ms, with run-id prefix matching and keyset paging. **Webhook security defaults to `Enforce`.** **Crash recovery by step leases**: a worker killed mid-step no longer leaves its run `Running` for ever — its lease expires and another worker takes the step over, and the outcome of the dead attempt is discarded. **Flat `ForEach` cost**: the continuation reads only the changed step's frontier, so store rows read per completion stay at ~4 however long the loop (engine work for a 1 000-item loop, measured with the in-memory store: 850 ms → 62 ms). **Correctness fixes** for failed dispatches, signals sent by disconnecting clients, concurrent `ForEach` completion, workers that die after claiming a step, idempotent retries of a trigger that died before its run started, and racing dashboard retries. Persisted run events and the dead 1.x shims are removed.
>
> Upgrading from 1.x: read **[Migrating to 2.0](https://hoangsnowy.github.io/FlowOrchestrator/articles/migrating-to-2.0.html)** first — it has a package matrix per runtime, the breaking changes with replacements, and a rollback plan. Full history in the [CHANGELOG](https://github.com/hoangsnowy/FlowOrchestrator/blob/main/CHANGELOG.md).

---

## When to choose FlowOrchestrator

✅ **Choose FlowOrchestrator if:**
- You want multi-step DAGs in .NET without standing up a separate workflow server
- Your team writes C# and wants flows defined as plain code, not JSON or a designer
- You need conditional branching (`When`), polling, fan-out (`ForEach`), human-in-loop (`WaitForSignal`), and cron in one library
- You want a built-in dashboard with Timeline, DAG, and Gantt views
- You want flows that are unit-testable in-process (`FlowTestHost`) and renderable as Mermaid diagrams in a PR
- You already use Hangfire — or want Azure Service Bus for cloud-native multi-replica scale-out — or want zero infrastructure at all (in-process runtime works without Hangfire or a database)

❌ **Choose something else if:**
- You need multi-language workflows (Python + Go + .NET) → **[Temporal](https://temporal.io)**
- You want replay-based deterministic execution → **[Temporal](https://temporal.io)**
- You're running a service mesh and want workflow as one of several building blocks → **[Dapr Workflows](https://docs.dapr.io/developing-applications/building-blocks/workflow/)**
- Non-developers need to author workflows in a visual designer → **[Elsa Workflows](https://elsa-workflows.github.io/elsa-core/)**
- You only need fire-and-forget background jobs with no DAG → **Hangfire alone**

> *FlowOrchestrator is intentionally narrow. It is the DAG layer Hangfire is missing — nothing more, nothing less.*

---

## How it compares

| | Hangfire | **FlowOrchestrator** | Elsa v3 | Temporal .NET | Dapr Workflows |
|---|---|---|---|---|---|
| Background job execution | ✓ | ✓ (Hangfire, in-process, or Service Bus) | ✓ | ✓ | ✓ |
| Multi-step DAG with `runAfter` | Manual | ✓ | ✓ | Implicit (code) | Implicit (code) |
| Polling pattern (no thread block) | Manual | ✓ built-in | ✓ | ✓ durable timers | ✓ durable timers |
| Code-first C# definitions | ✓ | ✓ | ✓ | ✓ | ✓ |
| JSON / YAML workflow files | ✗ | ✗ by design | ✓ | ✗ | ✗ |
| Visual designer | ✗ | ✗ by design | ✓ Studio | ✗ | ✗ |
| Built-in DAG / Gantt / Timeline UI | ✗ | ✓ | ✓ Studio | ✓ Web UI | ✗ |
| Polyglot SDK | .NET only | .NET only | .NET only | Go, Java, TS, Python, .NET | .NET, Python, JS, Java, Go |
| Separate server / sidecar required | ✗ | ✗ | Optional | ✓ Required | ✓ Sidecar |
| Storage you already have | SQL Server, PG, Redis | SQL Server, PG, in-memory | SQL Server, PG, MongoDB | Cassandra, MySQL, PG | State store of choice |
| Runtime / dispatcher options | n/a | Hangfire, in-process, Azure Service Bus | Hangfire, Quartz | Built-in cluster | Built-in actor system |
| Deterministic replay | ✗ | ✗ | ✗ | ✓ | ✓ |
| External signals / human-in-loop | ✗ | ✓ `WaitForSignal` | ✓ | ✓ | ✓ |
| Operational complexity | Low | Low | Low–Medium | High | Medium |
| Learning curve (.NET dev) | Low | Low | Medium | Medium–High | Medium |

> *FlowOrchestrator deliberately ships fewer features than Temporal or Dapr Workflows. It does not replay. It does not run a separate server. It does not retry a failed step on its own: an operator does, or your handler. It is for teams that want DAG orchestration inside their existing ASP.NET Core app — alongside Hangfire if they have it, or fully in-process if they do not.*

*Comparison verified 2026-04-30 against Elsa v3, Temporal .NET SDK v1, Dapr .NET SDK v1. [PRs welcome](https://github.com/hoangsnowy/FlowOrchestrator/pulls) to keep it current.*

---

## Coming from Hangfire?

```csharp
// Before — recurring job with manual chaining, no DAG, no run history
RecurringJob.AddOrUpdate<NightlyOrdersJob>("nightly-orders",
    job => job.RunAsync(), "0 2 * * *");
// Inside RunAsync: call FetchOrders, then SubmitToWms, then NotifySlack.
// Error branching, a way to repeat one step, run history, Gantt view — all on you.

// After — FlowOrchestrator declarative manifest
public sealed class NightlyOrdersFlow : IFlowDefinition
{
    public Guid Id { get; } = new("a1b2c3d4-0000-0000-0000-000000000001");
    public string Version => "1.0";
    public FlowManifest Manifest { get; set; } = new()
    {
        Triggers = { ["cron"] = new() { Type = TriggerType.Cron,
            Inputs = { ["cronExpression"] = "0 2 * * *" } } },
        Steps = {
            ["fetch"]  = new() { Type = "FetchOrders" },
            ["submit"] = new() { Type = "SubmitToWms",
                RunAfter = { ["fetch"]  = [StepStatus.Succeeded] } },
            ["notify"] = new() { Type = "NotifySlack",
                RunAfter = { ["submit"] = [StepStatus.Succeeded] } }
        }
    };
}
// Dashboard, a retry button for each step, full run history, DAG view — included.
```

> [!IMPORTANT]
> **Hangfire's automatic retry does not apply to a step.** A step that throws is `Failed` until somebody retries it in the dashboard or through its API, and there is no time limit for a step. Put retries and timeouts into the
> handler, for example with the resilience handlers of `HttpClient`. See [Errors and Retries](https://hoangsnowy.github.io/FlowOrchestrator/articles/step-handlers.html#errors-and-retries).

And yes — your flows are testable. See [`FlowOrchestrator.Testing`](https://github.com/hoangsnowy/FlowOrchestrator/blob/main/docs/articles/testing.md) for a one-liner test host that runs flows in-process without Hangfire or ASP.NET.

## Coming from Temporal or Dapr?

If you don't need replay-based determinism and a separate cluster, here is the simpler model:

```csharp
// Temporal .NET — deterministic replay; requires Temporal Server cluster
[Workflow]
public class OrderWorkflow
{
    [WorkflowRun]
    public async Task RunAsync(string orderId)
    {
        await Workflow.ExecuteActivityAsync(
            (Activities a) => a.FetchOrderAsync(orderId),
            new() { ScheduleToCloseTimeout = TimeSpan.FromMinutes(5) });
        await Workflow.ExecuteActivityAsync(
            (Activities a) => a.SubmitToWmsAsync(orderId),
            new() { ScheduleToCloseTimeout = TimeSpan.FromMinutes(5) });
    }
}
// Requires: Temporal Server (Cassandra / MySQL / PG + Elasticsearch + server cluster)

// FlowOrchestrator — the same two steps, inside your existing ASP.NET Core app.
// No automatic retry and no time limit for a step: both belong into the handlers.
public sealed class OrderFlow : IFlowDefinition
{
    public Guid Id { get; } = new("a1b2c3d4-0000-0000-0000-000000000002");
    public string Version => "1.0";
    public FlowManifest Manifest { get; set; } = new()
    {
        Triggers = { ["manual"] = new() { Type = TriggerType.Manual } },
        Steps = {
            ["fetch"]  = new() { Type = "FetchOrder" },
            ["submit"] = new() { Type = "SubmitToWms",
                RunAfter = { ["fetch"] = [StepStatus.Succeeded] } }
        }
    };
}
// Requires: SQL Server or PostgreSQL you already have, plus Hangfire or Azure Service Bus as the
// runtime — or nothing extra at all with the in-process runtime.
```

---

## Why FlowOrchestrator?

- **Zero new infrastructure (or your choice)** — runs inside your existing Hangfire app on SQL Server / PostgreSQL, in-process with a `Channel<T>` and zero deps, or on Azure Service Bus for cloud-native scale-out.
- **Code-first, always** — flows are plain C# classes; no YAML, no JSON files, no designer to learn.
- **Built-in dashboard with realtime updates** — an operator view that puts failed and long-running runs first, with step, graph and timing views and retry, cancel, and re-run controls; state changes stream over Server-Sent Events the moment they happen, polling only kicks in if the stream stalls.
- **Runtime-agnostic core** — three runtimes ship today (Hangfire, in-process, Azure Service Bus); add your own without touching flow definitions.

---

## The dashboard

`app.MapFlowDashboard("/flows")` serves a built-in operator UI and REST API: no separate server, no build step, light and dark themes.

| | |
|---|---|
| ![Run detail: the failing step's error sits under the header, with collapsible error, input and output panels and per-step Retry](https://raw.githubusercontent.com/hoangsnowy/FlowOrchestrator/main/docs/assets/dashboard-run-detail.jpg) | ![Runs: searchable list with run-id prefix search, flow and status filters, and paging](https://raw.githubusercontent.com/hoangsnowy/FlowOrchestrator/main/docs/assets/dashboard-runs.jpg) |
| **Run detail** — the failing step's error is the first thing you see; retry the step or re-run the whole flow. | **Runs** — search by run-id prefix, flow, trigger or status; opt in to searching step output and errors. |
| ![Graph view of a fan-in flow: three parallel API checks feeding one report step](https://raw.githubusercontent.com/hoangsnowy/FlowOrchestrator/main/docs/assets/dashboard-run-graph.jpg) | ![Overview in the dark theme](https://raw.githubusercontent.com/hoangsnowy/FlowOrchestrator/main/docs/assets/dashboard-overview-dark.jpg) |
| **Graph** — the run's DAG with per-step status and duration; click a step for its input, output and error. | **Dark theme** — same layout, warm palette. |

Protect it with Basic Auth (`FlowDashboard:BasicAuth`) or role-based access through `FlowDashboardOptions.Authorization`; with neither configured, everybody who can reach it can **read the payloads of all runs** outside `Development`, and change nothing. Configure a login before you deploy. See [Securing the dashboard](https://hoangsnowy.github.io/FlowOrchestrator/articles/dashboard-security.html) and [Dashboard & REST API](https://hoangsnowy.github.io/FlowOrchestrator/articles/dashboard.html).

---

## Pick a runtime

FlowOrchestrator separates **storage** (where flow definitions and run history live) from the **runtime adapter** (which dispatches and executes steps).

| | Hangfire runtime | InMemory runtime | ServiceBus runtime |
|---|---|---|---|
| Step dispatcher | `IBackgroundJobClient` | `Channel<T>` inside the host process | Azure Service Bus topic + per-flow subscription |
| Cron triggers | `IRecurringJobManager` (multi-instance safe) | `PeriodicTimer` (single-instance only) | Self-perpetuating scheduled messages on a queue (multi-instance safe) |
| Survives process restart | ✓ (jobs in Hangfire storage) | ✗ (in-memory queue) | ✓ (messages survive in the SB namespace) |
| Multi-instance horizontal scale | ✓ | ✗ | ✓ (workers compete on the subscription) |
| Extra infrastructure | Hangfire + SQL Server / PostgreSQL | None | Azure Service Bus namespace (or local emulator) |
| Steps at the same time, per host | Hangfire's `WorkerCount` | One | 32 per flow (`MaxConcurrentCallsPerSubscription`) |
| Best for | Production workloads on .NET infra | Local dev, integration tests, single-node side projects | Cloud-native deployments with several hosts |
| Measured | Not published: measure your own workload | 63 triggers per second, one host | 1,000 runs in 127 s with three hosts on a real namespace |

> [!NOTE]
> The two numbers measure different things and cannot be compared: the first is how fast a host accepts HTTP triggers, the second how long
> whole runs take ([Service Bus on a real namespace](https://github.com/hoangsnowy/FlowOrchestrator/blob/main/docs/benchmarks/service-bus-concurrency-2026-12-26.md), handlers
> that do nothing). Do not measure with the Service Bus **emulator**: it throttles after about 1,000 operations
> ([measurements](https://github.com/hoangsnowy/FlowOrchestrator/blob/main/docs/benchmarks/issue-192-servicebus-emulator-throttling-2026-12-23.md)). Benchmark your own
> workload on your own database and namespace tier.
>
> The Service Bus runtime needs a connection string; Microsoft Entra ID is not supported yet. The inputs and trigger headers of one step have to fit into one message, which is 256 KB on the Standard tier.

Storage is independent — InMemory storage works only for dev / tests, while SQL Server and PostgreSQL are production-ready under any of the three runtimes.

---

## Install

```bash
dotnet add package FlowOrchestrator.Core          # engine + AddFlowOrchestrator() — always

# Runtime adapter — pick one
dotnet add package FlowOrchestrator.Hangfire      # Hangfire jobs + recurring jobs → options.UseHangfire()
dotnet add package FlowOrchestrator.InMemory      # In-process Channel<T> (dev / testing / single-node)
dotnet add package FlowOrchestrator.ServiceBus    # Azure Service Bus (cloud-native multi-instance)

# Storage backend — pick one
dotnet add package FlowOrchestrator.SqlServer     # or FlowOrchestrator.PostgreSQL
                                                   # FlowOrchestrator.InMemory ships its own storage too

# Optional
dotnet add package FlowOrchestrator.Dashboard     # REST API + SPA dashboard
dotnet add package FlowOrchestrator.Testing       # FlowTestHost — in-process integration test helper
dotnet add package FlowOrchestrator.OpenTelemetry # one-call OTel: traces + metrics + logs over OTLP

```

Which packages a host references, by runtime:

| Runtime | Packages | Hangfire in the dependency graph? |
|---|---|---|
| Hangfire | `Core` + `Hangfire` + a storage backend (`SqlServer` / `PostgreSQL` / `InMemory`), plus Hangfire's own `Hangfire.AspNetCore` and a Hangfire storage package | Yes — it is the runtime |
| InMemory | `Core` + `InMemory` (runtime **and** storage), or `InMemory` runtime + `SqlServer` / `PostgreSQL` storage | No |
| Azure Service Bus | `Core` + `ServiceBus` + a storage backend | No |

> **2.0 change:** `AddFlowOrchestrator(...)` now ships in `FlowOrchestrator.Core` (namespace
> `Microsoft.Extensions.DependencyInjection`, so no extra `using` is needed). In 1.x it lived in
> `FlowOrchestrator.Hangfire`, which forced that package — and `Hangfire.Core` — onto InMemory
> and Service Bus hosts. Hangfire users keep referencing `FlowOrchestrator.Hangfire` exactly as
> before and keep calling `options.UseHangfire()`; it remains a fully supported runtime.

---

## Quick Start — SQL Server + Hangfire

```csharp
// Program.cs
using FlowOrchestrator.Core.Configuration;   // AddStepHandler()
using FlowOrchestrator.Dashboard;            // AddFlowDashboard(), MapFlowDashboard()
using FlowOrchestrator.Hangfire;             // UseHangfire()
using FlowOrchestrator.SqlServer;            // UseSqlServer()
using Hangfire;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("FlowOrchestrator")!;

builder.Services.AddHangfire(c => c
    .SetDataCompatibilityLevel(CompatibilityLevel.Version_170)
    .UseSimpleAssemblyNameTypeSerializer()
    .UseRecommendedSerializerSettings()
    .UseSqlServerStorage(connectionString));
builder.Services.AddHangfireServer();

builder.Services.AddFlowOrchestrator(options =>
{
    options.UseSqlServer(connectionString);       // persist + auto-migrate tables
    options.UseHangfire();                        // Hangfire step dispatcher
    options.AddFlow<OrderFulfillmentFlow>();
});

builder.Services.AddStepHandler<FetchOrdersStep>("FetchOrders");
builder.Services.AddStepHandler<SubmitToWmsStep>("SubmitToWms");
builder.Services.AddFlowDashboard(builder.Configuration); // optional

var app = builder.Build();
app.UseHangfireDashboard("/hangfire");
app.MapFlowDashboard("/flows");
app.Run();
```

Define a flow:

```csharp
using FlowOrchestrator.Core.Abstractions;

public sealed class OrderFulfillmentFlow : IFlowDefinition
{
    // Always use a fixed GUID literal — never Guid.NewGuid()
    public Guid Id { get; } = new("a1b2c3d4-0000-0000-0000-000000000003");
    public string Version => "1.0";
    public FlowManifest Manifest { get; set; } = new()
    {
        Triggers = {
            ["manual"]  = new() { Type = TriggerType.Manual },
            // Open to everybody who knows the URL: add webhookSecret or a signature before you deploy.
            ["webhook"] = new() { Type = TriggerType.Webhook,
                Inputs = { ["webhookSlug"] = "order-fulfillment" } }
        },
        Steps = {
            ["fetch"]  = new() { Type = "FetchOrders" },
            ["submit"] = new() { Type = "SubmitToWms",
                RunAfter = { ["fetch"] = [StepStatus.Succeeded] } }
        }
    };
}
```

And a handler for each step type. The host logs a warning at startup for a type that has none, and such a step fails:

```csharp
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;

public sealed class FetchOrdersStep : IStepHandler
{
    // What you return is stored as the output of the step. The dashboard shows it, and later steps can read it.
    public ValueTask<object?> ExecuteAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step)
        => new(new { orders = 3 });
}

public sealed class SubmitToWmsStep(ILogger<SubmitToWmsStep> logger) : IStepHandler
{
    public ValueTask<object?> ExecuteAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step)
    {
        logger.LogInformation("Submitting the orders of run {RunId}", context.RunId);
        return new(new { submitted = true });
    }
}
```

Open `http://localhost:5000/flows` — trigger the flow, watch steps execute in the DAG view, retry any failure. (Your project may use another port: see `launchSettings.json`.)

## Quick Start — InMemory (zero infrastructure)

For local development, prototypes, and single-node side projects — no Hangfire server, no database. The flow and the handlers are the ones from above:

```csharp
// Program.cs — packages: FlowOrchestrator.Core + .InMemory + .Dashboard. No Hangfire anywhere.
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Dashboard;
using FlowOrchestrator.InMemory;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddFlowOrchestrator(options =>
{
    options.UseInMemory();           // storage in-process
    options.UseInMemoryRuntime();    // Channel<T> dispatcher + PeriodicTimer cron
    options.AddFlow<OrderFulfillmentFlow>();
});

builder.Services.AddStepHandler<FetchOrdersStep>("FetchOrders");
builder.Services.AddStepHandler<SubmitToWmsStep>("SubmitToWms");
builder.Services.AddFlowDashboard(builder.Configuration);

var app = builder.Build();
app.MapFlowDashboard("/flows");
app.Run();
```

This runtime runs one step at a time. All run data is lost on restart — see [Storage Backends](https://hoangsnowy.github.io/FlowOrchestrator/articles/storage.html#in-memory) for the full picture, and [Production Checklist](https://hoangsnowy.github.io/FlowOrchestrator/articles/production-checklist.html) for why this combo is unsuitable for production.

For PostgreSQL, see **[📖 Getting Started](https://hoangsnowy.github.io/FlowOrchestrator/articles/getting-started.html)**.

---

## Quick Start — Azure Service Bus

For cloud-native deployments where workers scale horizontally across replicas/regions:

```csharp
// Program.cs — runtime is Azure Service Bus, storage stays in your existing DB.
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Dashboard;
using FlowOrchestrator.ServiceBus;
using FlowOrchestrator.SqlServer;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("FlowOrchestrator")!;

builder.Services.AddFlowOrchestrator(options =>
{
    options.UseSqlServer(connectionString);              // (or UsePostgreSql / UseInMemory)
    options.UseAzureServiceBusRuntime(sb =>
    {
        sb.ConnectionString   = builder.Configuration.GetConnectionString("ServiceBus")!;
        sb.AutoCreateTopology = true;                    // creates topic + sub-per-flow at startup
    });
    options.AddFlow<OrderFulfillmentFlow>();
});

builder.Services.AddStepHandler<FetchOrdersStep>("FetchOrders");
builder.Services.AddStepHandler<SubmitToWmsStep>("SubmitToWms");
builder.Services.AddFlowDashboard(builder.Configuration);

var app = builder.Build();
app.MapFlowDashboard("/flows");
app.Run();
```

Topology — one topic (`flow-steps`) with one subscription per registered flow (SQL filter on `FlowId`); plus one queue (`flow-cron-triggers`) for self-perpetuating cron schedules. The engine's *Dispatch many, Execute once* invariant (dispatch ledger + claim guard) handles Service Bus's at-least-once delivery: a duplicate of a message does not run the step again. A handler can still run more than once after a crash or a database outage, see [Errors and Retries](https://hoangsnowy.github.io/FlowOrchestrator/articles/step-handlers.html#errors-and-retries).

Local development uses the official Microsoft Service Bus emulator. The included [Aspire AppHost](https://github.com/hoangsnowy/FlowOrchestrator/blob/main/FlowOrchestrator.AppHost/Program.cs) wires it via `AddAzureServiceBus("servicebus").RunAsEmulator()`; run with `dotnet run --project ./FlowOrchestrator.AppHost` and the `flow-servicebus` instance comes up on port 5104.

---

## Full documentation

| Topic | Link |
|---|---|
| Getting started (all runtimes) | [getting-started](https://hoangsnowy.github.io/FlowOrchestrator/articles/getting-started.html) |
| Core concepts — Flow, Step, RunId | [core-concepts](https://hoangsnowy.github.io/FlowOrchestrator/articles/core-concepts.html) |
| Step handlers | [step-handlers](https://hoangsnowy.github.io/FlowOrchestrator/articles/step-handlers.html) |
| Trigger types | [triggers](https://hoangsnowy.github.io/FlowOrchestrator/articles/triggers.html) |
| Webhook hardening (HMAC, replay, rate limit, IP lists) | [webhook-hardening](https://hoangsnowy.github.io/FlowOrchestrator/articles/webhook-hardening.html) |
| Expression reference (`@triggerBody()`) | [expressions](https://hoangsnowy.github.io/FlowOrchestrator/articles/expressions.html) |
| Polling pattern | [polling](https://hoangsnowy.github.io/FlowOrchestrator/articles/polling.html) |
| ForEach / fan-out | [foreach](https://hoangsnowy.github.io/FlowOrchestrator/articles/foreach.html) |
| Dashboard & REST API | [dashboard](https://hoangsnowy.github.io/FlowOrchestrator/articles/dashboard.html) |
| Storage backends | [storage](https://hoangsnowy.github.io/FlowOrchestrator/articles/storage.html) |
| Configuration reference | [configuration](https://hoangsnowy.github.io/FlowOrchestrator/articles/configuration.html) |
| Architecture | [architecture](https://hoangsnowy.github.io/FlowOrchestrator/articles/architecture.html) |
| Observability | [observability](https://hoangsnowy.github.io/FlowOrchestrator/articles/observability.html) |
| Mermaid export | [mermaid-export](https://hoangsnowy.github.io/FlowOrchestrator/articles/mermaid-export.html) |
| Conditional execution (`When`) | [conditional-execution](https://hoangsnowy.github.io/FlowOrchestrator/articles/conditional-execution.html) |
| Human-in-loop (`WaitForSignal`) | [wait-for-signal](https://hoangsnowy.github.io/FlowOrchestrator/articles/wait-for-signal.html) |
| Testing flows (`FlowTestHost`) | [testing](https://hoangsnowy.github.io/FlowOrchestrator/articles/testing.html) |
| Versioning flows in production | [versioning](https://hoangsnowy.github.io/FlowOrchestrator/articles/versioning.html) |
| Production deployment checklist | [production-checklist](https://hoangsnowy.github.io/FlowOrchestrator/articles/production-checklist.html) |

---

## Production?

Before changing any deployed flow, read **[Versioning Flows](https://hoangsnowy.github.io/FlowOrchestrator/articles/versioning.html)** — it explains which manifest changes are safe and which need a maintenance window. Before go-live, walk through the **[Production Checklist](https://hoangsnowy.github.io/FlowOrchestrator/articles/production-checklist.html)** for storage, multi-instance, monitoring, secrets, capacity, and upgrade guidance. Wire `AddFlowOrchestratorHealthChecks()` into `/health` so your load balancer can drop traffic when the flow store is unreachable.

---

## Visualize any flow with one line

`flow.ToMermaid()` returns a Mermaid flowchart string that renders in GitHub
READMEs, Notion, Confluence, and any modern Markdown surface — no running app
required. Here is the sample `OrderFulfillmentFlow`:

```mermaid
flowchart TD
    classDef trigger fill:#e1f5ff,stroke:#0288d1
    classDef entry fill:#c8e6c9,stroke:#388e3c
    classDef polling fill:#fff9c4,stroke:#f57f17
    classDef loop fill:#f3e5f5,stroke:#7b1fa2

    T_manual["⚡ manual<br/>Manual"]:::trigger
    T_webhook["⚡ webhook<br/>Webhook /order-fulfillment"]:::trigger

    fetch_orders["fetch_orders<br/><i>QueryDatabase</i>"]:::entry
    submit_to_wms["submit_to_wms<br/><i>CallExternalApi</i>"]:::polling
    save_result["save_result<br/><i>SaveResult</i>"]

    T_manual --> fetch_orders
    T_webhook --> fetch_orders
    fetch_orders -- Succeeded --> submit_to_wms
    submit_to_wms -- Succeeded --> save_result
```

The dashboard ships a Copy Mermaid button on every flow detail page, and the
sample app exposes `--export-mermaid <flowId>` for CI integrations.

---

## Compatibility

Upgrading from 1.x to 2.0: see the [migration guide](https://hoangsnowy.github.io/FlowOrchestrator/articles/migrating-to-2.0.html). Hosts that must stay on .NET 8 / 9 use 1.34.x.

| Package | Target frameworks |
|---|---|
| `FlowOrchestrator.Core` | `net10.0` · `net11.0` |
| `FlowOrchestrator.Hangfire` | `net10.0` · `net11.0` |
| `FlowOrchestrator.InMemory` | `net10.0` · `net11.0` |
| `FlowOrchestrator.ServiceBus` | `net10.0` · `net11.0` |
| `FlowOrchestrator.SqlServer` | `net10.0` · `net11.0` |
| `FlowOrchestrator.PostgreSQL` | `net10.0` · `net11.0` |
| `FlowOrchestrator.Dashboard` | `net10.0` · `net11.0` |
| `FlowOrchestrator.Testing` | `net10.0` · `net11.0` |
| `FlowOrchestrator.OpenTelemetry` | `net10.0` · `net11.0` |

---

[![Star History Chart](https://api.star-history.com/svg?repos=hoangsnowy/FlowOrchestrator&type=Date)](https://star-history.com/#hoangsnowy/FlowOrchestrator&Date)

---

## License

MIT — see the [LICENSE](https://github.com/hoangsnowy/FlowOrchestrator/blob/main/LICENSE) file.
