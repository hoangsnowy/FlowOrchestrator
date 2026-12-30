# Migrating to 2.0

2.0 is the one breaking-change window after the 1.x line. This guide takes a production deployment
from any 1.x version to the latest 2.x, step by step: what to change in projects and code, how to move a live
Hangfire queue across, which new startup checks may stop the app, and how to verify and roll back.

> **Which version.** 2.0.0 was released on 28 November 2026. Install the **latest 2.x** from nuget.org, not 2.0.0: the versions
> after it carry fixes that a production host needs. "2.0" in this guide means every 2.x, unless a version is named. What came
> after 2.0.0 and can be noticed is in [Step 7](#changes-after-200).

## At a glance

| # | Change | Who is affected | Effort |
|---|---|---|---|
| 1 | Targets **.NET 10 and .NET 11** only (net8 / net9 dropped) | Everyone | Retarget the app |
| 2 | **`AddFlowOrchestrator()` moved to `FlowOrchestrator.Core`**; Hangfire is an opt-in runtime | Everyone; code change only for non-Hangfire hosts | Package references |
| 3 | **Hangfire step-job format changed**; ≤ 1.16 jobs no longer run; 1.x and 2.0 workers must not share Hangfire storage | Hangfire hosts | Planned rollout (drain) |
| 4 | **Fail-fast startup checks**: no runtime, missing stores, dotted / empty step keys, duplicate flow ids | Anyone whose setup relied on silent fallbacks | Fix configuration |
| 5 | **Dashboard is read-only without authentication outside `Development`** (shipped in 1.34.2) | Hosts that never configured dashboard auth | Configure auth or opt in |
| 6 | **Step inputs resolved in a single pass** — substituted trigger / step values are never re-evaluated (shipped in 1.34.2) | Practically no one (it was a vulnerability) | None |
| 7 | **Removed APIs**: `IFlowRepository`, `IFlowExecutor`, legacy sequential mode, … | Custom storage backends, hand-built engines, custom `IStepInstance` / `IOutputsRepository` | Code changes |
| 8 | Untyped handlers on Hangfire no longer get Newtonsoft-restored POCOs | Hangfire hosts with untyped (`IStepHandler` without `<TInput>`) handlers that cast inputs to POCOs | Check casts |
| 9 | **Persisted run events removed** (`FlowEvents`, `EnableEventPersistence`, `IFlowEventReader`); the dashboard Events drawer and `FlowTestRunResult.Events` now derive the timeline from step attempts | Hosts that set `EnableEventPersistence`, custom storage backends, anything reading `FlowEvents` directly | Delete code; optional manual `DROP TABLE` |

If you only use the built-in pieces (a flow manifest, `IStepHandler<TInput>` handlers, one of the
built-in storage backends and runtimes, the dashboard), most of 2.0 is **items 1–3 plus a configuration
review**.

---

## Recommended upgrade path

```text
any 1.x  ──►  latest 1.34.x  ──(run it in production for a while)──►  latest 2.x
```

1. **Upgrade to the latest 1.34.x first** (1.34.10 at the time of writing; on .NET 8 / 9 it carries the
   System.Text.Json 10.0.16 security update), on your current .NET 8 / 9 / 10
   runtime. The 1.34 line carries the security fixes 2.0 also has — from 1.34.2 on, every 1.34.x patch
   is a security or correctness release; see the
   [security advisories](https://github.com/hoangsnowy/FlowOrchestrator/security/advisories) — and the
   SQL Server execute-once / concurrency fixes. Its two behaviour changes (1.34.2) — the read-only
   unauthenticated dashboard and single-pass input resolution — then surface **separately** from the
   2.0 changes, which makes any problem much easier to attribute.
2. **Then move to 2.0** with this guide. Coming from 1.34.x, the remaining work is the .NET retarget,
   package references, the Hangfire queue rollout and the new startup checks.

Upgrading straight from an old 1.x to 2.0 works too; do every step below, plus the 1.34.2 items in
[Step 7](#step-7--review-the-behaviour-changes).

This upgrade — 1.34 → 2.0 with live state (parked, polling, queued and scheduled work, cron overrides,
webhook nonces, idempotency keys) on Hangfire + SQL Server, Hangfire + PostgreSQL and Service Bus + SQL
Server, plus the rollback — is rehearsed by `tests/upgrade/FlowOrchestrator.UpgradeRehearsal/rehearse.ps1`
before every 2.0 release; its README lists what it checks. The commands and error messages of the upgrade and the
rollback are those that the rehearsal ran or observed. The schema changes in [Step 8](#step-8--database) are those of the migrators.

---

## Step 0 — Before you start

- [ ] **Read the release notes** of every 1.34.x after the one you run, and of every 2.x up to the one you install. 1.34.5 – 1.34.10 were
      released from the `release/1.34` branch; `main`'s `CHANGELOG.md` carries their sections too, and the
      [GitHub releases](https://github.com/hoangsnowy/FlowOrchestrator/releases) page has their notes.
- [ ] **Back up the FlowOrchestrator database** (SQL Server / Azure SQL / PostgreSQL). 2.0 only *adds* to
      an existing database (tables, columns and indexes, listed in [Step 8](#step-8--database)) and never
      rewrites or deletes data, but take the backup anyway; you will want it for [rollback](#rollback).
- [ ] **Inventory your extension points.** Run this from the solution root; each hit has a section below:

  ```bash
  grep -rnE --include='*.cs' 'IFlowRepository|FlowRepositoryExtensions|IFlowExecutor|FlowExecutor\b|FlowOrchestratorEngine|FlowGraphPlanner|FlowGraphEvaluation|IStepExecutor|DefaultStepExecutor|ExecutionContextAccessor|InMemory(FlowRunStore|FlowStore|OutputsRepository|FlowSignalStore)|(Sql|PostgreSql)(FlowRunStore|FlowStore|OutputsRepository)|HangfireFlowOrchestrator|IFlowRunStore|IFlowRunRuntimeStore|IFlowRunControlStore|IOutputsRepository|IStepInstance([^<]|$)|IRecurringTriggerSync|SyncTriggers\(|FlowOrchestratorOptions|AddFlowOrchestratorSqlServer|AddFlowOrchestratorPostgreSql|ScopeMoveNext|EndScopeAsync|AllKnownStepKeys|FindParentStep|FindNextStep|ShouldExecute|HangfireEnabled|\bFlowSignalDispatcher\b|EnableEventPersistence|IFlowEventReader|RecordEventAsync|GetRunEventsAsync|FlowEvent\b|FlowEvents|flow_events' .
  ```

  ```powershell
  # PowerShell: the same pattern
  Get-ChildItem -Recurse -Filter *.cs | Select-String -Pattern '<the pattern above>'
  ```

  No hits means you use only the built-ins and can skip [Step 6](#step-6--update-custom-extensions).
  The pattern skips `IStepInstance<TInput>`: every typed handler's `ExecuteAsync` signature has one, and
  typed handlers need no change. A bare `IStepInstance` hit is either an **untyped handler** (check
  [4.3](#43-inputs-of-untyped-handlers) if it runs on Hangfire) or a class implementing `IStepInstance`
  ([Step 6](#removed-and-changed-api)). `EnableEventPersistence = true` — set by most 1.x hosts, it was in
  the 1.x samples — is a hit too: delete the line (it no longer compiles).
- [ ] **Check your flow manifests** for top-level step keys that contain `.` or are empty
      ([Step 5](#step-5--fix-what-the-new-startup-checks-report)).
- [ ] **Know which runtime you run**: Hangfire, InMemory or Azure Service Bus. The package and rollout
      steps differ per runtime.

---

## Step 1 — Retarget to .NET 10 or .NET 11

Every 2.0 package ships `net10.0` and `net11.0` only. .NET 8 and .NET 9 reached end of support on
2026-11-10, and the current Npgsql (11), OpenTelemetry (1.21 and later) and `Microsoft.Extensions.*` (11) releases
no longer build for them. Hosts that must stay on .NET 8 / 9 stay on **1.34.x**.

**Which one?** `net10.0` is the LTS release (supported until November 2028) and the safer default for
production. `net11.0` is STS; choose it if you already standardise on 11.

```xml
<!-- your host .csproj -->
<PropertyGroup>
  <TargetFramework>net10.0</TargetFramework>   <!-- was net8.0 / net9.0 -->
</PropertyGroup>
```

Also update, where you have them:

- [ ] `global.json` — an SDK that can build your target (`10.0.x` for net10.0, `11.0.x` for net11.0).
- [ ] Docker base images — `mcr.microsoft.com/dotnet/aspnet:10.0` (or `:11.0`) and the matching `sdk` image.
- [ ] CI — `actions/setup-dotnet` versions, build agents, any `-f net8.0` arguments.
- [ ] Azure App Service / container app runtime stack.
- [ ] Other packages pinned to `8.*` / `9.*` versions of `Microsoft.Extensions.*` or
      `Microsoft.AspNetCore.*`: FlowOrchestrator 2.0 depends on `Microsoft.Extensions.*` **11**
      (also on net10.0 — Npgsql 11 requires it), so lower pins now produce `NU1605` / `NU1109` downgrade
      errors. Raise them.

Build once at this point; fix anything the retarget itself breaks before touching FlowOrchestrator.

---

## Step 2 — Update package references

`AddFlowOrchestrator()` moved from `FlowOrchestrator.Hangfire` to **`FlowOrchestrator.Core`**, into the
`Microsoft.Extensions.DependencyInjection` namespace (in scope without a `using`). `SqlServer`,
`PostgreSQL`, `ServiceBus` and `Testing` no longer depend on `FlowOrchestrator.Hangfire`, and Core no
longer depends on `Newtonsoft.Json`. Reference only what your runtime needs:

| Runtime | FlowOrchestrator packages | Also needed | Hangfire / Newtonsoft.Json in your graph |
|---|---|---|---|
| **Hangfire** | `Core`, `Hangfire`, a storage package (`SqlServer` or `PostgreSQL`) | `Hangfire.AspNetCore` + a Hangfire storage package (e.g. `Hangfire.SqlServer`) | Yes — via `Hangfire.Core` |
| **InMemory** | `Core`, `InMemory` (optionally `SqlServer` / `PostgreSQL` for storage) | — | **No** |
| **Azure Service Bus** | `Core`, `ServiceBus`, a storage package (`SqlServer` or `PostgreSQL`) | — | **No** |
| any | `Dashboard`, `OpenTelemetry`, `Testing` as before | — | No |

### Hangfire host — before / after

```xml
<!-- 1.x -->
<PackageReference Include="FlowOrchestrator.Hangfire"  Version="1.34.10" />
<PackageReference Include="FlowOrchestrator.SqlServer" Version="1.34.10" />

<!-- 2.0: keep Hangfire; referencing Core explicitly is optional (Hangfire still depends on it) but
     makes the AddFlowOrchestrator() origin visible.
     2.* is the latest 2.x. If you pin versions, write its number, the same for all packages -->
<PackageReference Include="FlowOrchestrator.Core"      Version="2.*" />
<PackageReference Include="FlowOrchestrator.Hangfire"  Version="2.*" />
<PackageReference Include="FlowOrchestrator.SqlServer" Version="2.*" />
```

### InMemory or Service Bus host — before / after

```xml
<!-- 1.x: FlowOrchestrator.Hangfire was required just for AddFlowOrchestrator() -->
<PackageReference Include="FlowOrchestrator.Hangfire"   Version="1.34.10" />
<PackageReference Include="FlowOrchestrator.ServiceBus" Version="1.34.10" />
<PackageReference Include="FlowOrchestrator.SqlServer"  Version="1.34.10" />

<!-- 2.0: drop FlowOrchestrator.Hangfire entirely -->
<PackageReference Include="FlowOrchestrator.Core"       Version="2.*" />
<PackageReference Include="FlowOrchestrator.ServiceBus" Version="2.*" />
<PackageReference Include="FlowOrchestrator.SqlServer"  Version="2.*" />
```

> Using Central Package Management? Change the versions in `Directory.Packages.props` and add a
> `<PackageVersion Include="FlowOrchestrator.Core" … />` entry. Write the number of the latest 2.x there: `2.*` is refused
> unless you allow floating versions.

**Verify** that a non-Hangfire host no longer carries Hangfire:

```bash
dotnet list YourHost.csproj package --include-transitive | grep -iE "hangfire|newtonsoft"
# InMemory / Service Bus hosts: no output expected (unless your own code references them)
```

---

## Step 3 — Update the host code

### Hangfire host: no code change

The registration compiles unchanged. `UseHangfire()` is now an extension method in the
`FlowOrchestrator.Hangfire` namespace (it used to be a method on the builder), so keep that `using`:

```csharp
using FlowOrchestrator.Hangfire;   // keep: UseHangfire() lives here
using FlowOrchestrator.SqlServer;
using Hangfire;

builder.Services.AddHangfire(c => c.UseSqlServerStorage(connectionString)); // unchanged
builder.Services.AddHangfireServer();                                        // unchanged

builder.Services.AddFlowOrchestrator(options =>   // now from FlowOrchestrator.Core
{
    options.UseSqlServer(connectionString);
    options.UseHangfire();
    options.AddFlow<OrderFulfillmentFlow>();
});
```

### InMemory host: remove the Hangfire leftovers

```csharp
// 1.x — Hangfire was wired only because AddFlowOrchestrator lived in that package
using FlowOrchestrator.Hangfire;                      // ← remove
builder.Services.AddHangfire(c => c.UseInMemoryStorage()); // ← remove if it existed only for this
builder.Services.AddFlowOrchestrator(options =>
{
    options.UseInMemory();
    options.UseInMemoryRuntime();
    options.AddFlow<MyFlow>();
});
```

### Azure Service Bus host: remove the Hangfire leftovers

```csharp
using FlowOrchestrator.ServiceBus;
using FlowOrchestrator.SqlServer;
// using FlowOrchestrator.Hangfire;   ← remove

builder.Services.AddFlowOrchestrator(options =>
{
    options.UseSqlServer(connectionString);
    options.UseAzureServiceBusRuntime(sb =>
    {
        sb.ConnectionString = serviceBusConnectionString;
    });
    options.AddFlow<MyFlow>();
});
```

### Exactly one runtime

`AddFlowOrchestrator()` now **throws at startup when no runtime is selected** (see
[Step 5](#step-5--fix-what-the-new-startup-checks-report)). Runtime registrations use `TryAdd`, so if
the callback selects two runtimes, **the first one wins**. Select exactly one of `UseHangfire()`,
`UseInMemoryRuntime()` or `UseAzureServiceBusRuntime(...)`.

---

## Step 4 — Move the Hangfire queue across (Hangfire hosts only)

Two facts drive this step:

1. **Step jobs have a new shape.** A 2.0 step job carries one `HangfireStepEnvelope` (flow id, run id,
   principal, step key / type / index, scheduled time, inputs as a System.Text.Json string). Trigger
   body and headers are no longer copied into each job; the engine re-reads them from the run's stored
   trigger data.
2. **Old payloads, by version:**

   | Job enqueued by | Runs on a 2.0 worker? | Runs on a 1.x worker? |
   |---|---|---|
   | FlowOrchestrator **≤ 1.16** | **No** — the target method is removed | Yes |
   | FlowOrchestrator **1.17 – 1.34.x** | **Yes** — the overload is kept, `[Obsolete]`, for one major. Enqueued and Scheduled jobs both run, see below | Yes |
   | FlowOrchestrator **2.0** | Yes | **No** — a 1.x worker cannot run a 2.0 job: Hangfire fails it with `TypeLoadException: Could not load type 'FlowOrchestrator.Hangfire.HangfireStepEnvelope'` and retries it, and the run stays `Running` |

   So: drain anything enqueued by ≤ 1.16, and never let 1.x and 2.0 workers process the same Hangfire
   storage at the same time.

   **Pending re-checks queued by 1.x** — a polling step's next attempt, a `WaitForSignal` deadline check
   — carry the step's resolved inputs. How they arrive on a 2.0 worker depends on the 1.x version that
   queued them:

   - **1.34.8 and later** carry those inputs as one System.Text.Json string (reserved input key
     `__hangfireJsonInputs`). A 2.0 worker decodes it, so the re-check runs with exactly the inputs and
     poll bookkeeping (attempt count, `pollTimeoutSeconds` window) it had on 1.34.
   - **1.17 – 1.34.7** stored them through Hangfire's Newtonsoft.Json serializer, which keeps only a
     `System.Text.Json.JsonElement`'s `ValueKind`. A 2.0 worker rebuilds the inputs from the manifest
     before running the step, so the re-check runs, with one visible difference: **such a poll starts a
     fresh attempt count and `pollTimeoutSeconds` window** on its first 2.0 attempt (its bookkeeping did
     not survive the store).

   A `WaitForSignal` deadline is unaffected either way: it is read from the database.

   > The same loss hit 1.34.7 and earlier themselves on Hangfire: from a poll's **second** attempt on, the
   > handler got the destroyed inputs (an input bound from `@triggerBody()` arrived `null`, a `ForEach`
   > child poll failed with `Operation is not valid due to the current state of the object`, `pollMinAttempts` was
   > ignored). **1.34.8 fixes it** on the 1.34 line, which is one more reason to take the latest 1.34 before 2.0; 2.0 jobs carry inputs as
   > System.Text.Json and were never affected.

### 4.1 Check for ≤ 1.16 jobs

If you upgraded to 1.34.x first and it has run for a while, every job created since is 1.17+ already.
Still, check the queue before the cut-over. With the default `HangFire` schema on SQL Server:

```sql
-- Live jobs whose arguments still use the ≤ 1.16 signature (they carry the flow definition type)
SELECT j.Id, j.StateName, j.CreatedAt
FROM HangFire.Job AS j
WHERE j.StateName IN ('Enqueued', 'Scheduled', 'Processing', 'Awaiting')
  AND j.InvocationData LIKE '%IFlowDefinition%';
```

On PostgreSQL storage for Hangfire (`Hangfire.PostgreSql`, default schema `hangfire`; use yours if you
configured `SchemaName`). `invocationdata` is `jsonb` there, so cast it — the SQL Server text as-is fails
with `operator does not exist: jsonb ~~ unknown`:

```sql
SELECT j.id, j.statename, j.createdat
FROM hangfire.job AS j
WHERE j.statename IN ('Enqueued', 'Scheduled', 'Processing', 'Awaiting')
  AND j.invocationdata::text LIKE '%IFlowDefinition%';
```

**Zero rows** means nothing blocks the upgrade (1.17 – 1.34.x jobs name `System.Guid` where ≤ 1.16 jobs
named `IFlowDefinition`, so they do not match). Any rows: let them
finish on a 1.x worker first (they are usually long-scheduled polling steps or `WaitForSignal`
re-checks), or re-trigger those runs after the upgrade.

### 4.2 Cut over (pick one)

**A — Short maintenance window (simplest, recommended):**

1. Run the query in [4.1](#41-check-for--116-jobs); it must return zero rows.
2. Hold webhook traffic at your gateway, or accept that callers retry. A retry of a delivery 1.x already
   accepted is answered `409` (`nonce_seen`) by 2.0 when the trigger uses replay protection: the nonces
   are in the shared database.
3. **Stop every 1.x instance** (a normal shutdown, so Hangfire servers deregister). You do not have to
   wait for the queue to drain: jobs left **Enqueued** or **Scheduled** by 1.17+ stay in Hangfire
   storage and the 2.0 workers run them — entry steps, continuations, poll re-checks and `WaitForSignal`
   deadline checks alike (rehearsed). A job that was **Processing** when its server stopped is requeued by
   Hangfire and also runs on 2.0.
4. Deploy 2.0 to every instance and start them.
5. Release webhook traffic. Cron schedules need no action: a stopped deployment fires nothing, and 2.0
   re-registers every schedule — with its dashboard override, and paused ones stay paused — at startup.

> **Pausing schedules first?** Not needed, and on 1.x it has a side effect: pausing from the dashboard stores the
> schedule's current cron expression as its *override*, and resuming keeps it. A later manifest change of the cron
> then does not apply, because the stored override wins (with `Scheduler.PersistOverrides`, across restarts).
> The latest 2.x stores none. To remove one that is left over, set the expression of the manifest with
> [`PUT {base}/api/schedules/{jobId}/cron`](dashboard.md#schedule-management).

**B — Blue/green with separate Hangfire storage:** stand 2.0 up against a *new* Hangfire storage (a new
schema, `HangFire2`, or a separate database for Hangfire only — the FlowOrchestrator tables stay shared),
switch triggers and webhooks to it, and let the 1.x deployment drain its own queue before you retire it.
Runs started on 1.x finish on 1.x; new runs start on 2.0.

**Cron triggers fire once per deployment** while both are up: each deployment registers the recurring
jobs in its own Hangfire storage, and both read the same FlowOrchestrator tables. Before you start the
2.0 deployment, stop the 1.x side from firing schedules — run its Hangfire server without the recurring
job scheduler, or delete its `flow-*` recurring jobs from the 1.x Hangfire dashboard. Do **not** pause
the flows from either FlowOrchestrator dashboard for this: pause state lives in the shared database, so
it pauses the schedule in both deployments.

**Do not** do a rolling deployment that leaves 1.x and 2.0 instances consuming the **same** Hangfire
storage: a 1.x worker that picks up a 2.0 job fails it.

### 4.3 Inputs of untyped handlers

Step inputs now travel in the Hangfire job as JSON and reach handlers as JSON-shaped CLR values:
`string`, `long`, `double` (or `decimal` when `double` would drop digits the payload carried), `bool`,
`Dictionary<string, object?>`, `List<object?>`. Typed handlers (`IStepHandler<TInput>`) bind exactly as
before.

What changes for **untyped** handlers
(`ExecuteAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step)`) is objects: 1.x
Hangfire jobs serialised inputs with Newtonsoft `TypeNameHandling`, so a POCO or typed collection placed
in the inputs came back as that type. In 2.0 it arrives as a `Dictionary<string, object?>`:

```csharp
// before (Hangfire 1.x restored the POCO from "$type")
var address = (Address)step.Inputs["address"]!;
```

```csharp
// after: bind it yourself, or move the handler to IStepHandler<TInput>
var address = JsonSerializer.Deserialize<Address>(JsonSerializer.Serialize(step.Inputs["address"]))!;
```

Numbers are unaffected: Hangfire 1.x already returned JSON integers as `long` and reals as `double`.

> The three runtimes do not hand untyped handlers the same shapes: InMemory passes the original
> CLR objects, Service Bus passes `JsonElement`, Hangfire passes the shapes above. A handler that must
> run on more than one runtime should be typed (`IStepHandler<TInput>`), which binds the same way on all
> three.

---

## Step 5 — Fix what the new startup checks report

1.x quietly degraded in several situations; 2.0 refuses to start instead. The runtime and storage
checks throw from the `AddFlowOrchestrator(...)` call itself; the store checks throw when the engine is
first resolved; the step-key and flow-id checks throw when the flow-sync hosted service starts; those of
webhook triggers throw from `MapFlowDashboard(...)`. Either
way a misconfigured deployment fails at startup instead of misbehaving later. Message texts are quoted exactly so you can search logs.

| You see at startup | Cause | Fix |
|---|---|---|
| `No FlowOrchestrator runtime registered. Call options.UseHangfire() (package FlowOrchestrator.Hangfire), options.UseInMemoryRuntime() (package FlowOrchestrator.InMemory), or options.UseAzureServiceBusRuntime(...) (package FlowOrchestrator.ServiceBus) …` | No runtime selected. 1.x silently wired a Hangfire dispatcher that could not run without `UseHangfire()` | Call exactly one of the three |
| `The configured FlowOrchestrator runtime registered an IStepDispatcher but no IRecurringTriggerDispatcher. …` | A **custom** runtime registers a dispatcher but no recurring dispatcher / inspector | Register `IRecurringTriggerDispatcher` and `IRecurringTriggerInspector` too |
| `No FlowOrchestrator storage backend registered. Call options.UseSqlServer(), options.UsePostgreSql(), or options.UseInMemory() inside AddFlowOrchestrator(options => ...).` | No storage selected | Call one storage method, or register a custom backend ([Step 6](#custom-storage-backend)) |
| `… requires an IFlowRunRuntimeStore registration, but none was found. …` (named component: `FlowOrchestratorEngine`, `FlowSignalDispatcher` or `FlowRunRecoveryHostedService`) | A custom storage backend registers `IFlowRunStore` but not the runtime store. 1.x fell back to a legacy sequential mode with no claims and no recovery | Register your store as `IFlowRunRuntimeStore` too ([Step 6](#custom-storage-backend)) |
| `FlowOrchestratorEngine requires an IFlowRunControlStore registration, …` | Same, for the run-control store (cancel, timeout, idempotency) | Register it as `IFlowRunControlStore` |
| `Step key '…' contains '.', which is reserved as the runtime scope separator.` | A top-level step key contains `.`; runtime keys are `.`-joined scope paths (`loop.3.child`), so such a key was ambiguous | Rename the step (e.g. `send.email` → `send_email`), and update every `runAfter` / `@steps('…')` that references it. **Run history keeps the old key**: runs started before the rename show it under the old name |
| `Flow has a step with an empty key.` | A step registered under `""` | Give it a key |
| `Flow has no entry step (step with empty runAfter).` | No step outside the loops can start the run. A step without `RunAfter` *inside* a `ForEach` does not count: each trigger of such a flow failed in 1.x | Give the loop, or a step before it, no `RunAfter` |
| `Step keys '…' and '…' differ only by case; step keys must be unique ignoring case within a scope, because SQL Server compares them case-insensitively.` | Two steps in the same scope (top level, or the children of one `ForEach`) whose keys differ only by case. On SQL Server they shared one claim / dispatch / status row and the run never finished; the check applies to every provider so a flow behaves the same everywhere | Rename one of them, and update every `runAfter` / `@steps('…')` that references it. Run history keeps the old key |
| `Step key '…' contains ':', which is reserved as the outputs-key separator ("{stepKey}:input").` | A step key (at any level) contains `:`. Resolved inputs are stored under `"{stepKey}:input"` and trigger data under `"__trigger:data"`, so such a key could overwrite another step's inputs | Rename the step (e.g. `crm:sync` → `crm_sync`) and its references |
| `Step key '…' is N characters long; the maximum is 250 (the stores persist "{stepKey}:input" in a 256-character key column).` | A step key's flattened path (`loop.child`) exceeds `FlowGraphPlanner.MaxStepKeyLength`. SQL Server / PostgreSQL failed the first write of such a step with a truncation error | Shorten the key. Keys inside a `ForEach` also carry the iteration index at runtime (`loop.12.child`), so keep them well below the limit |
| `Flows '…' and '…' are both registered with id '…'. Flow ids must be unique: …` | Two **different** flow types share an `Id` (usually a copy-pasted `Guid`). In 1.x one silently shadowed the other | Give each flow its own stable `Id`. Registering the *same* type twice stays harmless |
| `Flow '…' (…), webhook trigger '…', sets webhookSignatureScheme to '…', which is neither a built-in scheme, …` | The name of the scheme is misspelled, or the scheme is not registered. Not checked with `EnforcementMode = Off` | Use a name from [Webhook hardening](webhook-hardening.md#per-publisher-cookbook), or register the scheme |
| `Flow '…' webhook trigger '…' sets webhookReplayToleranceSeconds = …, outside 0 … 2147483647. …` | The value is negative or too large | A number of seconds, or `0` for no replay protection |

> Changing a flow's `Id` makes it a new flow to the store: its run history, schedule overrides and
> enabled flag stay with the old id. Change the id of the flow that was being shadowed, not the one
> whose history you want to keep.

---

## Step 6 — Update custom extensions

Skip this step if the [Step 0 inventory](#step-0--before-you-start) found nothing.

### Removed and changed API

| 1.x | 2.0 | What to do |
|---|---|---|
| `IFlowRepository`, `FlowRepositoryExtensions.FindById`, `InMemoryFlowRepository` | **`FlowRegistry`** (`FlowOrchestrator.Core.Abstractions`) | Inject `FlowRegistry`; use `TryGetFlow(id, out var flow)` / `Find(id)` / `Flows`. Do not register a flow repository in custom backends |
| `IFlowExecutor`, `FlowExecutor` | removed (never called) | Delete registrations and constructor arguments |
| `new FlowOrchestratorEngine(…)` (hand-built engine) | **internal** — the engine cannot be constructed outside the library | Register with `AddFlowOrchestrator(o => …)` and inject `IFlowOrchestrator`; in tests use `FlowOrchestrator.Testing`'s `FlowTestHost` ([below](#hand-built-engines-and-tests)) |
| `new FlowSignalDispatcher(…)` | **internal** | Inject `IFlowSignalDispatcher`, which `AddFlowOrchestrator()` registers |
| `IRecurringTriggerSync.SyncTriggers(Guid, bool)` | `SyncTriggersAsync(Guid, bool, CancellationToken)` | `await` it; one Core implementation (`RecurringTriggerSync`) serves every runtime |
| hand-built `$"flow-{id}-{key}"` job ids | **`RecurringTriggerJobId`** | Build and parse with it |
| `EphemeralFlowScheduleStateStore` (Hangfire), `InMemory.InMemoryFlowScheduleStateStore` | `FlowOrchestrator.Core.Storage.InMemoryFlowScheduleStateStore` | Update the namespace; it now stores and returns copies |
| `FlowOrchestratorBuilder.HangfireEnabled`, `builder.UseHangfire()` (instance method) | `UseHangfire()` extension in `FlowOrchestrator.Hangfire` | Keep `using FlowOrchestrator.Hangfire;` |
| `AddFlowOrchestratorSqlServer(services, cs)`, `AddFlowOrchestratorPostgreSql(services, cs)` | removed (duplicates) | `AddFlowOrchestrator(o => o.UseSqlServer(cs))` or `new FlowOrchestratorBuilder(services).UseSqlServer(cs)` |
| `FlowOrchestratorOptions` (`ConnectionString`) | removed (never read) | Delete |
| `IOutputsRepository.EndScopeAsync` | removed | Delete your override |
| `IStepInstance.ScopeMoveNext` | removed | Delete the property from custom `IStepInstance` implementations |
| `StepMetadata.ShouldExecute`, `StepCollection.FindNextStep` | removed (legacy sequential mode) | Use the DAG planner's evaluation; there is no per-successor API any more |
| `StepCollection.FindParentStep` | removed | Walk `IScopedStep.Steps` yourself if you need it |
| `FlowGraphPlanner` / `IFlowGraphPlanner`, `FlowGraphEvaluation` (incl. `AllKnownStepKeys`), `FlowGraphValidationResult` | **internal** | The planner is an engine detail. Startup still fails an invalid manifest; read a run's step state through `IFlowRunStore.GetRunDetailAsync` |
| Other implementation types: `IStepExecutor` / `DefaultStepExecutor`, `ExecutionContextAccessor`, `StepLeaseKeeper`, `RecurringTriggerSync`, `IRunTimeoutEnforcer`, the Core hosted services (`FlowRunRecoveryHostedService`, `FlowStepLeaseHostedService`, `FlowTimeoutEnforcementHostedService`, `FlowUnsentDispatchRecoveryHostedService`), `FlowStoreHealthCheck`, the expression evaluators, the manifest JSON converters, `ActivityExtensions` | **internal** | Registered by `AddFlowOrchestrator()`. Depend on the public interface where one exists (`IExecutionContextAccessor`, `IRecurringTriggerSync`, `IFlowSignalDispatcher`); add the health check with `AddFlowOrchestratorHealthChecks()` |
| Built-in stores: `InMemoryFlowStore` / `InMemoryFlowRunStore` / `InMemoryOutputsRepository` / `InMemoryFlowSignalStore`, `SqlFlowStore` / `SqlFlowRunStore` / `SqlFlowScheduleStateStore` / `SqlWebhook*Store`, `PostgreSqlFlowStore` / `PostgreSqlFlowRunStore` / `PostgreSqlOutputsRepository` / `PostgreSqlFlowScheduleStateStore` / `PostgreSqlFlowSignalStore` / `PostgreSqlWebhook*Store`; and `HangfireFlowOrchestrator` | **internal** | Select them with `UseInMemory()` / `UseSqlServer(cs)` / `UsePostgreSql(cs)` / `UseHangfire()` (and `Add…WebhookHardening(cs)`), then resolve `IFlowStore` / `IFlowRunStore` / `IOutputsRepository` from DI. To decorate a store, wrap the interface registration |
| `IHangfireStepRunner.RunStepAsync(ctx, IFlowDefinition, step)` | removed (≤ 1.16 jobs) | See [Step 4](#step-4--move-the-hangfire-queue-across-hangfire-hosts-only) |
| `FlowSyncHostedService`, `FlowRetentionHostedService` (internal, in the Hangfire package) | internal, in `FlowOrchestrator.Core.Hosting` | Registered by `AddFlowOrchestrator()`; do not register them yourself |
| `FlowObservabilityOptions.EnableEventPersistence` | removed (run events are no longer persisted) | Delete the assignment |
| `IOutputsRepository.RecordEventAsync`, `FlowOrchestrator.Core.Storage.FlowEvent` | removed | Delete your implementation |
| `IFlowEventReader.GetRunEventsAsync` | removed; **`FlowRunTimeline.Build(run)`** (`FlowOrchestrator.Core.Storage`) derives the same `FlowEventRecord` list from `IFlowRunStore.GetRunDetailAsync(runId)` | Call it instead; delete your reader implementation and its registration |
| `LogEvents.EventPersistenceFailed` (EventId 3002) | removed; 3002 is retired | Drop alert rules on 3002 |
| direct queries on `FlowEvents` / `flow_events` | the table is no longer written | Read `GET {base}/api/runs/{runId}/events`, `FlowStepAttempts`, or OpenTelemetry spans |
| `IFlowOrchestrator.RetryStepAsync` returned the step's result after running it inline | returns a **`StepRetryResult`** (`Accepted` / `NotFailed` / `Conflict`) once the new attempt is dispatched | Do not read a step output from the return value; wait for the run (see [Step 7](#manual-retry-is-dispatched-and-accepts-only-a-failed-step)) |
| `IFlowRunStore.RetryStepAsync` → `Task` | `Task<bool>`: resets only a `Failed` step, atomically | Custom stores: see the checklist below |

### Custom storage backend

A 2.0 backend has to register these. The three run stores are the same instance:

```csharp
services.AddSingleton<MyRunStore>();
services.AddSingleton<IFlowRunStore>(sp => sp.GetRequiredService<MyRunStore>());
services.AddSingleton<IFlowRunRuntimeStore>(sp => sp.GetRequiredService<MyRunStore>()); // required since 2.0
services.AddSingleton<IFlowRunControlStore>(sp => sp.GetRequiredService<MyRunStore>()); // required since 2.0
services.AddSingleton<IFlowStore, MyFlowStore>();
services.AddSingleton<IOutputsRepository, MyOutputsRepository>();
// no IFlowRepository any more — FlowRegistry is built from AddFlow<T>() by Core
// no IFlowEventReader / RecordEventAsync any more — the run timeline is derived from step attempts
```

The other stores are optional, and each belongs to a feature that is missing without it. Without an `IFlowSignalStore` the host runs,
but every `WaitForSignal` step fails and no signal can be delivered. See [Custom Backend](storage.md#custom-backend) for the list.

If your backend stored run events, delete `RecordEventAsync`, the `IFlowEventReader` implementation and
registration, and the event-row delete in `CleanupAsync`. The dashboard's Events drawer now reads
`GetRunDetailAsync`, so make sure it returns `FlowStepRecord.Attempts` (one entry per execution, with
start / end / status / error) — that is what the timeline is built from.

Then check your implementation against the 1.34.3 storage fixes, which define the contract precisely:

- [ ] **`ResetCascadeSkippedDependentsAsync`** clears claim and dispatch rows **only** for keys whose
      step row was a `PrerequisitesUnmet` skip that this call reset — never for succeeded or
      `When`-skipped steps. Otherwise a retried run can execute an already-succeeded step again.
- [ ] **Insert-if-absent operations** (`TryClaimStepAsync`, `TryRecordDispatchAsync`,
      `TryRegisterIdempotencyKeyAsync`, webhook nonces) are atomic under concurrency and return `false`
      for the loser — never throw a duplicate-key error. On SQL Server use
      `WITH (UPDLOCK, HOLDLOCK)`; on PostgreSQL `INSERT … ON CONFLICT DO NOTHING`.
- [ ] Trigger headers read back from storage use a case-insensitive dictionary
      (`StringComparer.OrdinalIgnoreCase`), and are a snapshot taken at save time, not the caller's
      dictionary.
- [ ] **Idempotency keys** go through `IdempotencyKeyStorage.Normalize` before they are stored or looked up
      (trim, lower-case, and a `sha256:` digest for keys over 256 characters), and the copy passed to
      `ConfigureRunAsync` through `IdempotencyKeyStorage.ToStorageForm`. That is what the built-in stores
      do, so a key deduplicates the same way whichever backend you move to.
- [ ] **`IFlowRunControlStore.TryTakeOverStaleIdempotencyKeyAsync`** (new in 2.0, no default
      implementation) re-points a key from `staleRunId` to `newRunId` and returns the key's owner after
      the call: `newRunId` when it won, otherwise the current owner, or `null` when no key is registered.
      It takes over only when, in **one atomic operation**, the key still maps to `staleRunId`, the
      registration is at least `reservationTimeout` old on the clock that stamped it, and the stale run
      has **no dispatch-ledger row and no step row**. The same operation re-stamps the registration time
      and sets the stale run's cancel latch, creating its control record if it has none and keeping an
      earlier cancel reason (`IdempotencyKeyStorage.TakenOverCancelReason`). Exactly one of N concurrent
      callers may win. The started-work probe must also exclude a concurrent first insert into the ledger
      or step table until the latch commits. The built-in stores use `HOLDLOCK` key-range locks on SQL
      Server. On PostgreSQL they use a per-run advisory lock: the takeover holds it exclusively, and every
      ledger or step-row write holds it shared. Both block only the run being taken over. Returning
      `staleRunId` unconditionally compiles, but keeps the 1.x behaviour: a delivery whose trigger died
      after registering its key is lost.
- [ ] **`MarkTimedOutAsync`** returns `false` without writing when the timeout is already latched **or a
      cancel was already requested** (a user cancel wins), and keeps an existing `CancelReason` when
      `reason` is `null`. **`ConfigureRunAsync`** is an upsert that keeps the cancel / timeout fields of an
      existing record.
- [ ] **`IFlowSignalStore.DeliverSignalAsync`** delivers only to a waiter that is undelivered **and live**
      (`ExpiresAt` null or later than the store's clock, judged in the same atomic write that stamps
      `DeliveredAt`), oldest first, and returns `SignalDeliveryStatus.Expired` — writing nothing — when the
      only undelivered waiters are expired. An expired waiter must not block a live one sharing its name.
- [ ] Signal names and run-status filters compare case-insensitively (`RunStatusNames.Canonicalize` maps a
      status filter onto the persisted spelling without giving up an index).
- [ ] The conditional transitions added in 2.0 have **no default implementation**, and each must be one
      atomic step (a conditional `UPDATE` and its row count, inside one transaction):
      - `IFlowRunStore.TryCompleteRunningStepAsync` — completes a step only while it is `Running`
        (the `ForEach` settle);
      - `IFlowRunStore.RetryStepAsync` — `Failed` → `Running`, run back to `Running`, claim and ledger
        rows deleted, or nothing at all;
      - `IFlowRunRuntimeStore.ReleaseOrphanedClaimsAsync` — deletes claims with no step row older than
        the given age (on the clock that stamped them) together with their ledger rows.
- [ ] Step execution leases (2.0) have **no default implementation**. The engine claims every step through
      `IFlowRunRuntimeStore.TryAcquireStepLeaseAsync` when leases are on (the default), so a store without them
      cannot run a step:
      - `TryAcquireStepLeaseAsync` — inserts the claim with fence 1, or takes over a lease that **expired** on
        the store's clock while the step had no status row or a `Running` / `Pending` one (fence + 1). It must
        lock the lease first and read the status after, so a fenced completion that committed first is seen;
      - `TryRecordLeasedStepCompleteAsync` — the step and attempt writes of `RecordStepCompleteAsync`, only
        while the stored fence still matches, in the same transaction; a terminal status ends the lease;
      - `RenewStepLeasesAsync`, `ReleaseStepLeaseAsync` (fenced claim delete), `PinStepLeaseAsync` (the lease
        never expires again) and `LeaseExpiredStepLeasesAsync` (the sweep's selection, exclusive across callers).
      - Keep the fence monotonic: a released or completed lease is retired, not deleted, so the next attempt's
        fence is higher than any earlier one. A claim with no lease (`TryClaimStepAsync`) stays permanent.
- [ ] `RecordSkippedStepAsync` writes the step row and its attempt row in one transaction.
- [ ] `IFlowStore.GetByIdAsync` returns the `ManifestJson` that `SaveAsync` stored (byte-identical, or JSON
      that is structurally equal). During a rolling deploy the engine compares it with its own manifest to
      decide whether a step it does not know belongs to a newer version (hand it back) or was removed
      (record it `Skipped`). A store that drops the column (`null`) gets the removed-step answer every time,
      which is the 1.x behaviour.
- [ ] The **frontier reads** the 2.0 continuation makes on every step completion (#189 P0-1) have **no
      default implementation** — falling back to the whole-run read would quietly keep the engine O(n²) in a
      long `ForEach`:
      - `IFlowRunRuntimeStore.GetStepStatusesAsync(runId, keys)` — the rows of just these keys, absent keys
        omitted, an ordinal-keyed map; point lookups on `(RunId, StepKey)`, chunked if your provider limits
        parameters per statement;
      - `IFlowRunRuntimeStore.HasRunningOrPendingStepAsync(runId)` — whether any row of the run is
        `Running` or `Pending`; back it with an index holding only those rows, because the completion gate
        asks it on every completion that dispatched nothing;
      - `IFlowRunRuntimeStore.CountSettledIterationsAsync(runId, loopKey, iterations, bodyKeys)` — how many
        iterations `i < iterations` have every `"{loopKey}.{i}.{child}"` row terminal (anything but
        `Running` / `Pending`), counting only canonical decimal indices and only the listed direct children
        (not a nested loop's `"{loopKey}.{i}.{child}.{j}.{grandchild}"` rows). Return one number; do not
        page rows back to the engine.

      All three must observe **every write committed before the call started**: run each as its own
      statement on the primary, never inside a transaction opened earlier and never on a read replica. That
      is the write-skew rule the frontier read depends on — two steps that unlock one join concurrently must
      not both miss it — and `tests/shared/FrontierStoreContract.cs` is the contract the built-in stores
      pass (link it into your own test project and derive one class, as the built-in stores' tests do).
- [ ] Optional members with default implementations (`IsStepClaimedAsync`, `IsStepDispatchedAsync`,
      `GetStepAsync`, `SearchRunsAsync`, …) are worth overriding with point queries: the defaults fetch
      whole sets.

### Hand-built engines and tests

`FlowOrchestratorEngine`, its planner and step executor, and the built-in stores are `internal` in 2.0, so
tests and tools can no longer construct them. Build them through DI instead:

- **Flow tests** — use `FlowOrchestrator.Testing`'s `FlowTestHost.For<TFlow>()…BuildAsync()`
  ([Testing](testing.md)). It wires the in-memory storage and runtime through `AddFlowOrchestrator()` and
  needs no Hangfire.
- **Tools and custom hosts** — call
  `services.AddFlowOrchestrator(o => { o.UseInMemory(); o.UseInMemoryRuntime(); o.AddFlow<MyFlow>(); })`
  (or your production storage and runtime), build the provider, and resolve `IFlowOrchestrator`,
  `IFlowStore`, `IFlowRunStore` and `IOutputsRepository` from it.

---

## Step 7 — Review the behaviour changes

### Dashboard without authentication is read-only outside `Development` (since 1.34.2)

When neither `FlowDashboard:BasicAuth` nor `FlowDashboard:Authorization` is configured and the host does
not run in `Development`:

- every state-changing call (trigger, re-run, retry, cancel, signal, enable / disable, cron changes)
  answers **`403`**;
- webhook secrets, HMAC keys and secret-looking payload values are **masked**;
- startup logs EventId **4103** (Error).

Fix it properly by configuring authentication — see [Securing the dashboard](dashboard-security.md):

```json
{
  "FlowDashboard": {
    "BasicAuth": { "Username": "ops", "Password": "<from a secret store>" }
  }
}
```

If access is already restricted in front of the dashboard (private network, gateway auth) and you want
the previous behaviour, opt in explicitly — startup then logs EventId 4104 (Error) so the decision stays
visible:

```json
{ "FlowDashboard": { "AllowAnonymousOperators": true } }
```

`Development` hosts are unchanged (EventId 4105, Warning).

### Signal endpoint: per-signal authorization and bearer tokens

New and opt-in: a `WaitForSignal` step can restrict who may deliver its signal (`allowedRoles` /
`authorizationPolicy`), and `FlowDashboard:Authorization:AdditionalAuthenticationSchemes` lets API clients
sign in with a bearer token — see [WaitForSignal → Security](wait-for-signal.md#security). Existing flows and
configuration behave as before, except:

- **a signal for a run whose flow the dashboard host does not register is refused with `403` for every
  caller** (EventId `4108`), because the dashboard cannot read the step's restriction without the manifest.
  Hosts that register every flow with `AddFlow` are unaffected. In a split deployment whose dashboard host
  has no flows, register the same flows there, or restore the 1.x operator rule explicitly (startup then logs
  EventId `4109`, Warning):

  ```json
  { "FlowDashboard": { "Authorization": { "UnregisteredFlowSignals": "OperatorRule" } } }
  ```

- `GET …/api/me` reports a caller signed in through an additional (bearer) scheme as `method: "bearer"`,
  `canSignOut: false`;
- a request with an `Authorization` header other than Basic that no scheme accepts answers **`401`** instead
  of redirecting to the identity provider, page requests included;
- `POST …/signals/{name}` checks the run before the body: a missing run answers `404` to operators and `403`
  to everyone else even when the body is not valid JSON (it used to be `400`).

### Step inputs are resolved in a single pass (since 1.34.2)

Each manifest input is classified once from the manifest's own text. A value substituted from the
trigger or from a step output is passed to the handler **verbatim**, never evaluated again as an
expression. Expressions written in the manifest resolve exactly as before. The only flows that change
are ones that (knowingly or not) let a trigger payload inject `@steps(…)` / `@triggerBody()`
expressions — the vulnerability fixed by GHSA-8248-pg9c-cp7c.

### Webhook security now enforces by default

`WebhookSecurityOptions.EnforcementMode` defaults to `Enforce` (1.x: `Off`). Under the old default the
pipeline accepted every request before any gate ran, so the gates a trigger declared — signature scheme
and HMAC key, IP allow / deny, rate limit, replay tolerance — were not applied. After upgrading they are.

- A trigger with no gate inputs behaves exactly as before, unless the host sets a default for all webhooks. `UseReplayProtection(...)` and
  `UseRateLimit(...)` apply to every trigger now. With replay protection, a request without a signature needs a timestamp header
  (`X-Webhook-Timestamp`, Unix seconds) and is answered `409` without it. Set `webhookReplayToleranceSeconds = 0` on a trigger whose
  senders cannot send one.
- A trigger with gate inputs whose senders do not satisfy them now gets `401` (signature), `403` (IP),
  `429` (rate limit) or `409` (replay) instead of `200`.

Before upgrading, check `/flows/api/webhooks/stats` or the delivery log under `Audit` for a release cycle, or set
the mode explicitly to keep the old behaviour while you fix senders:

```csharp
builder.Services.AddFlowDashboard(builder.Configuration, opts => opts.UseWebhookSecurity(sec =>
    sec.UseEnforcementMode(WebhookEnforcementMode.Audit)));   // or .Off
```

### Manual retry is dispatched, and accepts only a failed step

The dashboard Retry button (`POST {base}/api/runs/{runId}/steps/{stepKey}/retry`) and
`IFlowOrchestrator.RetryStepAsync` used to run the step's handler inline, inside the HTTP request, while
the response said "retry enqueued". Two concurrent retries could also run the handler twice at once. Now:

- the retry resets the step with a compare-and-swap on `Failed` and **dispatches** the new attempt through
  the runtime; the call returns as soon as it is queued, and the result arrives through the run like any
  other attempt;
- **only a `Failed` step can be retried.** A `Succeeded`, `Skipped` (including one skipped because the run
  was cancelled or timed out) or still-running step is refused: the endpoint answers `400`, the engine
  returns `StepRetryOutcome.NotFailed`, and nothing changes. 1.x allowed the engine call on any step;
- of two concurrent retries, one is accepted and the other gets **`409`** (`StepRetryOutcome.Conflict`).

The response body for an accepted retry is unchanged. If a script read the step's outcome right after the
retry call, poll `GET {base}/api/runs/{runId}` instead.

### Smaller changes

- **The continuation reads the frontier, not the whole run** (#189 P0-1). After a step completes, the
  engine reads and classifies only that step's dependents (and their dependencies); the run's whole status
  map is read only when nothing is left running or pending, to decide whether to close it. Two visible
  consequences: a step whose `RunAfter` accepts *any* status of a predecessor (an empty status list) is
  dispatched when that predecessor completes, no longer earlier by some unrelated step's completion while
  the predecessor was still `Running` or `Pending`; and a continuation that died between a step's completion
  write and its dispatches (a crash, or a dispatcher call that failed after the completion was recorded) is
  finished when the runtime delivers the step's message again (2.0.3), or by startup recovery — no longer by
  whichever step happens to complete next.
- A step whose start cannot be recorded (the run-control read or the start write throws) is no longer run
  anyway: the engine releases its claim and rethrows, so the runtime retries the job. Startup recovery and
  the timeout sweep release a claim left without a step row by a crashed worker once it is older than
  `FlowRunControlOptions.OrphanedClaimTimeout` (default 60 s; `null` turns it off).
- **Step execution leases.** A step is claimed under a lease (`FlowRunControlOptions.StepLeaseDuration`,
  default 60 s) that the process running it renews every `StepLeaseRenewInterval` (20 s). When the worker
  dies — killed mid-handler, between its claim and its start write, or between its handler and its
  completion write — the lease expires: the runtime's redelivery takes the step over, and the new
  `FlowStepLeaseHostedService` redelivers it when the runtime does not. In 1.x such a claim never expired,
  every redelivery exited as a duplicate, and the run stayed `Running` until an operator intervened. The
  step therefore runs again after a crash (at-least-once execution of the interrupted attempt, as in
  Temporal); a live handler is never taken over however long it runs. Every write of an attempt is fenced
  by its lease, so a stalled worker that comes back after a takeover cannot overwrite the new owner's
  outcome. `StepLeaseDuration = null` restores the 1.x claim. Claims written by 1.x have no lease and stay
  permanent, so a step that was mid-flight when you stopped 1.x is not recovered by the lease (it was not
  in 1.x either).
- A step whose dispatch-ledger row was written but whose send never returned (a replica killed mid-send, a
  send hung in the broker client) is re-delivered by the new `FlowUnsentDispatchRecoveryHostedService` once
  the row is older than `FlowRunControlOptions.UnsentDispatchTimeout` (default 60 s; `null` turns it off).
  The SQL Server / PostgreSQL migrator adds one filtered index on the dispatch ledger for it. A custom
  `IFlowRunStore` must implement `LeaseUnsentDispatchesAsync` (no default implementation; returning an empty list
  keeps steps whose hand-off never returned stranded).
- `@triggerHeaders()['name']` is case-insensitive in every step on SQL Server / PostgreSQL storage
  (1.34.3); it used to be case-sensitive after the entry step. InMemory storage now does the same even
  when the trigger was raised with an ordinal dictionary.
- **PostgreSQL:** signal names (`POST {base}/api/runs/{runId}/signals/{name}`) and the run-list status
  filter (`?status=failed`) are case-insensitive, as they already were on SQL Server and InMemory. A
  duplicate signal delivery that races the first one now gets `409` (already delivered) instead of `404`.
- A signal sent after its `WaitForSignal` step's `timeoutSeconds` deadline is refused on every store:
  `SignalDeliveryStatus.Expired`, HTTP **`410`**, nothing written. 1.x recorded it, and a signal landing
  before the step's safety-net invocation resumed the step past its timeout. A `switch` over
  `SignalDeliveryStatus` needs the new `Expired` case.
- An idempotency key longer than 256 characters is accepted on SQL Server / PostgreSQL (it returned `500`)
  and stored as a `sha256:` digest; shorter keys are stored exactly as before.
- **In-flight runs and manifest changes.** A run is not pinned to the manifest it started under, unless you ask for
  it with [`UseManifestPinning()`](manifest-pinning.md) (2.2): every decision uses the manifest of the worker taking it, on every runtime — so a step added to a deployed flow
  runs in in-flight runs whose prerequisites it finds satisfied, including a new entry step. What changed in
  2.0 is the rolling-deploy window: a replica that has not restarted yet and is handed a step of the new
  version no longer records it `Skipped` (which cascade-skipped its dependents and could end the run
  `Skipped`); it hands the step back for a replica that knows it (EventId 3020). A step queued before a
  deploy that removed it is recorded `Skipped` (EventId 3021), and the in-memory runtime's startup recovery
  now redelivers such a step instead of leaving the run open for ever. See
  [Versioning Flows](versioning.md#the-rule--in-flight-runs-follow-the-latest-manifest), rewritten for 2.0 —
  the 1.x page claimed in-flight runs kept the graph they started with, which was never the case.
- A run the user cancelled stays `Cancelled` even when its deadline passes while the cancel is being
  recorded; it used to be relabelled `TimedOut`, and a later retry could then clear the cancel.
- The Hangfire package no longer brings the OpenTelemetry SDK or `Microsoft.Extensions.Logging`
  transitively. Hosts on the generic host are unaffected; a bare `new ServiceCollection().AddLogging()`
  needs a direct `Microsoft.Extensions.Logging` reference.
- New hosting log events 5000–5005 (flow sync, cron sync, retention). The Hangfire recurring dispatcher
  logs register / remove as EventIds 3100 / 3101. Update alert rules that matched old
  messages.

### Changes after 2.0.0

What a host that comes from 1.34 can notice, with the version that brought it. The
[release notes](https://github.com/hoangsnowy/FlowOrchestrator/blob/main/CHANGELOG.md) have the rest.

- **An unavailable database is answered with `503` and `Retry-After`** by the dashboard API and the webhook endpoint (2.0.1). It
  was a `500`.
- **A trigger whose run cannot be recorded fails** (2.3), and no step has run by then. 1.34 logged the failure, ran the steps, and
  answered with the id of a run that did not exist. The caller has to send the request again. A repeated request with the same
  idempotency key is only answered as a duplicate once the first one has started its run.
- **A host does not start with a webhook whose key nothing checks** (2.3.2): `webhookHmacKey` without `webhookSignatureScheme`, a key without a value, or an IP list or limit that cannot be read. The message names the flow, the
  trigger and what to change. With `EnforcementMode = Off`, only a `webhookSecret` without a value stops it. Some requests that got through before are refused; see the release notes. 1.34.10 has the same checks for `Enforce` and
  `Audit`, but not for limits. With `Off`, its default, it starts, and refuses each delivery to a webhook whose `webhookSecret` has no value with `401`.
- **`MapFlowDashboard()` needs `AddFlowDashboard(...)`** (2.3.2). The call was optional in 1.34. A host without it does not start, and the message says so.
- **Viewers of the dashboard see less** (2.3.2 and 1.34.10): the type of an exception without its message, a mask for what looks like a secret in the evaluation of a `When` clause and in JSON inside a string, and no search in
  payloads.
- **A step whose type has no handler fails** (2.4). It was recorded `Skipped`, and the steps that need it were skipped too. Each host names the
  step types without a handler when it starts (Warning, EventId 5036). Register the handler and retry the step.
- **A `ForEach` over something that is no list fails** (2.4), for example an object, a number, or an expression with a typing error.
  It succeeded without an iteration. A missing value or an empty text is still a loop without iterations. A request header is read
  as a list: a JSON array, or values with commas between them.
- **A step with a `RunAfter` without statuses waits until its predecessor has ended** (2.4). When a host started in between, the step
  could run, or be skipped, while the predecessor was still at work.
- **The Service Bus runtime runs 32 steps of a flow at once on each host** (2.4), not 8. Set
  `MaxConcurrentCallsPerSubscription = 8` to keep the old number. See
  [Service Bus concurrency](production-checklist.md#service-bus-concurrency).
- **The start and the end of each run are logged** (2.4) as Information, EventIds 1000 and 1001; the end of a failed or timed-out run
  is a Warning.
- **Each step that fails is logged as an Error** (2.4), EventId 2002, also when its handler returns `Failed` instead of throwing, and when a `WaitForSignal` step reaches its timeout. Before, only an exception was logged. Look at alerts that
  count error-level events.

---

## Step 8 — Database

The SQL Server and PostgreSQL migrators still run automatically at startup. On a 1.34.x database they
only **add** objects — nothing is rewritten or deleted, and no row changes. This is the complete list, with the
version that brought each object. A 2.x version that is not named adds nothing:

| Backend | Since | Added on a 1.34.x database | Why |
|---|---|---|---|
| SQL Server / Azure SQL | 2.0 | columns `FlowRuns.IdText`, `FlowRuns.RunSearchText` (computed, not persisted); indexes `IX_FlowRuns_IdText`, `IX_FlowRuns_StartedAt_Search` | run search — [below](#run-search-columns-and-indexes-sql-server--azure-sql) |
| | 2.0 | filtered index `IX_FlowStepDispatches_Unsent` on `FlowStepDispatches([DispatchedAt]) WHERE [DispatchJobId] IS NULL` | unsent-dispatch recovery ([Step 7](#smaller-changes)); holds only in-flight rows |
| | 2.0 | filtered index `IX_FlowSteps_RunId_Open` on `FlowSteps([RunId]) INCLUDE ([StepKey]) WHERE [Status] IN (N'Running', N'Pending')` | the completion gate's open-row check ([Step 7](#smaller-changes)); holds only running and pending steps; built like the run-search indexes — online in the background, or offline at startup only up to 2 000 000 rows |
| | 2.0 | nullable column `WebhookReplayNonces.RegistrationId` (`UNIQUEIDENTIFIER`) | lets a rejected delivery release only its own replay nonce; `NULL` on rows written by 1.x, which simply never match a release |
| | 2.0 | table `FlowStepLeases` with filtered index `IX_FlowStepLeases_Live` | step execution leases ([Step 7](#smaller-changes)); a new table, so `FlowStepClaims` is not altered |
| | 2.0 | table `FlowServers`; nullable column `FlowStepAttempts.ServerId` (`NVARCHAR(128)`) | the [Servers page](dashboard.md#servers): one row per host, and which host ran an attempt |
| | 2.0.1 | table `FlowLoopProgress` | how far each `ForEach` has got, so that long loops stay fast |
| | 2.2 | tables `FlowManifestVersions` and `FlowStepParks` (with index `IX_FlowStepParks_NextAttemptAt`); nullable columns `FlowRuns.ManifestHash`, `FlowRuns.FlowVersion`, `FlowServers.HonoursPins` | [pinned runs](manifest-pinning.md); added also when you pin nothing |
| | 2.2 | nullable column `FlowStepDispatches.DispatchToken` (`UNIQUEIDENTIFIER`) | a late answer about one dispatch of a step does not change the next one |
| PostgreSQL | 2.0 | index `ix_flow_runs_run_search_trgm` (built `CONCURRENTLY` in the background) | run search — [below](#run-search-index-postgresql) |
| | 2.0 | partial index `ix_flow_step_dispatches_unsent` on `flow_step_dispatches(dispatched_at) WHERE dispatch_job_id IS NULL` | unsent-dispatch recovery |
| | 2.0 | partial index `ix_flow_steps_run_id_open` on `flow_steps(run_id) INCLUDE (step_key) WHERE status IN ('Running', 'Pending')` (built `CONCURRENTLY` in the background) | the completion gate's open-row check |
| | 2.0 | nullable column `webhook_replay_nonces.registration_id` (`uuid`) | as for SQL Server |
| | 2.0 | table `flow_step_leases` with partial index `ix_flow_step_leases_live` | as for SQL Server |
| | 2.0 | table `flow_servers`; nullable column `flow_step_attempts.server_id` (`varchar(128)`) | as for SQL Server |
| | 2.0.1 | table `flow_loop_progress` | as for SQL Server |
| | 2.2 | tables `flow_manifest_versions` and `flow_step_parks` (with index `ix_flow_step_parks_next_attempt_at`); nullable columns `flow_runs.manifest_hash`, `flow_runs.flow_version`, `flow_servers.honours_pins` | as for SQL Server |
| | 2.2 | nullable column `flow_step_dispatches.dispatch_token` (`uuid`) | as for SQL Server |

1.34.x keeps working against the upgraded database (it ignores every object above), which is what makes
the [rollback](#rollback) below possible. The run events table is left in place — see
[below](#the-run-events-table-is-no-longer-used).

To run all of it ahead of the deployment instead of at the first start, apply the statements in this
section, those for the search indexes further down included, with `sqlcmd -I` (SQL Server) or `psql`
(PostgreSQL); the migrators skip whatever exists. Adding a column waits for the transactions that are open on
the table, and holds up other work on it meanwhile, so choose a quiet moment:

```sql
-- SQL Server / Azure SQL — the two indexes on FlowRuns are in the next section
-- 2.0
IF COL_LENGTH(N'FlowRuns', N'IdText') IS NULL
    ALTER TABLE [FlowRuns] ADD [IdText] AS CONVERT(CHAR(36), [Id]);
IF COL_LENGTH(N'FlowRuns', N'RunSearchText') IS NULL
    ALTER TABLE [FlowRuns] ADD [RunSearchText] AS
        CAST(LOWER(CONCAT(CONVERT(CHAR(36), [Id]), N'|', [FlowName], N'|', [TriggerKey], N'|', [Status], N'|', [BackgroundJobId])) AS NVARCHAR(800))
        COLLATE Latin1_General_100_BIN2;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_FlowStepDispatches_Unsent' AND object_id = OBJECT_ID(N'[FlowStepDispatches]'))
    CREATE INDEX IX_FlowStepDispatches_Unsent ON [FlowStepDispatches]([DispatchedAt]) WHERE [DispatchJobId] IS NULL;
IF COL_LENGTH(N'WebhookReplayNonces', N'RegistrationId') IS NULL
    ALTER TABLE [WebhookReplayNonces] ADD [RegistrationId] UNIQUEIDENTIFIER NULL;
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'FlowStepLeases')
BEGIN
    CREATE TABLE [FlowStepLeases] (
        [RunId]         UNIQUEIDENTIFIER NOT NULL,
        [StepKey]       NVARCHAR(256)    NOT NULL,
        [Fence]         BIGINT           NOT NULL,
        [Owner]         NVARCHAR(128)    NOT NULL,
        [ExpiresAt]     DATETIMEOFFSET   NULL,
        [RedeliveredAt] DATETIMEOFFSET   NULL,
        CONSTRAINT PK_FlowStepLeases PRIMARY KEY ([RunId], [StepKey])
    );
    CREATE INDEX IX_FlowStepLeases_Live ON [FlowStepLeases]([ExpiresAt]) WHERE [ExpiresAt] IS NOT NULL;
END
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'FlowServers')
    CREATE TABLE [FlowServers] (
        [ServerId]        NVARCHAR(128)  NOT NULL,
        [MachineName]     NVARCHAR(256)  NOT NULL,
        [ProcessId]       INT            NOT NULL,
        [Runtime]         NVARCHAR(64)   NOT NULL,
        [Version]         NVARCHAR(128)  NULL,
        [StartedAt]       DATETIMEOFFSET NOT NULL,
        [LastHeartbeatAt] DATETIMEOFFSET NOT NULL,
        [ActiveStepCount] INT            NOT NULL DEFAULT 0,
        [FlowCount]       INT            NOT NULL DEFAULT 0,
        CONSTRAINT PK_FlowServers PRIMARY KEY ([ServerId])
    );
IF COL_LENGTH(N'FlowStepAttempts', N'ServerId') IS NULL
    ALTER TABLE [FlowStepAttempts] ADD [ServerId] NVARCHAR(128) NULL;
-- 2.0.1
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'FlowLoopProgress')
    CREATE TABLE [FlowLoopProgress] (
        [RunId]         UNIQUEIDENTIFIER NOT NULL,
        [LoopStepKey]   NVARCHAR(256)    NOT NULL,
        [SettledPrefix] INT              NOT NULL DEFAULT 0,
        [Epoch]         INT              NOT NULL DEFAULT 0,
        [BodySignature] INT              NOT NULL DEFAULT 0,
        CONSTRAINT PK_FlowLoopProgress PRIMARY KEY ([RunId], [LoopStepKey])
    );
-- 2.2
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'FlowManifestVersions')
    CREATE TABLE [FlowManifestVersions] (
        [FlowId]        UNIQUEIDENTIFIER NOT NULL,
        [ManifestHash]  CHAR(64) COLLATE Latin1_General_BIN2 NOT NULL,
        [FlowVersion]   NVARCHAR(64)     NOT NULL,
        [FormatVersion] TINYINT          NOT NULL,
        [SnapshotJson]  NVARCHAR(MAX)    NOT NULL,
        [CreatedAt]     DATETIMEOFFSET   NOT NULL DEFAULT SYSDATETIMEOFFSET(),
        CONSTRAINT PK_FlowManifestVersions PRIMARY KEY ([FlowId], [ManifestHash])
    );
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'FlowStepParks')
BEGIN
    CREATE TABLE [FlowStepParks] (
        [RunId]         UNIQUEIDENTIFIER NOT NULL,
        [StepKey]       NVARCHAR(256)    NOT NULL,
        [ParkId]        UNIQUEIDENTIFIER NOT NULL,
        [FlowId]        UNIQUEIDENTIFIER NOT NULL,
        [StepType]      NVARCHAR(256)    NOT NULL,
        [InputsJson]    NVARCHAR(MAX)    NULL,
        [PrincipalId]   NVARCHAR(MAX)    NULL,
        [Reason]        TINYINT          NOT NULL,
        [Detail]        NVARCHAR(512)    NULL,
        [FirstParkedAt] DATETIMEOFFSET   NOT NULL,
        [NextAttemptAt] DATETIMEOFFSET   NOT NULL,
        [WokenAt]       DATETIMEOFFSET   NULL,
        [ReportedAt]    DATETIMEOFFSET   NULL,
        CONSTRAINT PK_FlowStepParks PRIMARY KEY ([RunId], [StepKey])
    );
    CREATE INDEX IX_FlowStepParks_NextAttemptAt ON [FlowStepParks]([NextAttemptAt]);
END
IF COL_LENGTH(N'FlowRuns', N'ManifestHash') IS NULL
    ALTER TABLE [FlowRuns] ADD [ManifestHash] CHAR(64) COLLATE Latin1_General_BIN2 NULL;
IF COL_LENGTH(N'FlowRuns', N'FlowVersion') IS NULL
    ALTER TABLE [FlowRuns] ADD [FlowVersion] NVARCHAR(64) NULL;
IF COL_LENGTH(N'FlowServers', N'HonoursPins') IS NULL
    ALTER TABLE [FlowServers] ADD [HonoursPins] BIT NULL;
IF COL_LENGTH(N'FlowStepDispatches', N'DispatchToken') IS NULL
    ALTER TABLE [FlowStepDispatches] ADD [DispatchToken] UNIQUEIDENTIFIER NULL;
-- Optional: the migrator builds this one itself without blocking (online in the background where the edition
-- allows it; offline at startup only while FlowSteps has at most 2 000 000 rows; otherwise warning 7220).
-- On a large table and an edition without online builds, run it here in a maintenance window. Add
-- WITH (ONLINE = ON) where the edition allows it.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_FlowSteps_RunId_Open' AND object_id = OBJECT_ID(N'[FlowSteps]'))
    CREATE INDEX IX_FlowSteps_RunId_Open ON [FlowSteps]([RunId]) INCLUDE ([StepKey]) WHERE [Status] IN (N'Running', N'Pending');
```

```sql
-- PostgreSQL — the trigram index is in "Run-search index (PostgreSQL)" below
-- 2.0
CREATE INDEX IF NOT EXISTS ix_flow_step_dispatches_unsent ON flow_step_dispatches (dispatched_at) WHERE dispatch_job_id IS NULL;
ALTER TABLE webhook_replay_nonces ADD COLUMN IF NOT EXISTS registration_id uuid NULL;
CREATE TABLE IF NOT EXISTS flow_step_leases (
    run_id uuid NOT NULL, step_key varchar(256) NOT NULL, fence bigint NOT NULL, owner varchar(128) NOT NULL,
    expires_at timestamptz NULL, redelivered_at timestamptz NULL, PRIMARY KEY (run_id, step_key));
CREATE INDEX IF NOT EXISTS ix_flow_step_leases_live ON flow_step_leases (expires_at) WHERE expires_at IS NOT NULL;
CREATE TABLE IF NOT EXISTS flow_servers (
    server_id varchar(128) NOT NULL PRIMARY KEY, machine_name varchar(256) NOT NULL, process_id int NOT NULL,
    runtime varchar(64) NOT NULL, version varchar(128) NULL, started_at timestamptz NOT NULL,
    last_heartbeat_at timestamptz NOT NULL, active_step_count int NOT NULL DEFAULT 0, flow_count int NOT NULL DEFAULT 0);
ALTER TABLE flow_step_attempts ADD COLUMN IF NOT EXISTS server_id varchar(128) NULL;
-- 2.0.1
CREATE TABLE IF NOT EXISTS flow_loop_progress (
    run_id uuid NOT NULL, loop_step_key varchar(256) NOT NULL, settled_prefix int NOT NULL DEFAULT 0,
    epoch int NOT NULL DEFAULT 0, body_signature int NOT NULL DEFAULT 0, PRIMARY KEY (run_id, loop_step_key));
-- 2.2
CREATE TABLE IF NOT EXISTS flow_manifest_versions (
    flow_id uuid NOT NULL, manifest_hash varchar(64) NOT NULL, flow_version varchar(64) NOT NULL,
    format_version smallint NOT NULL, snapshot_json text NOT NULL, created_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (flow_id, manifest_hash));
CREATE TABLE IF NOT EXISTS flow_step_parks (
    run_id uuid NOT NULL, step_key varchar(256) NOT NULL, park_id uuid NOT NULL, flow_id uuid NOT NULL,
    step_type varchar(256) NOT NULL, inputs_json text NULL, principal_id text NULL, reason smallint NOT NULL,
    detail varchar(512) NULL, first_parked_at timestamptz NOT NULL, next_attempt_at timestamptz NOT NULL,
    woken_at timestamptz NULL, reported_at timestamptz NULL, PRIMARY KEY (run_id, step_key));
CREATE INDEX IF NOT EXISTS ix_flow_step_parks_next_attempt_at ON flow_step_parks (next_attempt_at);
ALTER TABLE flow_runs ADD COLUMN IF NOT EXISTS manifest_hash varchar(64) NULL, ADD COLUMN IF NOT EXISTS flow_version varchar(64) NULL;
ALTER TABLE flow_servers ADD COLUMN IF NOT EXISTS honours_pins boolean NULL;
ALTER TABLE flow_step_dispatches ADD COLUMN IF NOT EXISTS dispatch_token uuid NULL;
-- Optional: the migrator builds this one CONCURRENTLY in the background after startup. To have it in place
-- before the deployment, run it here — outside a transaction, as CONCURRENTLY requires.
CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_flow_steps_run_id_open ON flow_steps (run_id) INCLUDE (step_key) WHERE status IN ('Running', 'Pending');
```

On a complete schema, a host also starts with an account that may only read and write its tables. If something is missing,
the log of the start says what. A missing table or column stops the host.

### Run-search columns and indexes (SQL Server / Azure SQL)

| Object | What | Cost |
|---|---|---|
| `FlowRuns.IdText` | computed `CONVERT(CHAR(36), Id)`, not persisted | metadata only, instant |
| `FlowRuns.RunSearchText` | computed, lower-cased, `Latin1_General_100_BIN2`: id, flow name, trigger key, status, job id | metadata only, instant |
| `IX_FlowRuns_IdText` | run-id prefix seek at any age | ~13 MB per 200k runs |
| `IX_FlowRuns_StartedAt_Search` | `(StartedAt DESC) INCLUDE (RunSearchText, FlowId, Status)` — quick search | ~43 MB per 200k runs |

The two columns are added synchronously at startup. The two indexes (measured 0.9 s together at 200k
runs) are built:

- **Azure SQL Database, Managed Instance, Enterprise / Developer:** online (`ONLINE = ON`) in the
  background after startup — no startup delay. On Azure and SQL Server 2022+ the build waits for its two
  brief table locks with `WAIT_AT_LOW_PRIORITY`, so writers never queue behind it (it gives up after 5
  minutes and retries on the next start). On Enterprise / Developer 2016-2019 `CREATE INDEX` has no
  low-priority wait: a write transaction left open on `FlowRuns` while the build starts or finishes makes
  later writers queue behind the build until that transaction ends. Log events 7204 / 7205 mark start and end; 7206
  a failure (retried on the next start); 7209 on a host that found another one building.
- **Standard / Express / Web:** offline at startup while `FlowRuns` has at most 2,000,000 rows (seconds);
  a host starting at the same time as another waits for that host's build instead of racing it.
  Above that the migrator skips them and logs warning 7207 with the statements; run them in a maintenance
  window:

  ```sql
  CREATE INDEX [IX_FlowRuns_IdText] ON [FlowRuns]([IdText]);
  CREATE INDEX [IX_FlowRuns_StartedAt_Search] ON [FlowRuns]([StartedAt] DESC)
      INCLUDE ([RunSearchText], [FlowId], [Status]);
  ```

To avoid any startup work, create the two columns and indexes ahead of the deployment with the same
statements (`FlowOrchestratorSqlMigrator` skips whatever exists). Until the indexes exist, run search
uses query shapes that do not need them: correct, only slower.

Indexed computed columns require the standard `SET` options (`QUOTED_IDENTIFIER ON` and friends) on
every connection that inserts or updates `FlowRuns`. SqlClient and SSMS set them; run maintenance
scripts with `sqlcmd -I`.

**Rollback:** 1.34.x ignores the new columns and indexes. To remove them anyway:
`DROP INDEX [IX_FlowRuns_StartedAt_Search] ON [FlowRuns]; DROP INDEX [IX_FlowRuns_IdText] ON [FlowRuns];
ALTER TABLE [FlowRuns] DROP COLUMN [RunSearchText], [IdText];`

### Run search behaviour (SQL Server)

- Matching is still case-insensitive, but binary after lower-casing (BIN2): accent- and width-sensitive
  (`é` ≠ `e`, `ß` ≠ `ss`). Identifiers and ASCII text match as before.
- A hex-shaped term (4-35 hex digits / hyphens) also matches run ids that start with it at any age,
  ignoring the search window — the 8 characters the run list shows now find old runs.
- `/api/runs` caps its total at `FlowDashboardOptions.RunListTotalCountCap` (10,000) and returns
  `totalCapped: true` above it; set the option to `0` for an exact count.
- Custom `IFlowRunStore` implementations get `RunSearchQuery.After` / `TotalCountCap` through the default
  `SearchRunsAsync`; override it to page with a real keyset predicate.

### Run-search index (PostgreSQL)

| Object | What | Cost |
|---|---|---|
| `ix_flow_runs_run_search_trgm` | trigram GIN index on `lower(id::text \|\| '\|' \|\| flow_name \|\| … \|\| background_job_id)` — every quick search and the run-id prefix | ~47 MB per 200k runs |

No column is added to `flow_runs` and it is not rewritten: the index is an expression index, built with
`CREATE INDEX CONCURRENTLY` in the background after startup (log events 7211 / 7212; 7213 on failure,
retried on the next start). An index left `INVALID` by an interrupted build is dropped and rebuilt; one
that another host is still building is left to it (7215). Hosts started during the build, as in a rolling
deployment, neither wait for it nor block writers.
Until it exists, quick search runs the same SQL as a sequential scan.

Like the trigram indexes 1.x already created, it needs the `pg_trgm` extension. On **Azure Database for
PostgreSQL (Flexible Server)** allow-list it first (server parameter `azure.extensions` must include
`PG_TRGM`); otherwise the migrator logs a warning, skips every trigram index, and search stays correct but
scans. To build it ahead of the deployment:

```sql
CREATE EXTENSION IF NOT EXISTS pg_trgm;
CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_flow_runs_run_search_trgm ON flow_runs USING gin ((
  lower(id::text || '|' || coalesce(flow_name, '') || '|' || coalesce(trigger_key, '') || '|' || status || '|' || coalesce(background_job_id, ''))
) gin_trgm_ops);
```

The expression must stay exactly as above: PostgreSQL only uses an expression index for a query that
repeats it.

Other PostgreSQL changes:

- Deep search probes the step rows with a correlated `EXISTS` (was `IN`): common words 33 s → 5 ms in the
  default window; rare terms unchanged.
- `ix_flow_steps_output_json_trgm` stays and is still created on new databases: no measurable step write
  cost, 200x faster deep search, but about half the size of `flow_steps`. A host that never uses the
  "search step output / errors" box can drop it.
- `ix_flow_runs_flow_name_trgm` and `ix_flow_runs_trigger_key_trgm` are no longer used by FlowOrchestrator's
  queries (the new index covers both columns). They are left in place; drop them if nothing of yours uses
  them: `DROP INDEX CONCURRENTLY IF EXISTS ix_flow_runs_flow_name_trgm;` (same for `trigger_key`).
- `UseRunSearchIndex()` is ignored on PostgreSQL (warning 7214).

**Rollback:** 1.34.x ignores the index; `DROP INDEX CONCURRENTLY IF EXISTS ix_flow_runs_run_search_trgm;`
removes it.

### Optional: the run-search token index (experimental, SQL Server)

`options.UseRunSearchIndex()` adds `FlowRunSearchTokens` and `FlowRunSearchIndexState` (created empty at
startup) and turns deep search into a token-index seek. Existing runs are back-filled newest-first by a
background service (log events 7301-7306); until it completes, deep search still scans the not-yet-indexed
part of the window with `LIKE`, so results stay complete. Budget roughly 72 token rows / ~6.6 KB per run
(1.3 GB and an 8-minute back-fill per 200k runs, measured), and one extra commit per step completion and
per run start (+5.4 ms p50 on the benchmark disk). Payload and error text then match by token prefix, not
substring. Enable it on **every** instance that writes runs; if you disable it later and enable it again,
reset the back-fill so runs written in between are indexed:

```sql
UPDATE FlowRunSearchIndexState SET BackfillAfterStartedAt = NULL, BackfillAfterId = NULL, BackfillCompletedAt = NULL;
```

To remove it: `DROP TABLE [FlowRunSearchTokens]; DROP TABLE [FlowRunSearchIndexState];`

### The run events table is no longer used

2.0 no longer writes or reads the run events table, and a **new** 2.0 database is created without it.
On a database that 1.34.x created, the table (and its index) is **left in place** — the migrator never
deletes data at startup — and retention stops touching it, so it keeps the 1.x history but does not grow
or shrink any more.

| Backend | Table | Index |
|---|---|---|
| SQL Server / Azure SQL | `FlowEvents` (the connection's default schema, normally `dbo`) | `IX_FlowEvents_RunId_Sequence` |
| PostgreSQL | `flow_events` (the connection's `search_path`, normally `public`) | `ix_flow_events_run_id_sequence` |

Under 2.0 the dashboard Events drawer derives every run's timeline — 1.x runs included — from the step
attempts, so the table only matters to a 1.34.x [rollback](#rollback), whose drawer reads it. Once you
are sure you will not roll back, reclaim the space by dropping it (the index goes with the table):

```sql
-- SQL Server / Azure SQL (run against the FlowOrchestrator database)
DROP TABLE IF EXISTS [FlowEvents];
```

```sql
-- PostgreSQL (run against the FlowOrchestrator database, same search_path as the app)
DROP TABLE IF EXISTS flow_events;
```

The table can be large (around 5.6 KB per run on SQL Server); on a busy database run the drop in a
maintenance window. Dropping it is safe while 2.0 is running.

---

## Step 9 — Verify after the upgrade

- [ ] All instances start; no `InvalidOperationException` from the [Step 5](#step-5--fix-what-the-new-startup-checks-report) checks.
- [ ] `/health` is green on every instance.
- [ ] The dashboard loads, shows **the same flows** as before, with the enabled flags and cron
      overrides you had (they live in the database, keyed by flow id).
- [ ] Trigger one run per important flow manually; it completes with the expected step statuses.
- [ ] A cron flow fires once per schedule — not twice (more than one runtime selected) and not zero
      (no runtime, or the flow is disabled).
- [ ] A webhook flow accepts a signed delivery; a replay is rejected if you enforce replay protection.
- [ ] A `WaitForSignal` flow resumes when signalled.
- [ ] A polling step re-polls and completes.
- [ ] Runs that were in flight at the cut-over — parked in `WaitForSignal`, polling, or queued — move on:
      `GET {base}/api/runs/active` shrinks as they finish, and a parked run resumes when signalled.
- [ ] Hangfire hosts: the Hangfire dashboard shows no job on the **Failed** *or* **Retries** page with
      `JobLoadException`, `method not found`, `TypeLoadException` or `Operation is not valid due to the
      current state of the object`. A failing step job is retried (it shows as *Scheduled*) for a long
      time before it reaches *Failed*, so look at both. With SQL Server storage:

      ```sql
      SELECT s.JobId, j.StateName, s.CreatedAt, LEFT(CAST(s.Data AS nvarchar(max)), 300) AS Error
      FROM HangFire.State AS s JOIN HangFire.Job AS j ON j.Id = s.JobId
      WHERE s.Name = 'Failed' AND s.CreatedAt > DATEADD(hour, -1, GETUTCDATE());
      ```

      (PostgreSQL: the same over `hangfire.state` / `hangfire.job`, `s.data::text`, `now() - interval '1 hour'`.)
      Also check that no 1.x instance is still consuming the queue.
- [ ] Non-Hangfire hosts: `dotnet list package --include-transitive` shows no Hangfire.
- [ ] Logs: no new error-level events (in particular 4103 / 4104 if you rely on the dashboard) except EventId 2002 for steps that are meant to fail, such as an approval that nobody gives in time, and no
      EventId **2006** ("Failed to track step start") warnings. Warning 4100 (Basic Auth in a non-Development
      environment) is logged by 1.34 as well and is not new.

---

## Rollback

Because 2.0 only adds to an existing database ([Step 8](#step-8--database); 1.34.x ignores every added
object), rolling back to the **1.34.x** you ran before is a redeploy. The
retarget and package changes are reverted with your code; keep the database as it is.

1. Hold webhook traffic. You do not need to pause cron schedules: a stopped deployment fires nothing.
2. **Hangfire hosts:** a 1.x worker cannot run a 2.0 step job — Hangfire fails it with
   `TypeLoadException: Could not load type 'FlowOrchestrator.Hangfire.HangfireStepEnvelope'`, keeps
   retrying it, and the run stays `Running`. So before you stop 2.0, let **Enqueued** step jobs drain
   (the Hangfire dashboard's Enqueued count for the FlowOrchestrator queue reaches 0). **Scheduled** 2.0
   jobs — poll re-checks and `WaitForSignal` deadline checks of runs that are still in progress — cannot
   drain quickly; after the rollback those runs stop polling and their `WaitForSignal` timeout does not
   fire. Re-run them from the dashboard after the rollback, or cancel them.
   **Service Bus hosts:** nothing to drain. A 1.34 worker runs step messages 2.0 sent (rehearsed).
   **Pinned runs** ([2.2](manifest-pinning.md)): let them finish first, or unpin them. 1.34 does not know pins, and runs
   their steps from its own manifest.
3. Stop the 2.0 instances, deploy 1.34.x, start, release traffic.

What carries over (all rehearsed, on Hangfire + SQL Server, Hangfire + PostgreSQL and Service Bus + SQL Server):

- Runs started on 2.0 and still in progress continue on 1.34.x (same tables): a run parked in
  `WaitForSignal` on 2.0 resumes when signalled, except for the Hangfire jobs covered in step 2.
- The 1.34 dashboard lists and opens runs 2.0 wrote; idempotency keys 2.0 stored still deduplicate; cron
  overrides and paused schedules are kept.
- 1.34.x reads run events from `FlowEvents` again, which 2.0 did not write: runs executed under 2.0 show an
  **empty Events drawer** on 1.34.x (their steps, attempts and outputs are all there). If you already
  dropped the table, the 1.34.x migrator recreates it empty at startup.

---

## FAQ

**Do I have to move off Hangfire?**
No. Hangfire is a permanent, first-class runtime. 2.0 only stops forcing it on hosts that do not use it.

**Can I run 1.x and 2.0 side by side during the rollout?**
Against the same FlowOrchestrator database, yes, as long as they do not share a **Hangfire storage**
and only one side fires cron schedules
([Step 4](#step-4--move-the-hangfire-queue-across-hangfire-hosts-only)). With InMemory there is nothing
to share. With Service Bus each version runs the step messages of the other, and the rehearsal runs
messages queued by 1.34 on 2.0 and messages sent by 2.0 on 1.34; still, let only one version consume a
subscription at a time, because a 1.x consumer does not know the 2.0 rolling-deploy hand-back
(a step of a manifest it does not know is recorded `Skipped`).

**We are on .NET 8 and cannot move yet.**
Stay on the latest 1.34.x. It gets security and critical fixes until six months after the release of 2.0.0, which was on
28 November 2026. See [Support and Release Policy](support-policy.md).

**Does 2.0 support multiple replicas?**
Yes, as 1.x did, with Hangfire or Service Bus on SQL Server / Azure SQL / PostgreSQL storage. InMemory
storage or runtime is single-process. Make sure you are on 1.34.3+ / 2.0 for the SQL Server concurrency
fixes.

**Where do I report a migration problem?**
Open an issue with your runtime, storage backend, target framework and the startup log:
<https://github.com/hoangsnowy/FlowOrchestrator/issues>.
