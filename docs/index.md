---
_layout: landing
---

# FlowOrchestrator

**Code-first workflow orchestration for .NET — runs on Hangfire, in-process, or Azure Service Bus.**

Define multi-step background workflows as plain C# classes. Connect them with `runAfter` dependencies. Run them on SQL Server, PostgreSQL, or in-memory. Monitor everything from a built-in dashboard.

<a href="articles/getting-started.md" class="btn btn-primary mr-1">Get Started</a>
<a href="api/index.md" class="btn btn-default">API Reference</a>

---

## Why FlowOrchestrator?

<div class="feature-grid">

### No YAML. No JSON files.
Flows are C# classes — refactorable, IDE-navigable, and version-controlled alongside the code they orchestrate.

### Three runtime adapters
Hangfire (production default — durable job execution you already trust), InMemory (`Channel<T>`-backed, zero-infra dev mode), or Azure Service Bus (cloud-native multi-replica with self-perpetuating scheduled cron messages). Same flow code on all three — though not the same capacity: see issue 192 before picking Service Bus for a high-volume ingress.

### Three trigger types
Manual (dashboard/API), Cron (recurring schedule), and Webhook (external HTTP POST) — declared in the same manifest, no extra config.

### DAG execution planner
`runAfter` dependencies power fan-out, fan-in, and conditional branching. All entry steps are started at once. Hangfire and Service Bus run them in parallel; the in-memory runtime runs one step at a time.

### Built-in polling
`PollableStepHandler<T>` waits for external systems without holding a thread. The runtime runs the step again after each interval, with configurable timeout and min-attempt guards.

### One dashboard, full history
Step-by-step timeline, input/output capture, retry button for failed steps, cooperative cancellation, and schedule management — all at `/flows`.

</div>

---

## Install

```bash
dotnet add package FlowOrchestrator.Core           # engine + AddFlowOrchestrator()
dotnet add package FlowOrchestrator.Hangfire       # runtime — or .InMemory / .ServiceBus (no Hangfire needed)
dotnet add package FlowOrchestrator.SqlServer      # storage — or .PostgreSQL / .InMemory
dotnet add package FlowOrchestrator.Dashboard      # optional REST API + SPA
dotnet add package FlowOrchestrator.Testing        # optional test host, for test projects
```

```csharp
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Dashboard;
using FlowOrchestrator.Hangfire;
using FlowOrchestrator.SqlServer;
using Hangfire;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("FlowOrchestrator")!;

// 1. Register Hangfire (required separately, only for the Hangfire runtime)
builder.Services.AddHangfire(c => c.UseSqlServerStorage(connectionString));
builder.Services.AddHangfireServer();

// 2. Register FlowOrchestrator
builder.Services.AddFlowOrchestrator(options =>
{
    options.UseSqlServer(connectionString);
    options.UseHangfire();                 // or .UseInMemoryRuntime() / .UseAzureServiceBusRuntime(...)
    options.AddFlow<MyFlow>();
});

// 3. Register a handler for every step type that your flows use
builder.Services.AddStepHandler<MyStepHandler>("MyStepType");

// 4. Add and map the dashboard (optional)
builder.Services.AddFlowDashboard(builder.Configuration);

var app = builder.Build();
app.MapFlowDashboard("/flows");
app.Run();
```

---

## Packages

| Package | Purpose | NuGet |
|---|---|---|
| `FlowOrchestrator.Core` | Abstractions, execution engine and `AddFlowOrchestrator()` DI registration | [![NuGet](https://img.shields.io/nuget/v/FlowOrchestrator.Core)](https://www.nuget.org/packages/FlowOrchestrator.Core) |
| `FlowOrchestrator.Hangfire` | Hangfire runtime adapter (`UseHangfire()`) | [![NuGet](https://img.shields.io/nuget/v/FlowOrchestrator.Hangfire)](https://www.nuget.org/packages/FlowOrchestrator.Hangfire) |
| `FlowOrchestrator.SqlServer` | SQL Server persistence (Dapper) | [![NuGet](https://img.shields.io/nuget/v/FlowOrchestrator.SqlServer)](https://www.nuget.org/packages/FlowOrchestrator.SqlServer) |
| `FlowOrchestrator.PostgreSQL` | PostgreSQL persistence (Npgsql) | [![NuGet](https://img.shields.io/nuget/v/FlowOrchestrator.PostgreSQL)](https://www.nuget.org/packages/FlowOrchestrator.PostgreSQL) |
| `FlowOrchestrator.InMemory` | In-process runtime **and** storage (dev/testing) | [![NuGet](https://img.shields.io/nuget/v/FlowOrchestrator.InMemory)](https://www.nuget.org/packages/FlowOrchestrator.InMemory) |
| `FlowOrchestrator.ServiceBus` | Azure Service Bus runtime adapter (multi-replica) | [![NuGet](https://img.shields.io/nuget/v/FlowOrchestrator.ServiceBus)](https://www.nuget.org/packages/FlowOrchestrator.ServiceBus) |
| `FlowOrchestrator.Dashboard` | REST API + embedded SPA | [![NuGet](https://img.shields.io/nuget/v/FlowOrchestrator.Dashboard)](https://www.nuget.org/packages/FlowOrchestrator.Dashboard) |
| `FlowOrchestrator.Testing` | `FlowTestHost` — run flows in-process in tests | [![NuGet](https://img.shields.io/nuget/v/FlowOrchestrator.Testing)](https://www.nuget.org/packages/FlowOrchestrator.Testing) |

All packages target **net10.0** and **net11.0**. MIT license.
