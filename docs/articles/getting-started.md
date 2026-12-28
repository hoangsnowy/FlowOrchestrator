# Getting Started

This guide walks you from zero to a running flow in about five minutes.

## Prerequisites

- .NET 10 SDK or later to consume the packages (.NET 11 SDK to build this repository)
- A running SQL Server or PostgreSQL (in-memory works fine for local development with no external DB required)

## Install NuGet Packages

Pick one runtime and one storage backend:

```bash
# Engine + the AddFlowOrchestrator() DI entry point — always required
dotnet add package FlowOrchestrator.Core

# Runtime adapter — pick exactly one
dotnet add package FlowOrchestrator.Hangfire     # Hangfire background jobs + recurring jobs
dotnet add package FlowOrchestrator.InMemory     # In-process Channel<T>-backed execution (no Hangfire at all)
dotnet add package FlowOrchestrator.ServiceBus   # Azure Service Bus (cloud-native, multi-replica, no Hangfire)

# Hangfire runtime only — Hangfire's own server + storage (not pulled in by FlowOrchestrator.Hangfire)
dotnet add package Hangfire.AspNetCore   # AddHangfire / AddHangfireServer / UseHangfireDashboard
dotnet add package Hangfire.SqlServer    # UseSqlServerStorage (use Hangfire.PostgreSql for PostgreSQL)

# Storage backend — choose one
dotnet add package FlowOrchestrator.SqlServer     # SQL Server via Dapper
dotnet add package FlowOrchestrator.PostgreSQL    # PostgreSQL via Npgsql
# (FlowOrchestrator.InMemory also provides in-process storage)

# Optional REST API + SPA dashboard
dotnet add package FlowOrchestrator.Dashboard
```

| Runtime | Packages you reference | Hangfire in the dependency graph? |
|---|---|---|
| Hangfire | `FlowOrchestrator.Core`, `FlowOrchestrator.Hangfire`, a storage backend, `Hangfire.AspNetCore` + a Hangfire storage package | Yes |
| InMemory | `FlowOrchestrator.Core`, `FlowOrchestrator.InMemory` (+ `SqlServer` / `PostgreSQL` if you want durable storage) | No |
| Azure Service Bus | `FlowOrchestrator.Core`, `FlowOrchestrator.ServiceBus`, a storage backend | No |

> [!NOTE]
> Since 2.0, `AddFlowOrchestrator()` ships in `FlowOrchestrator.Core` under the
> `Microsoft.Extensions.DependencyInjection` namespace, so it is in scope without any extra `using`.
> `UseHangfire()` is an extension method in `FlowOrchestrator.Hangfire` (`using FlowOrchestrator.Hangfire;`).

## Define Your First Flow

A flow is a plain C# class implementing `IFlowDefinition`. The manifest declares triggers and steps; steps are connected by `runAfter` dependencies.

```csharp
using FlowOrchestrator.Core.Abstractions;

public sealed class HelloWorldFlow : IFlowDefinition
{
    // Stable GUID — must never change after first deployment
    public Guid Id { get; } = new Guid("00000000-0000-0000-0000-000000000001");
    public string Version => "1.0";

    public FlowManifest Manifest { get; set; } = new FlowManifest
    {
        Triggers = new FlowTriggerCollection
        {
            // Trigger manually from dashboard or REST API
            ["manual"] = new TriggerMetadata { Type = TriggerType.Manual },

            // Also fire every minute automatically
            ["scheduled"] = new TriggerMetadata
            {
                Type = TriggerType.Cron,
                Inputs = new Dictionary<string, object?> { ["cronExpression"] = "*/1 * * * *" }
            }
        },
        Steps = new StepCollection
        {
            ["system_check"] = new StepMetadata
            {
                Type = "LogMessage",
                Inputs = new Dictionary<string, object?> { ["message"] = "System health check starting..." }
            },
            ["system_ready"] = new StepMetadata
            {
                Type = "LogMessage",
                // Only runs after system_check succeeds
                RunAfter = new RunAfterCollection { ["system_check"] = [StepStatus.Succeeded] },
                Inputs = new Dictionary<string, object?> { ["message"] = "All systems operational." }
            }
        }
    };
}
```

> [!NOTE]
> The flow `Id` is a stable identifier stored in the database and used to route jobs across all runtimes. **Never change it** after a flow has been deployed to an environment with existing run history.

## Write a Step Handler

Step handlers contain the actual business logic. Register them by type name: the name in `StepMetadata.Type` is the name you register the handler with. Upper and lower case do not matter.

