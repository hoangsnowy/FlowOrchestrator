# Triggers

Triggers define how a flow is started. Each flow can declare any number of triggers in its manifest — all of them can fire independently to create new runs.

## Trigger Types

### Manual

The simplest trigger. A run is created when someone clicks **Trigger** in the dashboard or calls the REST API. Both work for every flow, also for one that declares no `Manual` trigger. The trigger key of such a run is always `manual`,
whatever key the manifest uses.

```csharp
["manual"] = new TriggerMetadata { Type = TriggerType.Manual }
```

```http
POST /flows/api/flows/{flowId}/trigger
Content-Type: application/json

{ "orderId": "ORD-123" }
```

Any JSON body you include becomes the trigger payload, accessible in steps via `@triggerBody()`.

The caller must be an operator of the dashboard. As long as no login is configured, the call works in the `Development` environment only, and answers `403` elsewhere. See [Securing the dashboard](dashboard-security.md).

---

### Cron

Registers a recurring job with the active runtime adapter that fires the flow on a cron schedule.

- **Hangfire runtime** — maps to a Hangfire `RecurringJob` driven by `IRecurringJobManager`. Hangfire looks for due jobs every `BackgroundJobServerOptions.SchedulePollingInterval`, 15 seconds by default, so a run can start that much late.
- **InMemory runtime** — driven by an in-process `PeriodicTimer` (1 s tick) using [Cronos](https://github.com/HangfireIO/Cronos) for expression parsing. No external scheduler needed.
- **ServiceBus runtime** (v1.22+) — schedules each cron firing as a Service Bus message with `ScheduledEnqueueTime` on the `flow-cron-triggers` queue. The cron consumer fires the trigger and self-perpetuates the next message. A tick can be delivered twice; it starts one run all the same, because it has an idempotency key. No leader election is needed.
  Each schedule has one message on the queue. A change of the schedule, a restart or a resume replaces it. Before it starts a
  run, the host checks the shared state: a tick for a disabled flow, for a trigger that the manifest no longer has, or (with
  `PersistOverrides`) for a schedule that was paused on any host starts none.

All three runtimes implement the same `IRecurringTriggerDispatcher` / `IRecurringTriggerSync` abstractions, so the controls (override, pause, resume, run now) are the same on all of them. Delays and ticks that were missed during an outage differ: see the [production checklist](production-checklist.md).

A run does not wait for the one before it. When a run takes longer than the time between two ticks, two runs of the flow overlap, and there is no option against that.

```csharp
["nightly"] = new TriggerMetadata
{
    Type = TriggerType.Cron,
    Inputs = new Dictionary<string, object?>
    {
        ["cronExpression"] = "0 2 * * *"  // every day at 02:00 UTC
    }
}
```

**Cron expression format:** 5-field cron (`min hour day month weekday`). A 6-field expression (`sec min hour day month weekday`) is also accepted. How exactly the seconds are kept depends on the runtime: the InMemory runtime looks every second, Hangfire only every
`SchedulePollingInterval` (15 seconds by default). On Hangfire, `*/5 * * * * *` does not fire every 5 seconds unless you lower that interval.

**Time zone:** all schedules are in UTC. There is no setting for another time zone.

A host does not start when the cron expression of a manifest is not valid.

Common patterns:

| Expression | Fires |
|---|---|
| `* * * * *` | Every minute |
| `*/5 * * * *` | Every 5 minutes |
| `0 9 * * 1-5` | Weekdays at 09:00 UTC |
| `0 0 1 * *` | First day of every month, at 00:00 UTC |

> [!TIP]
> Cron overrides set with `PUT /flows/api/schedules/{jobId}/cron` are persisted when `Scheduler.PersistOverrides = true` and survive process restarts.
>
> The endpoint answers `400` for an expression that is not a valid 5-field (minute) or 6-field (second)
> cron expression, and nothing is persisted or rescheduled. An unparseable override already persisted by
> an older version is ignored at startup: the job runs on the manifest cron and a warning (EventId 5011)
> names it.

An override wins over the manifest until it is removed, also after a deploy that changes the `cronExpression`. To remove it, set the cron to exactly the expression of the manifest with `PUT …/cron`. The dashboard page can pause, resume and run a schedule, but not change its cron.

Pausing and resuming a schedule does not create an override. You can pause a schedule, deploy another `cronExpression`, and resume: the new expression is used.

> [!NOTE]
> Up to 2.3, pausing stored the cron of that moment as an override. If a schedule does not follow your manifest after the upgrade, it still has such an override. Remove it as described above.

### Disabled flows

A flow whose `IFlowStore` record has `IsEnabled = false` (toggled via the dashboard's
disable button or `POST /flows/api/flows/{id}/disable`; re-enable with `POST /flows/api/flows/{id}/enable`)
starts no run on ANY trigger path — manual, cron, webhook, and re-trigger.

The engine consults `IFlowStore.GetByIdAsync(flowId).IsEnabled` at the top of `TriggerAsync` and
returns `new FlowTriggerResult(RunId: null, Disabled: true)` without dispatching, emitting EventId 1010
`TriggerRejectedDisabledFlow` and tagging the trigger activity with `flow.disabled = true`.

The HTTP layer reports that outcome rather than swallowing it:

| Endpoint | Status | Body |
|---|---|---|
| `POST /flows/api/flows/{id}/trigger` | `409 Conflict` | `{"runId":null,"disabled":true,"message":"…is disabled; no run was started."}` |
| `POST /flows/api/runs/{runId}/rerun` | `409 Conflict` | same, plus `sourceRunId` |
| `POST /flows/api/webhook/{slug}` | `403 Forbidden` | `{"error":"Flow is disabled."}` |

The webhook endpoint checks the flow record itself before reading the body, which is why it answers
`403` rather than `409`. If a flow is disabled in the narrow window *between* that check and the
engine call, the endpoint answers `202 Accepted` with `{"runId":null,"disabled":true,…}` — the
delivery is acknowledged as received while being reported as not started, because a webhook sender
cannot act on the distinction and retrying would not help.

> [!IMPORTANT]
> Before the fix for [#188](https://github.com/hoangsnowy/FlowOrchestrator/issues/188) these paths
> answered `200 OK` with a run id that no run backed — the endpoints generated the id before calling
> the engine and discarded its result. Reading that id returned `404`. If you have monitoring that
> treats a non-2xx trigger response as an incident, expect `409`s where you previously saw silent
> successes.

> [!IMPORTANT]
> **Service Bus runtime:** a host only receives the steps of the flows that were enabled when it started. When you enable another flow later, triggers are accepted and runs are created, but their steps wait
> until a host is started. Restart the hosts after you enable such a flow. For the same reason, runs in flight of a disabled flow wait after a restart of the hosts, until the flow is enabled and a host is started again.

Cron is never affected by this at the HTTP layer: disabling a flow removes its recurring job, so no
tick is produced in the first place (see below).

Cron jobs are additionally removed from the scheduler when a flow is disabled, so cron ticks
don't even reach the engine in normal operation; the engine-level gate catches the narrow
race window where a tick fired just before the disable propagated. In-flight runs (those
already started before disable) are NOT cancelled — disable is for stopping NEW work, not
killing live work. To cancel a live run, use the dashboard's **Cancel run** action.

---

### Webhook

Registers a webhook endpoint. External systems `POST` to the URL to trigger a run.

```csharp
["order_received"] = new TriggerMetadata
{
    Type = TriggerType.Webhook,
    Inputs = new Dictionary<string, object?>
    {
        ["webhookSlug"]   = "new-order",       // endpoint: POST /flows/api/webhook/new-order
        ["webhookSecret"] = "my-secret-key"    // required in X-Webhook-Key header
    }
}
```

```http
POST /flows/api/webhook/new-order
Content-Type: application/json
X-Webhook-Key: my-secret-key

{ "orderId": "ORD-456", "total": 129.99 }
```

- The body may be JSON or `application/x-www-form-urlencoded`. A form body reaches the run as a JSON
  object: `Body=hi&From=%2B1555` becomes `{ "Body": "hi", "From": "+1555" }`, and `@triggerBody()?.From` reads
  it like a JSON body. Two things are different, because a form has no types:
  - Every value is a text. `amount=1500` becomes `"1500"`, so the clause `@triggerBody().amount > 1000` compares a
    text with a number, and the step is skipped. A typed input (`decimal Amount`) works.
  - A field that comes several times becomes an array, but a field that comes **once** stays a text. A `ForEach`
    over such a field fails when there is only one value.
- `webhookSlug` — URL path segment, compared without regard to upper and lower case. Must be unique across all registered webhooks: with two equal ones, only the first is ever called. It must not look like a GUID, because the endpoint also takes the id of a flow there.
- `webhookSecret` — When set, every incoming request must include `X-Webhook-Key: {secret}`. Requests without or with the wrong secret receive `401 Unauthorized`.
- If `webhookSecret` is omitted, the endpoint is unauthenticated.

### Enterprise hardening (v1.25)

The dashboard webhook endpoint runs a security pipeline: IP allow / deny → rate limit → HMAC signature verification → replay protection. The rate limit comes before the signature, so it also counts requests with a wrong signature. Since 2.0 the default mode is `WebhookEnforcementMode.Enforce`: each gate that is set for a trigger rejects violating requests. A gate is set by the inputs of the trigger, or for all triggers by the host-wide options below. Use `Audit` to dry-run a new publisher, or `Off` to disable the pipeline explicitly.

Activate the pipeline in DI:

```csharp
using FlowOrchestrator.Dashboard;
using FlowOrchestrator.Dashboard.Webhooks;

builder.Services.AddFlowDashboard(builder.Configuration, opts => opts.UseWebhookSecurity(sec =>
{
    sec.UseEnforcementMode(WebhookEnforcementMode.Enforce)
       .UseReplayProtection(toleranceSeconds: 300)
       .UseRateLimit(permitsPerSecond: 50, perIp: true)
       .UseForwardedHeaders(depth: 1)
       .UseMaxBodyBytes(1_048_576);
}));
```

Pass `builder.Configuration` as shown. The overload with only a delegate does not read the `FlowDashboard` section, so a login configured there (`FlowDashboard:BasicAuth`) is not used.

> [!IMPORTANT]
> `UseReplayProtection` and `UseRateLimit` apply to **every** webhook trigger of the host. Replay protection needs a verified signature or a timestamp header (`X-Webhook-Timestamp`, or the one you name). Requests to a trigger that only
> uses `webhookSecret` usually have neither, and are answered `409` (`missing_timestamp`). Turn replay protection off for such a trigger:

```csharp
["order_received"] = new TriggerMetadata
{
    Type = TriggerType.Webhook,
    Inputs = new Dictionary<string, object?>
    {
        ["webhookSlug"]                   = "new-order",
        ["webhookSecret"]                 = "my-secret-key",
        ["webhookReplayToleranceSeconds"] = 0   // off for this trigger; needed with a host-wide UseReplayProtection
    }
}
```

Or leave `UseReplayProtection` out, and set `webhookReplayToleranceSeconds` only on the triggers that need it.

**Both halves matter.** The DI call sets the mode and the host-wide limits; the manifest inputs below
configure *what* is enforced per trigger. `WebhookSecurityOptions.EnforcementMode` defaults to `Enforce`
since 2.0 (it was `Off` in 1.x). Under `Audit` the pipeline evaluates every gate and records violations
but accepts the request; under `Off` it skips every gate. Check `/flows/api/webhooks/stats`: if violation
counters are climbing while requests still return `200`, you are in `Audit`; if they are flat while
invalid requests are accepted, you are in `Off`.

Note the asymmetry with the legacy `webhookSecret` / `X-Webhook-Key` check, which runs *outside* the
pipeline and therefore rejects with `401` whatever the enforcement mode is. `webhookSecret` secures an
endpoint on its own; `webhookHmacKey` needs a `webhookSignatureScheme` beside it. A trigger with an HMAC key and no scheme,
or with a `webhookSecret` that has no value, [stops the host from starting](webhook-hardening.md#a-key-that-nothing-checks). The one exception: when the trigger also sets
`webhookSignatureScheme` and the signature **verified**, `webhookSecret` is acting as the HMAC key and the
`X-Webhook-Key` check is skipped — publishers such as GitHub never send that header. A signature that did
not verify (for example under `Audit`) still has to pass the `X-Webhook-Key` check.

Configure per flow via manifest inputs. The full set of v1.25 fields:

| Field | Purpose |
|-------|---------|
| `webhookSignatureScheme` | Selects a built-in dialect: `GitHub`, `GitHubLegacy`, `Bitbucket`, `Stripe`, `Slack`, `Shopify`, `Twilio`, `Square`, `Zoom`, `Linear`, `Dropbox`, `Mailgun`, `MicrosoftTeams`, `Atlassian`, `Calendly`, `StandardWebhooks`, `Generic`, or `Custom`. Svix, Clerk, Resend and Lemon Squeezy need `Custom`: see the [recipes](webhook-hardening.md). |
| `webhookHmacKey` | Signing key used for HMAC verification. Falls back to `webhookSecret` when absent. |
| `webhookHmacKeyPrevious` / `webhookSecretPrevious` | Optional rotated-out key. Successful matches against the previous key emit `EventId 4010` (`WebhookLog.RotationUsedPreviousKey`). |
| `webhookSignatureHeader`, `webhookSignatureAlgorithm`, `webhookSignatureEncoding`, `webhookSignaturePrefix`, `webhookSignatureMultiValueDelimiter`, `webhookSignatureKeyValueSeparator`, `webhookSignatureValueKey`, `webhookTimestampValueKey`, `webhookTimestampHeader`, `webhookSignedPayloadStrategy`, `webhookSignedPayloadDelimiter`, `webhookSignedPayloadVersion`, `webhookHeaderValuePrefix`, `webhookCustomStrategyName` | Drive the `Custom` scheme directly from the manifest (every aspect of the wire format is controllable). |
| `webhookReplayToleranceSeconds` | Max clock skew between publisher timestamp and server time. `0` disables replay protection, also when the host turns it on for all triggers. |
| `webhookNonceHeader` | Header with the id of a delivery, for a trigger **without** a signature. Default: SHA-256 of `timestamp \|\| body`. Ignored once a signature was verified: then only signed data counts, for GitHub the body. |
| `webhookRateLimitPermitsPerSecond`, `webhookRateLimitBurstSize`, `webhookRateLimitPerIp` | A trigger with a rate has a limit of its own. The other two alone change the limit of the host. |
| `webhookIpAllowList`, `webhookIpDenyList` | IP entries — CIDR (`10.0.0.0/8`, `2001:db8::/32`), inclusive range (`10.0.0.10-10.0.0.42`), wildcard (`10.0.*.*`), single address, or any combination. Accepts an array OR a comma-delimited string. With both lists, an address must be on the allow list and must not be on the deny list. |
| `webhookIpAllowListPreset` | Single curated publisher CIDR set. Presets: `github`, `stripe`, `shopify`, `atlassian`, `bitbucket`, `local` / `private`. Those of `twilio`, `square`, `slack`, `mailgun` and `zoom` are not reliable. |
| `webhookIpAllowListPresets` | Multiple presets combined (array or comma-delimited string). Merges with `webhookIpAllowListPreset` and the explicit `webhookIpAllowList`. |

Per-publisher cookbook example — GitHub:

```csharp
["webhook"] = new TriggerMetadata
{
    Type = TriggerType.Webhook,
    Inputs = new Dictionary<string, object?>
    {
        ["webhookSlug"] = "github-events",
        ["webhookHmacKey"] = "<the secret you configured at github.com/.../settings/hooks>",
        ["webhookSignatureScheme"] = "GitHub",
        ["webhookReplayToleranceSeconds"] = 300,
        ["webhookIpAllowListPreset"] = "github",
    }
}
```

GitHub signs the body and sends no timestamp. So a second delivery with exactly the same body is refused with `409` for twice the tolerance, here 10 minutes. This includes **Redeliver** on the page of GitHub.

The dashboard exposes a "Webhooks" tab that surfaces the recent-deliveries log and a 24-hour reason histogram (`GET /flows/api/webhooks/recent`, `GET /flows/api/webhooks/stats`). Rejected requests are persisted to the in-memory ring buffer (last 1 000 entries by default). For multi-replica deployments or long retention, swap the in-memory stores for a durable backend with `options.AddSqlServerWebhookHardening(conn)` or `options.AddPostgreSqlWebhookHardening(conn)` — see [Storage](storage.md).

---

## Multiple Triggers per Flow

A single flow can declare any combination of triggers:

```csharp
Triggers = new FlowTriggerCollection
{
    ["manual"]   = new TriggerMetadata { Type = TriggerType.Manual },
    ["nightly"]  = new TriggerMetadata
    {
        Type = TriggerType.Cron,
        Inputs = new Dictionary<string, object?> { ["cronExpression"] = "0 1 * * *" }
    },
    ["webhook"]  = new TriggerMetadata
    {
        Type = TriggerType.Webhook,
        Inputs = new Dictionary<string, object?>
        {
            ["webhookSlug"]   = "process-batch",
            ["webhookSecret"] = "batch-secret"
        }
    }
}
```

Each trigger type fires independently and creates a separate run.

---

## Idempotency

To prevent duplicate runs when the same event is delivered more than once (at-least-once delivery from upstream systems):

```http
POST /flows/api/flows/{id}/trigger
Content-Type: application/json
Idempotency-Key: batch-2026-04-19-001

{ "batchId": "BATCH-001" }
```

If a run with the same `Idempotency-Key` value already exists for this flow **and the same trigger**, FlowOrchestrator returns the existing `runId` without creating a new run. Upper and lower case do not matter, and spaces at the ends are ignored: `evt_1Ab` and `evt_1aB` are the same key.

The header name is configurable:

```csharp
options.RunControl.IdempotencyHeaderName = "Idempotency-Key";  // default
```

Idempotency keys work for both manual triggers and webhook triggers, but they are scoped per (flow, trigger key): the same key delivered to a flow's manual trigger and to its webhook trigger creates two separate runs. A re-run from the dashboard ignores the key of the original run.

A repeated request is answered with `duplicate: true` and the id of the first run once the first step of that run has been sent. When the same request arrives twice at the same moment, the second one waits for that, up to two seconds.

The key is registered just before the run is created, so a trigger that fails or whose process dies can leave a key behind that points at a run which never starts. A request with the same key then does not get that run's id (since 2.3; it did before, and the request was lost):

- **If the run was closed,** because its trigger failed, the request starts a new run at once.
- **Otherwise nobody can tell yet** whether the first trigger is still at work. The request fails with a `503` and `Retry-After`, until the registration is older than `options.RunControl.IdempotencyReservationTimeout` (30 s by default). After that it takes the key over and starts a new run. The dead run is cancelled and completed `Failed`, and its cancel reason names the run that replaced it. If many requests arrive at once, exactly one of them starts the new run, and the others get that run's id as duplicates.

In practice: a caller that gets a `503`, or no answer, should send the request again with the same key, with backoff and for longer than the reservation timeout.

### Per-run timeout override

Include the reserved `runTimeoutSeconds` key in the trigger JSON body to override `options.RunControl.DefaultRunTimeout` for that run only:

```http
POST /flows/api/flows/{id}/trigger
Content-Type: application/json

{ "batchId": "BATCH-001", "runTimeoutSeconds": 900 }
```

The value must be a positive whole number of seconds, as a number or as text; anything else is ignored and the global default applies. Once the deadline passes the run is marked `TimedOut` — lazily when a step is dispatched after the deadline, and proactively by the sweep governed by `options.RunControl.TimeoutEnforcementInterval`.

---

## Trigger Payload Access

The JSON body and headers of the triggering request are persisted and available in any step's inputs via expressions:

```csharp
// In StepMetadata.Inputs:
["orderId"]    = "@triggerBody()?.orderId",
["requestId"]  = "@triggerHeaders()['X-Request-Id']",
["allOrders"]  = "@triggerBody()?.orders"
```

See [Expressions](expressions.md) for the full expression reference.
