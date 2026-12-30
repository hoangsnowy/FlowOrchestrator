# Dashboard

The FlowOrchestrator dashboard is an embedded REST API + single-page application served directly from your ASP.NET Core app. No separate server or deployment is required.

## Setup

```bash
dotnet add package FlowOrchestrator.Dashboard
```

```csharp
// In Program.cs
builder.Services.AddFlowDashboard(builder.Configuration);

var app = builder.Build();
app.MapFlowDashboard("/flows");  // SPA at /flows, API at /flows/api/**
```

`AddFlowDashboard` has four overloads:

```csharp
// From IConfiguration — reads FlowDashboard section from appsettings.json
builder.Services.AddFlowDashboard(builder.Configuration);

// Inline configuration via delegate
builder.Services.AddFlowDashboard(options =>
{
    options.Branding.Title = "OrderHub";
    options.BasicAuth.Username = "admin";
    options.BasicAuth.Password = "secret";
});

// No arguments — defaults only (no auth, default title). Without auth the dashboard is
// read-only outside the Development environment; see "Securing the dashboard".
builder.Services.AddFlowDashboard();

// Configuration + code: binds appsettings (e.g. Basic Auth) first, then applies the delegate.
// Use this when you need config-driven Basic Auth AND code-only settings such as webhook security —
// the delegate-only overload above does not read configuration.
builder.Services.AddFlowDashboard(builder.Configuration, options =>
{
    options.UseWebhookSecurity(sec => sec.UseEnforcementMode(WebhookEnforcementMode.Enforce));
});
```

---

## Configuration

```json
{
  "FlowDashboard": {
    "Branding": {
      "Title": "OrderHub Workflows",
      "Subtitle": "Production",
      "LogoUrl": "/images/logo.png"
    },
    "BasicAuth": {
      "Username": "admin",
      "Password": "changeme"
    }
  }
}
```

