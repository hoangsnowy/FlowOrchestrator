# Pinning Runs to Their Manifest

By default a run follows the latest manifest: deploy a changed flow, and the runs in flight go on with the new steps
([Versioning](versioning.md#the-rule--in-flight-runs-follow-the-latest-manifest)). Since 2.2 you can **pin** a flow. Its runs then finish on the steps
they started with, whatever you deploy meanwhile, and new runs start on the new ones.

Pin a flow whose runs live long enough to see a deploy (approvals, long polls, long loops) and must not change half way. Leave the others alone: following
the latest manifest is how a fix reaches a run that is already in flight.

```csharp
builder.Services.AddFlowOrchestrator(options =>
{
    options.UseSqlServer(connectionString);
    options.UseHangfire();
    options.AddFlow<OrderFlow>();
    options.AddFlow<ReportFlow>();

    options.UseManifestPinning(pin => pin.Pin<OrderFlow>());
});
```

`pin.PinAll()` pins every flow, and `pin.FollowLatest<ReportFlow>()` leaves one out.

## What is pinned, and what is not

| Pinned with the run | Always the running process's own |
|---|---|
| Steps and loops, their types, `Inputs`, `RunAfter`, `When`, `ConcurrencyLimit` | Step **handlers**: the run asks for the type, your code decides what that does |
| The flow's `Version` string, as shown on the dashboard | Triggers, schedules, webhook settings, whether the flow is enabled |

So a pinned run keeps calling `"ChargeCard"` with the inputs of its own version, and gets the `ChargeCard` handler you have deployed now. **Keep a handler
registered, and able to read the old inputs, until no run needs it.** `GET /flows/api/flows/{id}/versions`, or *Pinned versions* on the flow's page, shows
how many runs are in flight on each version.

A re-run starts a new run, on the latest manifest.

### What a handler sees

The steps of a pinned run are read back from JSON, also on the version it started on, so that a handler gets the same kinds of values before and after a deploy.
**Check your handlers for these before you pin a flow:**

- **The `flow` argument is not an instance of your flow class.** `(MyFlow)flow` throws, and `flow is MyFlow` is false. Use `flow.GetRegisteredDefinition()`, which returns your
  object for any run, pinned or not.
- Whole numbers arrive as `long`, not as the `int` or `double` you wrote: `(int)step.Inputs["n"]!` throws, `Convert.ToInt32(step.Inputs["n"])` works.
- A nested dictionary lists its keys in ordinal order. A `JsonElement` arrives as a plain value, dictionary or list.

Handlers with a typed input (`IStepHandler<TInput>`) get their input as before; only the first point concerns them. On Hangfire and Service Bus, inputs come out of JSON today
already.

An input or a literal `ForEach` item of a pinned flow has to be a string, `bool`, `null`, a finite number, a `JsonElement` or `JsonNode`, or a list or string-keyed dictionary of these.
Anything else stops the host at startup, and the message names the step and the input. That includes `Guid`, dates, enums, `byte[]`, anonymous objects and your own classes: write them as strings or
dictionaries. A dictionary has to be a `Dictionary<string, …>` with the default comparer.

## Turning it on: two deploys

A host that does not honour pins executes the steps of a pinned run from its own manifest, so the run gets steps of both versions, and who may signal it is no longer checked for
those of the other one. That includes every host of 2.1 and older. So:

1. Deploy `options.UseManifestPinning();`, without naming a flow, to **every** host that shares the database: workers, web hosts, dashboard hosts.
2. When none of the old hosts runs any more, deploy the version that names the flows.

Runs that were started before step 2 are not pinned and go on following the latest manifest.

A host that pins looks every 15 minutes for live hosts that do not honour pins, and warns when it finds some (EventId `1021`). It warns once for the same hosts, and
again when they change. It finds them by their heartbeats, so leave `options.Servers.Enabled` on.

**Turning it off** takes two deploys as well. First deploy `UseManifestPinning()` without the flows: new runs are not pinned, and those in flight finish on
their versions. When `GET /flows/api/runs/blocked?all=true` is empty and no version has runs in flight, remove the call, or go back to an older release. A
host that ignores pins while pinned runs of its flows are in flight logs an **error** (EventId `1022`) every 15 minutes, and goes on. Its dashboard does not show that a run is pinned,
so unpin such runs from a host that has `UseManifestPinning()`.

## When a run cannot go on

A step of a pinned run is **parked** when this deployment has no handler for its type, or cannot get the run's version from the database. Nothing is lost
and nothing fails: the step is tried again after 5 seconds, then less and less often (`ParkMaxDelay`, 5 minutes), and runs as soon as one host can run it.
In a run that is not pinned, a step without a handler fails instead, and can be retried once the handler is there.

| You see | |
|---|---|
| Warning `3041` | A step was parked, with what is missing. Expected during a rolling deploy |
| **Error `3043`** and the `run.blocked` event | It has been parked for `ParkReportAfter` (15 minutes). Logged once. Alert on this one |
| Dashboard | *Cannot run* under *Needs attention*, and what the run waits for on its page |
| `GET /flows/api/runs/blocked` | All such runs; `?all=true` adds the ones that have not been reported yet |
| `flow_step_parked` | Counter, tagged `flow_id` and `reason` |

Then either:

- **deploy what is missing.** The run goes on by itself;
- **unpin the run**, on its page or with `POST /flows/api/runs/{id}/unpin`. The body is `{"expectedManifestHash": "…"}` with the `manifestHash` that
  `GET /flows/api/runs/{id}` shows to an operator. From then on it follows the latest manifest, with everything that
  [means for a run in flight](versioning.md#what-each-kind-of-change-does-to-a-run-that-is-in-flight): steps the latest version no longer has are recorded `Skipped`. It
  cannot be pinned again;
- **cancel it.** A cancelled or timed-out run ends although its step cannot run.

A pinned flow with a step type that has no handler stops its host at startup, because each of its new runs would be parked. Set
`pin.RequireStepHandlers = false` on a host that only starts runs and leaves the steps to others.

## Options

| `ManifestPinningOptions` | Default | |
|---|---|---|
| `Pin<T>()`, `PinAll()`, `FollowLatest<T>()` | nothing is pinned | Which flows. The last word about a flow counts |
| `RequireStepHandlers` | `true` | Whether a missing handler of a pinned flow stops the host |
| `ParkMaxDelay` | 5 minutes | The longest time between two tries of a parked step, at least 5 seconds |
| `ParkReportAfter` | 15 minutes | When a parked step is reported. The page of the run shows it at once |
| `ParkTimeout` | none | When set, a run whose step has been parked for this long is ended as `TimedOut` |

## Signals and approvals

Who may deliver a [restricted signal](wait-for-signal.md#who-may-deliver-a-signal) to a pinned run is decided by the step's **key**:

- When the latest version has the same step, waiting on the same signal, **its restriction replaces the run's own, whether it is tighter or wider**. That is how a renamed role reaches the
  runs in flight. If you add a role to a step, holders of that role can approve the runs in flight too.
- Otherwise the run's own restriction applies. Removing the restriction altogether, renaming the step, or giving its signal name to another step has no effect on a run that has it.

When this host cannot get the run's version, or its restriction names a policy the host no longer registers, the answer is `503` with `Retry-After`, not `403`:
nothing was delivered, and the sender should try again. A caller who may not read runs gets `403` in the first case, unless the latest version lets them deliver: they may not learn that the
run exists.

## Changing a flow that is pinned

- **Give every change of the steps a new `Version` string.** Pinning does not depend on it, but people do: two manifests in use under one version name are
  reported once (EventId `1023`).
- **To give a run in flight a fix of the manifest, unpin it.** A fix of a handler reaches pinned runs without that.
- **Do not remove a flow class while it has pinned runs.** Nobody would finish them; hosts warn about runs whose flow they do not know (EventId `1024`).
- **Test the deploy** with [`DeployAsync`](testing.md#7-a-deploy-while-a-run-is-in-flight).

## Cost

Without `UseManifestPinning()` no step makes an additional call. A host looks for parked steps once a minute and for pinned runs every 15 minutes, both in tables that are empty then, and the
dashboard's overview asks for blocked runs when it refreshes. With it, parked steps are looked for every 5 seconds, each delivered step reads its run's row once by primary key, and starting a pinned run writes
nothing extra after the first run of a version. The numbers are in
[the benchmark](../benchmarks/manifest-pinning-2026-12-25.md).

## Storage

The SQL Server, PostgreSQL and in-memory backends pin runs. For your own see [Storage](storage.md#pinned-runs-iflowmanifestpinstore). The tables and columns are created at startup, also when nothing is
pinned. Retention deletes the parks of a run with the run. Versions are kept: one row for each change of a pinned flow's steps, a few kilobytes at most as a rule.

If you own the DDL yourself, run this before you deploy 2.2 or later. Hosts of 2.0 and 2.1 are not disturbed by it. Give the account of the hosts its rights on the two
new tables. Coming from 2.0.0, you need the table of 2.0.1 as well; both are in [Owning DDL changes](production-checklist.md#owning-ddl-changes).

```sql
-- SQL Server
CREATE TABLE FlowManifestVersions (
    FlowId UNIQUEIDENTIFIER NOT NULL, ManifestHash CHAR(64) COLLATE Latin1_General_BIN2 NOT NULL, FlowVersion NVARCHAR(64) NOT NULL,
    FormatVersion TINYINT NOT NULL, SnapshotJson NVARCHAR(MAX) NOT NULL, CreatedAt DATETIMEOFFSET NOT NULL DEFAULT SYSDATETIMEOFFSET(),
    CONSTRAINT PK_FlowManifestVersions PRIMARY KEY (FlowId, ManifestHash));
CREATE TABLE FlowStepParks (
    RunId UNIQUEIDENTIFIER NOT NULL, StepKey NVARCHAR(256) NOT NULL, ParkId UNIQUEIDENTIFIER NOT NULL, FlowId UNIQUEIDENTIFIER NOT NULL, StepType NVARCHAR(256) NOT NULL,
    InputsJson NVARCHAR(MAX) NULL, PrincipalId NVARCHAR(MAX) NULL, Reason TINYINT NOT NULL, Detail NVARCHAR(512) NULL, FirstParkedAt DATETIMEOFFSET NOT NULL,
    NextAttemptAt DATETIMEOFFSET NOT NULL, WokenAt DATETIMEOFFSET NULL, ReportedAt DATETIMEOFFSET NULL,
    CONSTRAINT PK_FlowStepParks PRIMARY KEY (RunId, StepKey));
CREATE INDEX IX_FlowStepParks_NextAttemptAt ON FlowStepParks (NextAttemptAt);
ALTER TABLE FlowRuns ADD ManifestHash CHAR(64) COLLATE Latin1_General_BIN2 NULL, FlowVersion NVARCHAR(64) NULL;
ALTER TABLE FlowServers ADD HonoursPins BIT NULL;
ALTER TABLE FlowStepDispatches ADD DispatchToken UNIQUEIDENTIFIER NULL;   -- not for pinning, but 2.2 needs it
```

```sql
-- PostgreSQL
CREATE TABLE flow_manifest_versions (
    flow_id UUID NOT NULL, manifest_hash VARCHAR(64) NOT NULL, flow_version VARCHAR(64) NOT NULL, format_version SMALLINT NOT NULL,
    snapshot_json TEXT NOT NULL, created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(), PRIMARY KEY (flow_id, manifest_hash));
CREATE TABLE flow_step_parks (
    run_id UUID NOT NULL, step_key VARCHAR(256) NOT NULL, park_id UUID NOT NULL, flow_id UUID NOT NULL, step_type VARCHAR(256) NOT NULL,
    inputs_json TEXT, principal_id TEXT, reason SMALLINT NOT NULL, detail VARCHAR(512), first_parked_at TIMESTAMPTZ NOT NULL,
    next_attempt_at TIMESTAMPTZ NOT NULL, woken_at TIMESTAMPTZ, reported_at TIMESTAMPTZ, PRIMARY KEY (run_id, step_key));
CREATE INDEX ix_flow_step_parks_next_attempt_at ON flow_step_parks (next_attempt_at);
ALTER TABLE flow_runs ADD COLUMN manifest_hash VARCHAR(64), ADD COLUMN flow_version VARCHAR(64);
ALTER TABLE flow_servers ADD COLUMN honours_pins BOOLEAN;
ALTER TABLE flow_step_dispatches ADD COLUMN dispatch_token UUID;   -- not for pinning, but 2.2 needs it
```
