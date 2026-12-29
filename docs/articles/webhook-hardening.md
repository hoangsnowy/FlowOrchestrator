# Webhook Hardening (v1.25)

The dashboard webhook receive endpoint
(`POST /flows/api/webhook/{idOrSlug}`) ships an opt-in security pipeline
that turns it from a developer convenience into a production-grade public
ingestion surface. The endpoint caps the request body before anything else,
then the pipeline runs four gates in order:

```
BodySizeCap (endpoint) → IpAllowlist → RateLimit → SignatureVerify → ReplayCheck → Dispatch
```

Idempotency dedupe is not a pipeline gate — it runs later, inside
`FlowOrchestratorEngine.TriggerAsync`, after the pipeline has accepted the
delivery.

Each gate is opt-in via manifest fields and is a no-op when not configured.
With the default `WebhookEnforcementMode = Off` the endpoint behaves
as in v1.24 — every gate is skipped. One thing is different since 1.34.10: a trigger whose `webhookSecret` has no value refuses its deliveries.

## Three enforcement modes

| Mode | Gate behaviour | HTTP response | When to use |
|------|----------------|---------------|-------------|
| `Off` | Skipped | Same as v1.24 | Greenfield + flows that haven't migrated |
| `Audit` | Run + log + metrics + DLQ | 200 for whatever a gate objects to. An oversized body is capped before the pipeline and still returns 413, and a missing or wrong `X-Webhook-Key` returns 401 | One release before flipping to `Enforce` to confirm legitimate traffic still validates |
| `Enforce` | Run + log + metrics + DLQ + reject | 4xx on failure | Production lock-down |

Configure globally:

```csharp
builder.Services.AddFlowDashboard(opts => opts.UseWebhookSecurity(sec =>
{
    sec.UseEnforcementMode(WebhookEnforcementMode.Audit);
    sec.UseMaxBodyBytes(1_048_576);
    sec.UseReplayProtection(toleranceSeconds: 300);
    sec.UseRateLimit(permitsPerSecond: 50, burstSize: 100, perIp: true);
    sec.UseForwardedHeaders(depth: 1);
}));
```

## Just pick a preset

> [!IMPORTANT]
> **Manifest inputs alone enforce nothing.** `WebhookSecurityOptions.EnforcementMode` defaults to
> `Off`, and every gate documented on this page — signature verification, replay protection, rate
> limiting, IP allow/deny — is inert under `Off`. The pipeline accepts the request before any gate
> runs, so nothing is verified and **no violation is recorded** — not in `/flows/api/webhooks/stats`,
> not in the DLQ. Use `Audit` to record violations while still accepting requests.
>
> Set the mode once in DI, then configure per flow:
>
> ```csharp
> builder.Services.AddFlowDashboard(builder.Configuration, opts => opts.UseWebhookSecurity(sec =>
>     sec.UseEnforcementMode(WebhookEnforcementMode.Enforce)));
> ```
>
> `Audit` is the safe rollout step: it logs and counts violations while still accepting, so you can
> confirm a publisher's signatures verify before anything starts being rejected. The sample app runs
> in `Audit` deliberately — which is why a duplicate nonce there returns `200` and only moves a
> counter.

For the 16 built-in schemes in `PartnerSchemeRegistry` (14 publishers plus the
`Generic` catch-all and `GitHubLegacy`), the manifest side needs only
three fields. Pick a scheme and the verifier fills in the wire
format (header name, algorithm, encoding, prefix) automatically:

```csharp
Inputs = new Dictionary<string, object?>
{
    ["webhookSlug"] = "github-events",
    ["webhookHmacKey"] = "<secret from publisher dashboard>",
    ["webhookSignatureScheme"] = "GitHub",
}
```