| Option | Default | Description |
|---|---|---|
| `Branding.Title` | `"FlowOrchestrator Dashboard"` | Browser tab title and navbar heading |
| `Branding.Subtitle` | `"Dashboard"` | Small label next to the title (e.g. environment name) |
| `Branding.LogoUrl` | — | URL of a custom logo image |
| `BasicAuth.Username` | — | Basic Auth username |
| `BasicAuth.Password` | — | Basic Auth password |
| `BasicAuth.Realm` | `"FlowOrchestrator Dashboard"` | `WWW-Authenticate` realm returned in 401 responses |
| `AllowAnonymousOperators` | `false` | Give anonymous callers operator access on a dashboard with no authentication outside `Development`. See [Securing the dashboard](dashboard-security.md#no-authentication-configured) for the risk. |

> [!NOTE]
> Basic Auth is enforced when **both** `BasicAuth.Username` and `BasicAuth.Password` are set. There is no separate `Enabled` flag — leaving either blank disables authentication.

> [!IMPORTANT]
> A dashboard with neither Basic Auth nor `Authorization` configured is **read-only outside the
> `Development` environment**: state-changing calls answer `403` and secrets in manifests and payloads are
> masked. In `Development` anonymous callers keep full access. See
> [Securing the dashboard](dashboard-security.md#no-authentication-configured).

---

## Dashboard Pages

### Overview

Landing page showing five stat cards: registered flows, active runs, completed today, failed today, and scheduled jobs.

### Flows

Lists all registered flows. Each row shows the name and version of the flow, its last run, the runs of the last 24 hours with their success rate and p95 duration, the number of steps, and the cron expression. A disabled flow is marked.

Click a flow to open the **detail view**:
- Tabs for the manifest, steps, triggers, schedule, graph (DAG), [Mermaid](mermaid-export.md) source and raw JSON
- Enable / Disable button
- Trigger button (manual trigger)
- Runs button: the run list, filtered to this flow

### Runs

Filterable list of all flow runs with columns for status, flow name, run id, trigger, start time and duration.

Filter parameters:
- Flow (dropdown)
- Status (Running / Succeeded / Blocked / Failed / Cancelled / Timed Out — the `Blocked` label maps to the canonical `Skipped` status)
- Search (free text)

Click a run to open the **run timeline**:
- Step-by-step execution timeline with status badges (`Succeeded`, `Failed`, `Running`, `Pending`, **`Blocked`** — the step did not run, because a dependency did not meet its `runAfter` condition or its `When` clause was false. This is the status `Skipped`, and not the same as the *blocked* steps of [pinned runs](manifest-pinning.md))
- Input/output JSON for each step
- Retry button on failed steps
- Send signal button on a `WaitForSignal` step that waits
- Cancel button while the run is running, and a Re-run button
- For a [pinned](manifest-pinning.md) run: its version, what a step that cannot run is waiting for, and an Unpin button. The graph is that of the run's own version

### Schedules

Lists all recurring cron jobs registered by cron triggers, and the paused ones. The data comes from `IRecurringTriggerInspector`, so it is runtime-agnostic — the same tab works under the Hangfire, in-memory, and Service Bus runtimes.

Actions per job:
- **Run now** — fires the job immediately, outside of the schedule
- **Pause / Resume** — stops the schedule and starts it again. This does not change its cron expression: a schedule that is paused during a deploy resumes with the expression of the new manifest, if no override is set

To run a schedule on another cron expression than the one in the manifest, set an **override** with the API: `PUT …/schedules/{jobId}/cron`
([Schedule Management](#schedule-management)). The page has no editor for it. An override wins over the manifest, also after a deploy with
another expression. To remove it, set the expression of the manifest.

`Scheduler.PersistOverrides` is `true` by default: pauses and overrides are kept in the storage and apply again when a host starts. With
`false` they are gone when a host starts. In both cases the page shows the expression that the job runs on.

### Webhooks

Lists the latest webhook deliveries, accepted and refused, with a search and a filter, and counts the refusals of the last 24 hours by
reason. See [Webhook hardening](webhook-hardening.md).

### Servers

Lists every FlowOrchestrator process (replica) sharing the storage, whatever the runtime — Hangfire, in-memory
or Service Bus. Each process writes a heartbeat row to `IFlowServerStore` on start and then every
`HeartbeatInterval`; the tab shows, per server: a short server id (hover for the full one), machine, process id,
runtime, FlowOrchestrator version, when it started, how long ago its last heartbeat arrived, the number of steps
executing on it, and a status chip.

- **Active** — the latest heartbeat is at most `StaleAfter` old.
- **Stale** — the server missed `MissedHeartbeatsBeforeStale` heartbeats in a row: it crashed, hangs, or cannot
  reach the store. A process that stops gracefully removes its own row instead; a stale row is deleted by any
  replica once it has been silent for `PurgeAfter`.

The server id is the step-lease owner id (`FlowStepLeases.Owner`), and every step attempt records it, so the
step detail of a run shows which server ran each attempt (`FlowStepAttemptRecord.ServerId`; empty for attempts
written before 2.0).

SQL Server, PostgreSQL and in-memory storage track servers (`FlowServers` / `flow_servers`, created by the
migrators). A custom storage backend that does not register an `IFlowServerStore` keeps working: no heartbeat
is written and the tab says the storage does not track servers. The in-memory store is process-local, so it only
ever lists the process it lives in.

```csharp
builder.Services.AddFlowOrchestrator(options =>
{
    options.UseSqlServer(connectionString);
    options.UseHangfire();
    options.Servers.HeartbeatInterval = TimeSpan.FromSeconds(15);   // default 15 s, 1 s .. 10 min
    options.Servers.MissedHeartbeatsBeforeStale = 3;                 // default 3 (2 .. 100): stale after 45 s
    options.Servers.PurgeAfter = TimeSpan.FromHours(1);              // default 1 h, must exceed StaleAfter
    // options.Servers.Enabled = false;                              // opt this process out of the registry
});
```

Heartbeats are stamped and aged by the database's clock (the store returns its current time with the list),
so clock skew between replicas, or between the dashboard host and the database, never changes a server's
status. A custom `IFlowServerStore` that leaves `FlowServerRecord.ObservedAt` unset is aged against the
dashboard host's clock instead. The tab polls every 5 s while it is open.

---

## REST API Reference

All endpoints are under the base path configured in `MapFlowDashboard`. Examples below use `/flows` as the base.

### Flow Catalog

| Method | Path | Description |
|---|---|---|
| `GET` | `/flows/api/flows` | List all registered flows |
| `GET` | `/flows/api/flows/{id}` | Get flow definition and manifest |
| `GET` | `/flows/api/flows/{id}/versions` | Manifest versions that runs were [pinned](manifest-pinning.md) to: `flowVersion`, `createdAt`, `activeRuns`, and `manifestHash` for operators. Empty for a flow that was never pinned |
| `POST` | `/flows/api/flows/{id}/trigger` | Manually trigger a flow. `200` with `runId` + `duplicate`; **`409`** with `runId: null, disabled: true` when the flow is disabled |
| `POST` | `/flows/api/flows/{id}/enable` | Enable the flow and restore cron jobs |
| `POST` | `/flows/api/flows/{id}/disable` | Disable the flow and remove cron jobs |
| `GET` | `/flows/api/flows/{id}/mermaid` | The flow as a [Mermaid](mermaid-export.md) diagram (`text/plain`) |
| `GET` | `/flows/api/handlers` | List registered step handler type names |

### Webhook Endpoint

```http
POST /flows/api/webhook/{webhookSlug}
Content-Type: application/json
X-Webhook-Key: {secret}          (required if webhookSecret was configured)
Idempotency-Key: {unique-key}    (optional — prevents duplicate runs)

{ ...trigger payload... }
```

### Run Monitoring

| Method | Path | Description |
|---|---|---|
| `GET` | `/flows/api/runs` | List runs — queryable: `?flowId=`, `?status=`, `?search=`, `?from=`, `?to=`, `?deep=`, `?skip=`, `?take=`, `?after=`, `?includeTotal=`. With `includeTotal=true` the response is an object with the page and its totals instead of a bare array — see *Totals* below. |
| `GET` | `/flows/api/runs/active` | List currently-running runs |
| `GET` | `/flows/api/runs/stats` | Aggregate statistics for the dashboard overview |
| `GET` | `/flows/api/runs/timeseries` | Bucketed run counts for the overview charts — `?bucket=hour\|day`, `?hours=` (default 24, max 720), `?days=` (default 30, max 365), `?since=`/`?until=`, `?flowId=` |
| `GET` | `/flows/api/runs/blocked` | Steps of pinned runs that the current deployment cannot run, the oldest first (200 at most, `totalCount` says how many there are). `?all=true` adds those that have not been waiting for `ParkReportAfter` yet |
| `GET` | `/flows/api/runs/{id}` | Run detail with trigger headers/body. For a pinned run also `pinned`, `flowVersion`, `blocked` (the steps that cannot run; `reported` once they have waited for `ParkReportAfter`) and, for operators, `manifestHash` |
| `GET` | `/flows/api/runs/{runId}/manifest` | The manifest the run is executed from: its own version when it is pinned. **`503`** with `Retry-After` when that is not available on this host |
| `GET` | `/flows/api/runs/{id}/steps` | All step details for a run |
| `GET` | `/flows/api/runs/{runId}/events` | Chronological run timeline (`?skip=`/`?take=`, default 200), derived from the run and its step attempts — no option needed |
| `GET` | `/flows/api/runs/{runId}/control` | Timeout, cancellation, idempotency state |
| `GET` | `/flows/api/runs/{runId}/lineage` | Re-run lineage: the source run this one was re-run from, plus the runs re-run from it |
| `POST` | `/flows/api/runs/{runId}/cancel` | Request cooperative cancellation |
| `POST` | `/flows/api/runs/{runId}/rerun` | Re-run a finished run with its original trigger payload (the idempotency header is stripped); the new run records `sourceRunId`. **`409`** with `runId: null, disabled: true` when the flow is disabled |
| `POST` | `/flows/api/runs/{runId}/steps/{stepKey}/retry` | Retry a failed step. **`503`** with `Retry-After` when the run is pinned to a version that is not available on this host; nothing was changed |
| `GET` | `/flows/api/runs/{runId}/signals` | The signals that the run waits for: `stepKey`, `signalName`, `waitingSince` and `expiresAt` of each. The name is the real one, also when the manifest has an expression for it or leaves it out. `?stepKey=` looks at one step only |
| `POST` | `/flows/api/runs/{runId}/signals/{signalName}` | Deliver a signal. The body is its payload, JSON or empty. See [WaitForSignal](wait-for-signal.md#endpoint-status-codes) for the answers, and for who may deliver |
| `POST` | `/flows/api/runs/{runId}/unpin` | Let a pinned run follow the latest manifest from now on. Body `{"expectedManifestHash": "…"}` with the `manifestHash` from run detail. **`409`** when the run is over or on another version |

**Run search (`?search=`)** — how the term is applied, in order:

1. **A full run id** (GUID) is a primary-key lookup; it is not windowed.
2. **A status name** (`Failed`, `succeeded`), its display label (`Blocked`, `Timed Out`) or a common
   synonym (`Completed` → Succeeded, `Canceled` → Cancelled, `Timeout` → TimedOut, …) becomes the
   `status` filter, unless `?status=` is already set. The response's `search` object reports
   `kind: "status"`, `appliedStatus` and, for a synonym, `alias`; the SPA moves the term into the status
   dropdown and explains the mapping.
3. **Anything else** is a case-insensitive substring of the run's own columns — id, flow name, trigger
   key, status, background job id. Wrap the term in double quotes (`"Completed"`) to skip steps 1–2.
   The start of a run id (4 or more hex digits, as the run list shows them) finds the run at any age.

**Step payloads are searched only on request.** `?deep=true` (or `1`; the SPA's *Search step output /
errors* checkbox) also matches the run's current step rows — step key, error message, output JSON.
Superseded retry *attempt* history is never searched. `deep` defaults to `false`, and is ignored for callers who may
only view (`search.stepPayloads` in the response is `false` then): finding a run by part of a masked value would give that value away.

**Start-time window.** A text search without `?from=` is bounded to the last
`FlowDashboardOptions.RunSearchWindow` (7 days by default; anchored on `?to=` when only `to` is given).
`?from=` / `?to=` take ISO-8601 timestamps (no offset means UTC) and widen or narrow it. The response's
`search.from` / `search.windowDefaulted` say which window was used.

**Totals.** With `includeTotal=true` the response is
`{ items, total, totalCapped, hasMore, nextCursor, skip, take, search }`. A text or run-id search does not count its
matches: `total` is `null` and `hasMore` tells whether another page exists. Plain filters (flow, status, window) count up
to `FlowDashboardOptions.RunListTotalCountCap` runs, 10,000 by default. When there are more, `total` is that number and
`totalCapped` is `true`; set the option to `0` for an exact count. `take` is clamped to 1–500 and a negative `skip` to 0.

**Next page.** Pass `nextCursor` as `?after=` to read on after the last row. Unlike `skip`, this does not shift when new runs
start in between, and it does not get slower with the number of pages.

Performance: every default search is an index seek or a range scan over the window on
`IX_FlowRuns_StartedAt`; see
[the production-shape benchmark](../benchmarks/run-search-production-shape-2026-10-31.md). The opt-in
payload search reads step payloads inside the window — on PostgreSQL the `pg_trgm` GIN indexes the
migrator creates best-effort accelerate it; on SQL Server it is a scan of the window's step rows.

### Realtime Event Stream (SSE)

| Method | Path | Description |
|---|---|---|
| `GET` | `/flows/api/events/stream` | Server-Sent Events stream of run / step lifecycle events |

The dashboard SPA subscribes to this endpoint via `EventSource`; state
changes (`run.started`, `step.completed`, `step.retried`, `run.completed`, `run.blocked`, `run.unpinned`)
are pushed within milliseconds of the engine recording them. Polling
runs only as a fallback when the stream stalls (>20 s without events,
or 3+ failed reconnects) and stops on the next live event.

`run.completed` comes for every run that was announced with `run.started`, also when startup recovery or *Cancel* ends it (since 2.2). Events are not stored: one is lost when
the process ends between the change and the event. The stream carries what happens in the process that serves it. With several hosts, a run can start on one and end on another, and each event is only in the
stream of its host. Register an `IFlowEventNotifier` of your own that passes the events on when you need them all in one place.

- **Content-Type:** `text/event-stream; charset=utf-8`
- **No compression:** Brotli/Gzip would buffer chunks; the endpoint
  always writes uncompressed.
- **Heartbeat:** every 15 s as a comment line — beats nginx's 60 s and
  Azure Front Door's 240 s default proxy idle timeouts.
- **Filter:** `?runId={guid}` scopes the stream to a single run for the
  detail page.

Custom realtime consumers (log sinks, custom UIs, Slack notifiers) can
implement `IFlowEventNotifier` from `FlowOrchestrator.Core.Notifications`
and replace the dashboard's broadcaster registration: register it after `AddFlowDashboard`, which takes the
place of any notifier registered before it. The dashboard gets no events then, and polls. The default
`NoopFlowEventNotifier` makes apps without the dashboard pay zero overhead.

### Servers

| Method | Path | Description |
|---|---|---|
| `GET` | `/flows/api/servers` | Every recorded server with `status` `Active` / `Stale`; `tracked: false` when the storage registers no `IFlowServerStore` |

```json
{
  "tracked": true,
  "heartbeatIntervalSeconds": 15,
  "staleAfterSeconds": 45,
  "serverTime": "2026-11-28T12:00:00+00:00",
  "servers": [
    {
      "serverId": "web-1:4242:0f8c2e6d9b1a4c7e8d3f5a6b7c8d9e0f",
      "machineName": "web-1",
      "processId": 4242,
      "runtime": "Hangfire",
      "version": "2.0.0",
      "startedAt": "2026-11-28T11:00:00+00:00",
      "lastHeartbeatAt": "2026-11-28T11:59:52+00:00",
      "lastSeenSeconds": 8,
      "activeStepCount": 3,
      "flowCount": 12,
      "status": "Active"
    }
  ]
}
```

A read API: viewers may call it. Brotli / Gzip per `Accept-Encoding`, like every dashboard JSON endpoint.

### Schedule Management

| Method | Path | Description |
|---|---|---|
| `GET` | `/flows/api/schedules` | List recurring cron jobs (runtime-agnostic via `IRecurringTriggerInspector`), with the `jobId` that the other calls need |
| `POST` | `/flows/api/schedules/{jobId}/trigger` | Trigger a recurring job immediately |
| `POST` | `/flows/api/schedules/{jobId}/pause` | Pause a recurring job |
| `POST` | `/flows/api/schedules/{jobId}/resume` | Resume a paused recurring job |
| `PUT` | `/flows/api/schedules/{jobId}/cron` | Set the cron expression. Body `{"cronExpression": "0 2 * * *"}`, with 5 or 6 fields; `400` when it does not parse. The expression of the manifest removes the override |

### Webhook Deliveries

| Method | Path | Description |
|---|---|---|
| `POST` | `/flows/api/webhook/{slugOrFlowId}` | Receive a webhook. It has its own checks and needs no sign-in to the dashboard. See [Triggers](triggers.md) and [Webhook hardening](webhook-hardening.md) |
| `GET` | `/flows/api/webhooks/recent` | The latest webhook deliveries — queryable: `?flowId=`, `?reason=`, `?search=`, `?rejectedOnly=`, `?acceptedOnly=`, `?from=`, `?skip=`, `?take=` (default 50, at most 500), `?includeTotal=`. A bare array, or an object with `items`, `total` and `hasMore` when you search, skip or ask for the total |
| `GET` | `/flows/api/webhooks/stats` | The refused deliveries, counted by reason — `?hours=` (default 24, max 168) |

### Session

| Method | Path | Description |
|---|---|---|
| `GET` | `/flows/api/me` | Who the caller is: `method`, `user`, `canOperate`, `canSignOut` |
| `GET` | `/flows/signout` | Ends the session of a user who signed in through an identity provider, and goes back to the dashboard. See [Securing the dashboard](dashboard-security.md) |

---

## Retry a Failed Step

From the dashboard, open a failed run and click **Retry** on the failed step. This calls:

```http
POST /flows/api/runs/{runId}/steps/{stepKey}/retry
```

FlowOrchestrator resets the step (only a `Failed` step: anything else answers `400`), preserves all prior step outputs, and re-dispatches the step via the runtime adapter from the failure point. The response returns once the attempt is queued; the step runs on the runtime, not inside the request. When the queue cannot take it at that moment, the retry is accepted all the same, and the step is sent 60 to 90 seconds later, or as soon after that as the queue is back (`FlowRunControlOptions.UnsentDispatchTimeout`). Of two concurrent retries of the same step one is accepted and the other answers `409`. Steps that already succeeded are not re-executed.

## Cancel a Running Flow

```http
POST /flows/api/runs/{runId}/cancel
```

Sets a cancellation flag on the run's control record. Before dispatching or executing the next step the engine re-reads that record and, when `cancelRequested` is set, stops the run and marks it `Cancelled`. Cancellation is honoured at step boundaries — a step already in flight runs to completion. A run with no step that is running or waiting is closed at once. One that only waits, for a signal or the next poll, is closed at the next sweep, 30 seconds later at the most by default.