```csharp
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using Microsoft.Extensions.Logging;

// Input class — properties map to keys in StepMetadata.Inputs
public sealed class LogMessageInput
{
    public string? Message { get; set; }
}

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
        _logger.LogInformation("[Flow {RunId}] {Step}: {Message}", ctx.RunId, step.Key, msg);
        return ValueTask.FromResult<object?>(new { Logged = msg });
    }
}
```

## Register Everything

The samples go into `Program.cs`, between `var builder = WebApplication.CreateBuilder(args);` and `var app = builder.Build();`, with the `using` lines at the top of the file. Take the one for your runtime and storage.
For Azure Service Bus, see [Configuration](configuration.md).

> [!IMPORTANT]
> Every step type of a flow needs an `AddStepHandler<T>()`, on every host that runs steps. A step without a handler fails with `No handler registered for type '…'`.
> The host logs a warning (EventId 5036) with the missing types when it starts. When you have added the handler, you can retry the step.

### SQL Server

```csharp
using FlowOrchestrator.Core.Configuration;   // AddStepHandler()
using FlowOrchestrator.Dashboard;            // AddFlowDashboard()
using FlowOrchestrator.Hangfire;             // UseHangfire()
using FlowOrchestrator.SqlServer;            // UseSqlServer()
using Hangfire;                              // AddHangfire(), AddHangfireServer()

var connStr = builder.Configuration.GetConnectionString("FlowOrchestrator")!;

builder.Services.AddHangfire(c => c
    .SetDataCompatibilityLevel(CompatibilityLevel.Version_170)
    .UseSimpleAssemblyNameTypeSerializer()
    .UseRecommendedSerializerSettings()
    .UseSqlServerStorage(connStr));

builder.Services.AddHangfireServer();

builder.Services.AddFlowOrchestrator(options =>
{
    options.UseSqlServer(connStr);
    options.UseHangfire();
    options.AddFlow<HelloWorldFlow>();
});

builder.Services.AddStepHandler<LogMessageHandler>("LogMessage");

// Optional dashboard
builder.Services.AddFlowDashboard(builder.Configuration);
```

### PostgreSQL

```csharp
using FlowOrchestrator.Core.Configuration;   // AddStepHandler()
using FlowOrchestrator.Dashboard;            // AddFlowDashboard()
using FlowOrchestrator.Hangfire;             // UseHangfire()
using FlowOrchestrator.PostgreSQL;           // UsePostgreSql()
using Hangfire;                              // AddHangfire(), AddHangfireServer()
using Hangfire.PostgreSql;                   // UsePostgreSqlStorage()

var pgConnStr = builder.Configuration.GetConnectionString("FlowOrchestratorPg")!;

builder.Services.AddHangfire(c => c
    .UsePostgreSqlStorage(o => o.UseNpgsqlConnection(pgConnStr)));   // Hangfire.PostgreSql package
// Shortening InvisibilityTimeout? Shorten DistributedLockTimeout with it; see the production checklist.

builder.Services.AddHangfireServer();

builder.Services.AddFlowOrchestrator(options =>
{
    options.UsePostgreSql(pgConnStr);
    options.UseHangfire();
    options.AddFlow<HelloWorldFlow>();
});

builder.Services.AddStepHandler<LogMessageHandler>("LogMessage");

// Optional dashboard
builder.Services.AddFlowDashboard(builder.Configuration);
```

### In-Memory (Dev / Testing)

The in-memory runtime uses a `Channel<T>`-backed step dispatcher and a `PeriodicTimer`-driven cron scheduler. It needs only `FlowOrchestrator.Core` and `FlowOrchestrator.InMemory` — no Hangfire package, registration, server or storage.

```csharp
using FlowOrchestrator.Core.Configuration;   // AddStepHandler()
using FlowOrchestrator.Dashboard;            // AddFlowDashboard()
using FlowOrchestrator.InMemory;             // UseInMemory() / UseInMemoryRuntime()

builder.Services.AddFlowOrchestrator(options =>
{
    options.UseInMemory();
    options.UseInMemoryRuntime();    // Channel<T> dispatcher + PeriodicTimer cron
    options.AddFlow<HelloWorldFlow>();
});

builder.Services.AddStepHandler<LogMessageHandler>("LogMessage");

// Optional dashboard
builder.Services.AddFlowDashboard(builder.Configuration);
```

The in-memory runtime runs **one step at a time**, for all flows of the host together. Steps that run in parallel on Hangfire or Service Bus run one after the other here, and a step that takes long
holds up all others. A step that waits (polling, `WaitForSignal`) does not hold up anything.

> [!WARNING]
> `UseInMemory()` must be called **explicitly** — there is no silent fallback. All run data is lost when the process restarts.