Browse the [Per-publisher cookbook](#per-publisher-cookbook) for the
other 15 schemes. If your publisher isn't on the list, see
[Custom scheme reference](#custom-scheme-reference) for full manifest
control or [Bring your own scheme](#bring-your-own-scheme) to plug a
custom verifier through DI.

## Migrating from v1.24

v1.24 used `webhookSecret` / `webhookSecretPrevious` as the HMAC key
fields. v1.25 renames them to make the role explicit; the v1.24 names
keep working as aliases.

| v1.24 manifest field    | v1.25 equivalent          | Notes                                                                                                                                          |
| ----------------------- | ------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------- |
| `webhookSecret`         | `webhookHmacKey`          | Legacy alias; honoured as fallback for the key of the signature. `webhookHmacKey` wins there when both are set; the pipeline emits EventId 4011 once per flow on the first conflict. A `webhookSecret` also has to come as `X-Webhook-Key` with every delivery, a signed one too. |
| `webhookSecretPrevious` | `webhookHmacKeyPrevious`  | Same precedence rule as above.                                                                                                                 |

Existing v1.24 manifests using only `webhookSecret` continue to work
unchanged. Removal of the legacy names is planned for v2.0; no
`[Obsolete]` attribute is applied yet.

## Per-publisher cookbook

Each example shows the manifest inputs needed for the named publisher. The
HMAC verifier is generic — set `webhookSignatureScheme` and the wire
format is resolved through `PartnerSchemeRegistry`. Use `Custom` for any
publisher not on the built-in list.

A `webhookSignatureScheme` value that nothing can verify — not a built-in
name, not registered with `RegisterScheme` or `AddWebhookSignatureVerifier`,
or `Custom` with a signed-payload strategy that was never registered with
`AddCustomSignatureStrategy` — is a configuration error, not "unsigned":
`MapFlowDashboard` throws for a registered flow that names one (in `Enforce`
and `Audit`), and a delivery to such a trigger is rejected with `401` /
`signature_scheme_unknown` (`Audit` records it and lets it through; EventId
4012). For a trigger whose requests are not signed, set it to `None`, or leave it out together with the HMAC key.

### A key that nothing checks

A trigger with a key was meant to be protected. When nothing would check that key, `MapFlowDashboard` throws for a
registered flow in `Enforce` and `Audit`. On a host that has not seen the flow at startup, its deliveries are treated as the table says (EventId 4015).
In `Off`, the default, the host starts, and logs with the first delivery what is wrong:

| The trigger sets | Delivery | Do this |
| --- | --- | --- |
| `webhookHmacKey` without `webhookSignatureScheme` | `401` / `signature_scheme_missing` in `Enforce`, recorded in `Audit`, not looked at in `Off` | Name the scheme of the sender. If its requests are not signed, use `webhookSecret` instead, or set the scheme to `None`. |
| `webhookSecret` without a value, for example because the setting is missing | `401` / `secret_not_configured` in every mode. Where signatures are checked, not when `webhookHmacKey` and its scheme stand beside it | Supply the value, or leave the input out if everybody may call the webhook. With a scheme, set `EnforcementMode` to `Enforce`, put the key into `webhookHmacKey` and leave this input out: its value has to come as `X-Webhook-Key` with every delivery, a signed one too. In `Off` do not leave it out: nothing else protects the webhook there. |
| `webhookSignatureScheme` and a `webhookHmacKey` without a value | `401` / `key_not_configured` in `Enforce`, recorded in `Audit`, not looked at in `Off` | Supply the value. |

A blank text counts as no value, and so does anything that is not a text or a number, such as `configuration.GetSection("Key")`
without `.Value`. A verifier registered with `AddWebhookSignatureVerifier` needs no key in the inputs.

Up to 1.34.9 the first two were accepted without a word, so everybody who knew the URL could start runs.

**With the default `Off`, no signature and no IP list is checked,** also when the trigger names its scheme and key. The host logs a
warning with the first delivery to each such trigger (EventId 4019). Only `webhookSecret` protects a webhook in that mode.

**The gates come with `AddFlowDashboard`.** On a host that maps the dashboard without calling it, only `webhookSecret` is checked. In `Enforce` and `Audit`
such a host does not start with a trigger that sets a scheme, an HMAC key or an IP list; in `Enforce`, a delivery to one that it has not seen at startup is
refused with `401` / `webhook_security_missing`.

### GitHub (`X-Hub-Signature-256`)

```csharp
Inputs = new Dictionary<string, object?>
{
    ["webhookSlug"] = "github-events",
    ["webhookHmacKey"] = "<secret from github.com/.../settings/hooks>",
    ["webhookSignatureScheme"] = "GitHub",
    ["webhookNonceHeader"] = "X-GitHub-Delivery",
    ["webhookIpAllowListPreset"] = "github",
}
```

### Stripe (`Stripe-Signature`)

Multi-value `t=…,v1=…` header. The verifier parses the timestamp out of
`t=` and uses every `v1=` candidate (Stripe rotates the second signing
key during rotation windows).

```csharp
Inputs = new Dictionary<string, object?>
{
    ["webhookSlug"] = "stripe-events",
    ["webhookHmacKey"] = "<whsec_… from Stripe dashboard>",
    ["webhookSignatureScheme"] = "Stripe",
    ["webhookReplayToleranceSeconds"] = 300,   // Stripe's recommended window
    ["webhookIpAllowListPreset"] = "stripe",
}
```

### Slack (`X-Slack-Signature`)

`v0=` digest over `v0:{ts}:{body}`. Slack supplies the timestamp in
`X-Slack-Request-Timestamp`.

```csharp
Inputs = new Dictionary<string, object?>
{
    ["webhookSlug"] = "slack-commands",
    ["webhookHmacKey"] = "<signing secret from api.slack.com app>",
    ["webhookSignatureScheme"] = "Slack",
    ["webhookReplayToleranceSeconds"] = 300,
}
```

### Shopify (`X-Shopify-Hmac-SHA256`)

Base64 SHA-256 over the raw body.

```csharp
Inputs = new Dictionary<string, object?>
{
    ["webhookSlug"] = "shopify-orders",
    ["webhookHmacKey"] = "<webhook secret from Shopify admin>",
    ["webhookSignatureScheme"] = "Shopify",
}
```

### Twilio (`X-Twilio-Signature`)

SHA-1 base64 over `{absoluteUrl}{sortedFormParams}`. Twilio and `GitHubLegacy`
are the two built-in schemes that require `AllowLegacySha1 = true` (both sign
with HMAC-SHA1).

> [!IMPORTANT]
> **The webhook endpoint of 1.x reads JSON only.** Twilio sends messages and calls as
> `application/x-www-form-urlencoded`: such a delivery gets `400 Invalid JSON payload.`,
> whatever its signature is. FlowOrchestrator 2.0 and later read forms.

For a JSON body Twilio signs the URL, with the hash of the body in it (`bodySHA256`).
Since 1.34.10 the verifier compares that hash with the body, and refuses a body when the
URL has no hash. The same applies to a `Custom` scheme with the strategy `UrlPlusSortedForm`.
Make sure that your reverse proxy passes on both the URL and the body as they came.

Keep the header `X-Twilio-Signature` out of the logs of the proxy: whoever sees the signature of
one delivery may be able to make another request that it fits, because Twilio does not separate
the URL from the fields of a form when it signs them. FlowOrchestrator stores it with the other
headers of a delivery; the dashboard shows it to operators and masks it for viewers.

```csharp
Inputs = new Dictionary<string, object?>
{
    ["webhookSlug"] = "twilio-events",
    ["webhookHmacKey"] = "<Auth Token from Twilio console>",
    ["webhookSignatureScheme"] = "Twilio",
}
```

### Square, Zoom, Linear, Dropbox, Calendly, Bitbucket, Atlassian, MicrosoftTeams

Same shape — set `webhookSignatureScheme` to the exact enum name
(`"MicrosoftTeams"`, no space). Names are matched case-insensitively but must
otherwise be exact: an unrecognised name is rejected as described above
(`signature_scheme_unknown`). See `PartnerSchemeRegistry` for the
exact spec each one resolves to.

`MicrosoftTeams` cannot be verified by 1.x: the signature is in the `Authorization`
header, which the endpoint removes before the check, so `Enforce` refuses every
delivery. FlowOrchestrator 2.0 and later verify it.

### Mailgun (body-resident signature)

Mailgun puts the signature triple (`timestamp`, `token`, `signature`) inside
the JSON body, not headers. The verifier extracts them and HMACs
`{timestamp}{token}`.

```csharp
Inputs = new Dictionary<string, object?>
{
    ["webhookSlug"] = "mailgun-events",
    ["webhookHmacKey"] = "<Mailgun API key>",
    ["webhookSignatureScheme"] = "Mailgun",
}
```

### Custom (full manifest control)

Use this only if your publisher isn't in the built-in list. ~10% of
users will need it. The full field set lives in
[Custom scheme reference](#custom-scheme-reference); a minimal example:

```csharp
Inputs = new Dictionary<string, object?>
{
    ["webhookSlug"] = "myapp-events",
    ["webhookHmacKey"] = "<secret>",
    ["webhookSignatureScheme"] = "Custom",
    ["webhookSignatureHeader"] = "X-MyApp-Signature",
    ["webhookSignatureAlgorithm"] = "sha512",
}
```

For exotic byte compositions (e.g. AWS SigV4-style canonical requests),
register a custom byte-builder strategy in DI and reference it by name —
see [Custom scheme reference](#custom-scheme-reference). For a fully
pluggable verifier (asymmetric, KMS, query-string carriers), see
[Bring your own scheme](#bring-your-own-scheme).

## Zero-downtime key rotation

Set both `webhookHmacKey` (current) and `webhookHmacKeyPrevious` (rotated-out)
on the trigger. The verifier hashes the request against both keys without
short-circuiting (timing-safe). Successful matches against the previous key
emit `EventId 4010 WebhookSecretRotationUsedPrevious` so you can monitor
when it's safe to retire the old value.

```csharp
Inputs["webhookHmacKey"] = "new-secret-2026-Q2";
Inputs["webhookHmacKeyPrevious"] = "old-secret-2026-Q1";
```

The v1.24 names `webhookSecret` / `webhookSecretPrevious` are legacy
aliases for the same rotation pair — see
[Migrating from v1.24](#migrating-from-v124).

## Replay protection
> Enforced only when `EnforcementMode` is `Enforce`. Under `Audit` violations are counted and logged but the request is still accepted; under the default `Off` nothing below takes effect at all.

Two complementary defences:

- **Skew window.** `webhookReplayToleranceSeconds` rejects any request whose
  timestamp drifts more than the configured number of seconds from the
  server's clock. `0` (default) disables the check.
- **Nonce ledger.** Every accepted request registers a
  `(flowId, triggerKey, nonce)` row in `IWebhookReplayStore`; a duplicate
  is a replay and gets `409 Conflict`. The nonce is either the explicit
  `webhookNonceHeader` (e.g. `X-GitHub-Delivery`) or
  `SHA-256(timestamp || body)` when no header is supplied. A nonce longer
  than 256 characters is registered as `sha256:` + its hex digest
  (`WebhookReplayNonceStorage`), so it still dedupes on every backend.

The `WebhookReplayJanitor` background service purges expired entries
every minute. For multi-replica deployments use the SQL Server or
PostgreSQL backend (see [Storage](storage.md#webhook-hardening-backends-v125))
— the in-memory store is single-process and would let a replay through
on a second replica.

## Rate limiting
> Enforced only when `EnforcementMode` is `Enforce`. Under `Audit` violations are counted and logged but the request is still accepted; under the default `Off` nothing below takes effect at all.

Token-bucket limiter built on `System.Threading.RateLimiting`, keyed
per-flow or per `flowId|clientIp` when `webhookRateLimitPerIp = true`.

```csharp
Inputs["webhookRateLimitPermitsPerSecond"] = 10;
Inputs["webhookRateLimitBurstSize"] = 20;
Inputs["webhookRateLimitPerIp"] = true;
```

429 responses emit `EventId 4003 WebhookRateLimited`; the retry-after hint is
not sent as a `Retry-After` header — it is exposed on the
`flow.webhook.rate_limit.retry_after_ms` span tag.

## IP allow / deny list
> Enforced only when `EnforcementMode` is `Enforce`. Under `Audit` violations are counted and logged but the request is still accepted; under the default `Off` nothing below takes effect at all.

`CidrMatcher` accepts every common notation for an IP allow / deny list,
mix-and-match in the same array:

| Notation | Example | Notes |
|----------|---------|-------|
| CIDR | `10.0.0.0/8`, `2001:db8::/32` | IPv4 + IPv6 |
| Single address | `203.0.113.42` | Auto-promoted to `/32` (IPv4) / `/128` (IPv6) |
| Inclusive range | `10.0.0.10-10.0.0.42` | Bytewise compare; works for IPv6 too (`2001:db8::1-2001:db8::ff`) |
| Octet wildcard | `10.0.*.*` | Equivalent to the matching CIDR (`10.0.0.0/16`); `*.*.*.*` matches everything |

```csharp
// Mix-and-match in any combination.
Inputs["webhookIpAllowList"] = new[]
{
    "10.0.0.0/8",                     // CIDR
    "172.16.0.10-172.16.0.42",        // inclusive range
    "192.168.5.*",                    // wildcard /24
    "203.0.113.42",                   // single address
    "2001:db8::/32",                  // IPv6 CIDR
    "::1/128",                        // IPv6 loopback
};

Inputs["webhookIpDenyList"] = new[]
{
    "203.0.113.0/24",                 // ban a /24
    "198.51.100.0-198.51.100.99",     // ban a range
};
```

The list can also be a single comma-delimited string, which is more friendly
for `appsettings.json` configuration:

```json
{
  "webhookIpAllowList": "10.0.0.0/8, 172.16.0.0-172.16.255.255, 192.168.*.*"
}
```

Allow takes precedence when both are set: a request must match the allow
list AND not match the deny list to pass. If only the allow list is set the
request must match it; if only the deny list is set every non-matching IP
passes.

**A list that cannot be read is an error, not "no list".** In `Enforce` and `Audit`, `MapFlowDashboard` throws for an entry that is none of the forms
above (an IPv4 address needs all four parts), for an unknown preset, and for an allow list that is set but empty. On a host that has not seen the flow at startup
its deliveries are refused with `403` / `ip_rules_invalid` (`Audit` records them). Up to 1.34.9 such entries were dropped, and a
misspelled preset admitted everybody.

A listener on both address families (`http://*:8080`, the default in containers) reports an IPv4 caller as
`::ffff:203.0.113.7`. IPv4 entries apply to it, and an entry in that notation applies to IPv4 callers.

A deny list without entries blocks nobody, and neither does any deny list when the address of the caller is not known, as on a
Unix socket without `UseForwardedHeaders`. An allow list admits nobody then.

### Curated publisher presets (`KnownPublisherCidrs`)

For known publishers, name a preset instead of pasting CIDRs into every flow:

```csharp
Inputs["webhookIpAllowListPreset"] = "github";
```

Presets bundled with the library:

| Preset | What it covers |
|--------|----------------|
| `github` | GitHub published webhook ranges (api.github.com/meta — 4 IPv4 + 2 IPv6) |
| `stripe` | Stripe webhook source IPs |
| `shopify` | Shopify partner-published ranges |
| `twilio` | Twilio "Network Connectivity" ranges |
| `square` | Square developer-docs ranges |
| `atlassian` / `bitbucket` | Atlassian Cloud / Bitbucket Cloud (ip-ranges.atlassian.com) |
| `slack` | Slack outbound IP ranges |
| `mailgun` | Mailgun control-panel IPs |
| `zoom` | Zoom marketplace publisher ranges |
| `local` / `localhost` / `private` | RFC 1918 private + loopback (IPv4 + IPv6 + link-local) — for dev environments |

Use multiple presets in one flow with `webhookIpAllowListPresets` (plural):

```csharp
// Array form
Inputs["webhookIpAllowListPresets"] = new[] { "github", "local" };

// Or comma-delimited string (appsettings.json friendly)
Inputs["webhookIpAllowListPresets"] = "github,stripe,local";
```

The plural form merges with the singular `webhookIpAllowListPreset` and the
explicit `webhookIpAllowList` — all three sources combine into a single
matcher. Use a custom array for environment-specific deltas; use presets for
the well-known partner ranges.

> **Caveat.** Presets are point-in-time snapshots of each publisher's
> documentation. They drift. For production lock-down treat them as a
> defensive baseline, then verify against the publisher's current
> authoritative IP-range page before relying on them solo. Combine with an
> explicit list when you need newer / extra ranges.

### Reverse-proxy / `X-Forwarded-For`

`WebhookSecurityOptions.ForwardedHeaderDepth` is the **number of trusted
reverse proxies in front of the app** (load balancer, ingress, CDN …). It
decides which address the IP allow / deny lists and per-IP rate limits see:

```csharp
opts.UseWebhookSecurity(sec => sec.UseForwardedHeaders(depth: 1));
```

Every proxy **appends the address it received the request from** to
`X-Forwarded-For` (never its own). Behind N proxies the last N entries were
written by your proxies, and the leftmost of those — the entry N positions
from the right — is the caller. Anything further left came in the caller's
own header and is ignored. This is the same rule as ASP.NET Core's
`ForwardedHeadersMiddleware` with `ForwardLimit = N`.

An entry may carry a port (`203.0.113.7:51234`, as Azure Application Gateway writes it); it is ignored.

- `0` (default) — ignore the header; use `HttpContext.Connection.RemoteIpAddress`.
- `1` — one proxy (e.g. nginx with `$proxy_add_x_forwarded_for`): the **last**
  entry is the caller. `X-Forwarded-For: 192.30.252.10, 203.0.113.50` resolves
  to `203.0.113.50`; the first entry was sent by the caller.
- `2` — e.g. CDN → ingress → app: the second entry from the right.
- If the header has fewer than N entries, the socket address is used.

Set it to exactly the number of proxies you operate. One too many lets a
caller choose its own address (allow-list bypass, rate-limit evasion); one too
few reports a proxy's address for every caller.

## Body size cap

`WebhookSecurityOptions.MaxBodyBytes` (default 1 MiB) is enforced via
`WebhookRequestBuffer.ReadAsync` before JSON parsing and before the security
pipeline runs, so the cap applies in every enforcement mode including `Audit`.
Oversized requests return `413 Payload Too Large`. (EventId 4004 is reserved for
this case but is not currently emitted.)

## DLQ + dashboard surface

Every accepted and rejected delivery is persisted to
`IWebhookRejectionStore` (in-memory ring buffer, 1 000 entries by default,
or Sql/Postgres for long retention). The dashboard exposes:

- `GET /flows/api/webhooks/recent?flowId=&reason=&rejectedOnly=&skip=&take=`
  — listing with filters.
- `GET /flows/api/webhooks/stats?hours=24` — counts by reason for the
  configured look-back window.
- A "Webhooks" tab in the SPA renders both as a recent-deliveries table
  with reason chips and a 24-hour reason histogram.

## Observability

Counters and histograms (see [Observability](observability.md#what-is-emitted)):

- `webhook_received_total{flow,result,scheme}`
- `webhook_rejected_total{flow,reason}`
- `webhook_body_bytes`
- `webhook_processing_ms{flow,result}`

EventIds 4000–4099 reserved; 4000–4012, 4015 and 4019 allocated today (4000, 4004 and 4009
are reserved but not currently emitted). Full list in
[Observability — EventIds](observability.md#logger-scopes-and-eventids).

The existing `flow.webhook.receive` activity gains tags
`flow.webhook.scheme`, `flow.webhook.client_ip`,
`flow.webhook.replay_skew_ms`, `flow.webhook.rate_limit.retry_after_ms`,
`flow.webhook.result`, and `flow.webhook.reject_reason`.

## Custom scheme reference

When `webhookSignatureScheme = "Custom"` the verifier composes its
behaviour from the manifest fields below instead of looking up a
built-in spec in `PartnerSchemeRegistry`. Most users will never need
these — pick a built-in scheme first.

### Signature fields

| Field                                  | Meaning                                                                                                |
| -------------------------------------- | ------------------------------------------------------------------------------------------------------ |
| `webhookSignatureHeader`               | Header carrying the digest (e.g. `X-MyApp-Signature`).                                                 |
| `webhookSignatureAlgorithm`            | `sha1`, `sha256` (default), `sha384`, `sha512`. SHA-1 also requires `AllowLegacySha1`.                 |
| `webhookSignatureEncoding`             | `hexLower` (default), `hexUpper`, `base64`, `base64Url`.                                               |
| `webhookSignaturePrefix`               | Prefix stripped from the header value before decoding (e.g. `sha256=`).                                |
| `webhookSignatureMultiValueDelimiter`  | Multi-value separator (Stripe `,`, etc.); enables key=value parsing.                                   |
| `webhookSignatureKeyValueSeparator`    | Key/value separator inside each segment; defaults to `=`.                                              |
| `webhookSignatureValueKey`             | Segment key whose value is the signature (Stripe `v1`).                                                |
| `webhookHeaderValuePrefix`             | Prefix on the whole header line, stripped before parsing (Microsoft Teams `HMAC `).                    |
| `webhookAcceptMultipleSignatures`      | When `true`, every matching segment is treated as a candidate.                                         |
| `webhookAcceptedVersions`              | Allowlist of segment keys (`["v0", "v1"]`); other segments ignored.                                    |
| `webhookSignedPayloadStrategy`         | `RawBody` (default), `TimestampDotBody`, `ColonDelimited`, `UrlPlusSortedForm`, `UrlPlusBody`, `TimestampPlusToken`, `Custom`. |
| `webhookSignedPayloadDelimiter`        | Delimiter between timestamp and body for delimited strategies.                                         |
| `webhookSignedPayloadVersion`          | Version literal injected for `ColonDelimited` (e.g. Slack `v0`).                                       |
| `webhookCustomStrategyName`            | Name of a strategy registered through `AddCustomSignatureStrategy(...)`; required when strategy = `Custom`. |

### Timestamp fields

| Field                       | Meaning                                                                                                       |
| --------------------------- | ------------------------------------------------------------------------------------------------------------- |
| `webhookTimestampHeader`    | Header that carries the publisher timestamp when it is not embedded in the signature header.                  |
| `webhookTimestampValueKey`  | Multi-value key whose value is the timestamp (Stripe `t`).                                                    |
| `webhookRequireTimestamp`   | When `true`, missing timestamps fail closed.                                                                  |

### Replay fields

| Field                              | Meaning                                                                                                       |
| ---------------------------------- | ------------------------------------------------------------------------------------------------------------- |
| `webhookReplayToleranceSeconds`    | Maximum allowed clock skew. `0` (default) disables replay protection.                                         |
| `webhookNonceHeader`               | Header used for the nonce ledger (e.g. `X-GitHub-Delivery`); falls back to SHA-256 of `timestamp \|\| body`. |

### Rate-limit fields

| Field                                  | Meaning                                                                |
| -------------------------------------- | ---------------------------------------------------------------------- |
| `webhookRateLimitPermitsPerSecond`     | Steady-state token-bucket rate.                                        |
| `webhookRateLimitBurstSize`            | Maximum token burst.                                                   |
| `webhookRateLimitPerIp`                | When `true`, the bucket key is `flowId\|clientIp` instead of `flowId`. |

### IP allow / deny fields

| Field                              | Meaning                                                                                                       |
| ---------------------------------- | ------------------------------------------------------------------------------------------------------------- |
| `webhookIpAllowList`               | Explicit list of CIDRs / ranges / wildcards / single addresses.                                               |
| `webhookIpDenyList`                | Same shape as the allow list; allow takes precedence when both are set.                                       |
| `webhookIpAllowListPreset`         | Single curated preset (`github`, `stripe`, …) drawn from `KnownPublisherCidrs`.                               |
| `webhookIpAllowListPresets`        | Plural form; comma-string or array. Merges with the singular form and the explicit list.                      |

For exotic byte compositions, register a custom strategy in DI and
reference it from `webhookCustomStrategyName`:

```csharp
opts.UseWebhookSecurity(sec =>
    sec.AddCustomSignatureStrategy("myapp-canonical", ctx => /* byte[] */));
```

```csharp
Inputs["webhookSignedPayloadStrategy"] = "Custom";
Inputs["webhookCustomStrategyName"] = "myapp-canonical";
```

## Register a named scheme without writing a verifier

When the wire format fits the built-in HMAC verifier but the publisher isn't in
`PartnerSchemeRegistry`, register a named spec once at startup instead of
repeating the `Custom` field set on every flow:

```csharp
builder.Services.AddFlowDashboard(opts => opts.UseWebhookSecurity(sec =>
    sec.RegisterScheme("AcmePartner", new WebhookSignatureSpec
    {
        HeaderName = "X-Acme-Signature",
        Algorithm = HmacAlgorithm.Sha256,
        Encoding = SignatureEncoding.HexLower,
        Prefix = "sha256=",
        SignedPayloadStrategy = SignedPayloadStrategy.RawBody,
    })));
```

```csharp
Inputs["webhookSignatureScheme"] = "AcmePartner";
```

Registered names are matched case-insensitively and are checked *before* the
built-in enum, so registering a name that matches a built-in scheme shadows it.
The specs live on `WebhookSecurityOptions.CustomSchemes`.

## Bring your own scheme

When the wire format doesn't fit any built-in scheme nor the `Custom`
manifest shape — asymmetric verification, KMS-backed digests, query-string
signature carriers — register a full `IWebhookSignatureVerifier` in DI and
reference it by name from the manifest.

```csharp
public sealed class AcmeCorpVerifier : IWebhookSignatureVerifier
{
    public WebhookSignatureResult Verify(WebhookSignatureContext context)
    {
        // Read context.Headers / context.Body and verify against your KMS,
        // public key, etc. Return Success / SuccessWithRotation / Failure(reason).
        return WebhookSignatureResult.Success;
    }
}

builder.Services.AddWebhookSignatureVerifier<AcmeCorpVerifier>("AcmeCorp");
```

```csharp
Inputs["webhookSignatureScheme"] = "AcmeCorp";
```

The pipeline resolves in this order: DI-registered verifier
(`AddWebhookSignatureVerifier<T>`) → operator-registered spec (`RegisterScheme`)
→ built-in `WebhookSignatureScheme` enum match → `Custom` manifest shape. Scheme
names are case-insensitive; DI names can never shadow a built-in because
collisions with a built-in scheme name (or the literal `"Custom"`) throw
`ArgumentException` at registration time.

## Recommended rollout

1. Ship `EnforcementMode = Audit` with `webhookSignatureScheme` populated
   on every webhook trigger. Verify legitimate traffic in the dashboard
   "Webhooks" tab; expect no rejections in the histogram.
2. Add `webhookReplayToleranceSeconds = 300` and IP allowlist / preset.
   Watch for skew-related rejections — clock-drifted publishers will
   surface here.
3. Add rate limit values that match your normal traffic envelope plus a
   reasonable burst.
4. Flip to `EnforcementMode = Enforce` once the audit period has passed.
5. For multi-replica deployments, register Sql or Postgres backends
   (`AddSqlServerWebhookHardening` / `AddPostgreSqlWebhookHardening`)
   before flipping to `Enforce` — otherwise replay protection is
   per-replica only.