## Map the Dashboard

The dashboard needs `AddFlowDashboard(...)` from the samples above. Then add these two lines after `var app = builder.Build();`:

```csharp
app.UseHangfireDashboard("/hangfire");  // Hangfire runtime only — Hangfire's own dashboard (optional)
app.MapFlowDashboard("/flows");          // FlowOrchestrator dashboard + REST API
```

## Add a Health Check (optional but recommended)

For production, expose a `/health` endpoint that probes flow-store reachability so a load balancer can drop traffic when the database is unavailable:

```csharp
using FlowOrchestrator.Core.HealthChecks;

builder.Services
    .AddHealthChecks()
    .AddFlowOrchestratorHealthChecks();   // probes IFlowStore reachability

// After builder.Build():
app.MapHealthChecks("/health");
```

The check resolves whichever `IFlowStore` you registered (SQL Server, PostgreSQL, or in-memory). Probe budget defaults to 5 seconds and is configurable. See [Production Checklist](production-checklist.md#3-monitoring) for the full operational story.

## Run the App

```bash
dotnet run
```

Navigate to `http://localhost:5000/flows` (your project may use another port, see `launchSettings.json`). You will see `HelloWorldFlow` listed in the Flows tab. Click **Trigger** to fire a manual run, or wait for the cron trigger to fire.

> [!NOTE]
> This works without a login in the `Development` environment. In any other environment a trigger answers `403` until you configure a login, but everybody who can reach the URL can read the payloads of all runs.
> See [Securing the dashboard](dashboard-security.md).

## Trigger via REST API

```http
POST /flows/api/flows/00000000-0000-0000-0000-000000000001/trigger
Content-Type: application/json

{}
```

The response includes the `runId`:

```json
{ "runId": "3fa85f64-5717-4562-b3fc-2c963f66afa6", "duplicate": false, "message": "Flow 'HelloWorldFlow' triggered." }
```

`duplicate` is `true` when an `Idempotency-Key` header matched an earlier trigger — the `runId` is
then the run that already exists rather than a new one.

If the flow is disabled, the endpoint answers **`409 Conflict`** and starts nothing:

```json
{ "runId": null, "disabled": true, "message": "Flow 'HelloWorldFlow' is disabled; no run was started." }
```

Use the `runId` to poll the run status:

```http
GET /flows/api/runs/3fa85f64-5717-4562-b3fc-2c963f66afa6
```

## Next Steps

- [Core Concepts](core-concepts.md) — understand flows, manifests, steps, and run lifecycle
- [Step Handlers](step-handlers.md) — write more complex handlers with typed outputs
- [Triggers](triggers.md) — cron schedules, webhooks, and idempotency
- [Polling Steps](polling.md) — wait for external systems without blocking threads

> [!TIP]
> When you are ready for production, read **[Versioning Flows](versioning.md)** before changing any deployed flow, and walk through the **[Production Checklist](production-checklist.md)** before go-live.

## Troubleshooting

### Aspire AppHost: stuck "Running" runs after a hard kill

If you're using the Aspire `AppHost` for local development and start seeing many runs
stuck in `Running` status that never complete (especially after a force-kill of the host
process or a Docker Desktop restart), the underlying SQL Server / PostgreSQL data volume
is likely **corrupted**. Hangfire stores its job queue in the same database, and once
the queue tables are damaged the worker can no longer dispatch step jobs.

Symptoms:
- Hangfire dashboard `/hangfire/retries` shows jobs failing with Postgres error codes
  `XX001 missing chunk number 0 for toast value` or `XX002 right sibling's left-link
  doesn't match`, or SQL Server errors complaining about consistency / corruption.
- `/flows/api/runs/stats` shows `activeRuns` growing each minute while `completedToday`
  stays flat.

The cause is `WithDataVolume()` in the AppHost — it persists the database across
restarts, and a hard kill (`Stop-Process -Force`, OOM, host crash) interrupts WAL flush.
Containers stopped this way leave the database in a half-committed state.

Fix — drop the corrupted volumes and let Aspire recreate them on next start:

```bash
# Stop the AppHost first, then:
docker volume ls --filter "name=floworchestrator" -q | xargs -r docker volume rm
dotnet run --project ./FlowOrchestrator.AppHost
```

Prevention — always shut down the AppHost with `Ctrl+C`, never `Stop-Process -Force`.
The graceful path gives Postgres / SQL Server several seconds to flush WAL and unmount
cleanly. For CI environments running Aspire on disposable runners, consider removing
`WithDataVolume()`: every run then starts with empty databases.
