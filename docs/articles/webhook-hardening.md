# Webhook Hardening (v1.25)

The webhook endpoint of the dashboard (`POST /flows/api/webhook/{idOrSlug}`) can check a delivery before it starts a run:
where it comes from, how many there are, who signed it, and whether it has been here before. These gates run in this order:

```
BodySizeCap (endpoint) → IpAllowlist → RateLimit → SignatureVerify → ReplayCheck → SharedKey (endpoint) → Dispatch
```

The endpoint itself answers `404` for an unknown URL, `403` for a disabled flow, `413` for a body over the cap and `400` for one that
is neither JSON nor a form. The shared key is `webhookSecret`, which the caller sends in the `X-Webhook-Key` header.

Idempotency dedupe is not a pipeline gate — it runs later, inside
`FlowOrchestratorEngine.TriggerAsync`, after the pipeline has accepted the
delivery.

A gate does nothing until the trigger configures it, or the host does so for all webhook triggers (`UseRateLimit`,
`UseReplayProtection`). The default `WebhookEnforcementMode` is `Enforce` (since 2.0): every configured gate rejects violating
requests. With `Off` (the 1.x default) every gate is skipped.

## Three enforcement modes

| Mode | Gate behaviour | HTTP response | When to use |
|------|----------------|---------------|-------------|
| `Off` | Skipped | Only the endpoint's own checks refuse: `404`, `403` for a disabled flow, `413`, `400`, and `401` for the shared key | Explicit opt-out (the 1.x default) while a publisher is being fixed |
| `Audit` | Run + log + metrics + delivery log | As in `Off`: what a gate objects to goes on | Before `Enforce`, to see whether legitimate traffic passes |
| `Enforce` | Run + log + metrics + delivery log + reject | `401`, `403`, `409` or `429` when a gate objects | Production |

Configure globally:

```csharp
builder.Services.AddFlowDashboard(builder.Configuration, opts => opts.UseWebhookSecurity(sec =>
{
    sec.UseEnforcementMode(WebhookEnforcementMode.Audit);
    sec.UseMaxBodyBytes(1_048_576);
    sec.UseReplayProtection(toleranceSeconds: 300);
    sec.UseRateLimit(permitsPerSecond: 50, burstSize: 100, perIp: true);
    sec.UseForwardedHeaders(depth: 1);
}));
```

Without `builder.Configuration`, `AddFlowDashboard` does not read `appsettings.json`, and Basic Auth from there is not in effect.

### What `Audit` does

When a gate objects to a delivery, `Audit` logs it, counts it, and writes it to the [delivery log](#delivery-log--dashboard-surface) with the
status that `Enforce` would answer. Then the delivery goes on: the log and the metrics call it rejected, and its run starts all the same.
Three things to know before you rely on it:

- **Only the first objection is recorded.** After an objection of the IP list the rate limit is not asked. After either of them the
  replay gate is not asked, and a wrong signature is not recorded. The signature is only looked at if the trigger has a `webhookSecret`,
  for the next point. So correct what you see, and look again.
- **The shared key is still checked.** If the key is in `webhookSecret` and the signature is wrong or missing, the caller has to send
  the key in `X-Webhook-Key`; otherwise the answer is `401`, as in `Enforce`. A delivery whose signature is right needs no such header,
  also when another gate objected to it. With the key in `webhookHmacKey` nothing more is asked, and the delivery starts a run.
- **The endpoint's own checks still refuse:** a disabled flow (`403`), a body over the cap (`413`) or one that cannot be read (`400`).

## Just pick a preset

> [!IMPORTANT]
> **Since 2.0, `WebhookSecurityOptions.EnforcementMode` defaults to `Enforce`.** Every gate a
> trigger declares on this page — signature verification, replay protection, rate limiting, IP
> allow/deny — rejects violating requests. In 1.x the default was `Off`.
>
> Change the mode once in DI:
>
> ```csharp
> builder.Services.AddFlowDashboard(builder.Configuration, opts => opts.UseWebhookSecurity(sec =>
>     sec.UseEnforcementMode(WebhookEnforcementMode.Audit)));
> ```
>
> `Audit` is the step before it: you see whether the signatures of a publisher verify before anything is
> rejected. The sample app runs in `Audit` when you start it on its own, so a duplicate nonce returns
> `200` there and only moves a counter. Under the AppHost all its instances run in `Enforce`.

For the built-in schemes in `PartnerSchemeRegistry` the manifest needs only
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
other schemes. If your publisher isn't on the list, see
[Custom scheme reference](#custom-scheme-reference) for full manifest
control or [Bring your own scheme](#bring-your-own-scheme) to plug a
custom verifier through DI.

## Migrating from v1.24

v1.24 used `webhookSecret` / `webhookSecretPrevious` as the HMAC key
fields. v1.25 renames them to make the role explicit; the v1.24 names
keep working as aliases.

| v1.24 manifest field    | v1.25 equivalent          | Notes                                                                                                                                          |
| ----------------------- | ------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------- |
| `webhookSecret`         | `webhookHmacKey`          | Legacy alias; honoured as fallback. `webhookHmacKey` wins when both are set; the pipeline emits EventId 4011 once per flow on the first conflict. |
| `webhookSecretPrevious` | `webhookHmacKeyPrevious`  | Same precedence rule as above.                                                                                                                 |

Existing v1.24 manifests using only `webhookSecret` continue to work
unchanged. `webhookSecret` has two uses:

- **Without `webhookSignatureScheme`** it is a shared key: the caller sends it in `X-Webhook-Key`, or as `Authorization: Bearer <key>`.
  This is the way to protect a webhook whose sender does not sign its requests.
- **With a scheme** it is the key of the signatures, unless `webhookHmacKey` is set. A delivery whose signature verifies is accepted
  without an `X-Webhook-Key` header.

## Per-publisher cookbook

Each example shows the manifest inputs needed for the named publisher. The
HMAC verifier is generic — set `webhookSignatureScheme` and the wire
format is resolved through `PartnerSchemeRegistry`. Use `Custom` for any
publisher not on the built-in list.

| `webhookSignatureScheme` | Signature header | Signed content | Key bytes |
| --- | --- | --- | --- |
| `GitHub` | `X-Hub-Signature-256: sha256=<hex>` | raw body | UTF-8 |
| `GitHubLegacy` | `X-Hub-Signature: sha1=<hex>` (needs `AllowLegacySha1`) | raw body | UTF-8 |
| `Bitbucket`, `Atlassian` | `X-Hub-Signature: sha256=<hex>` | raw body | UTF-8 |
| `Stripe` | `Stripe-Signature: t=<ts>,v1=<hex>,…` | `{t}.{body}` | UTF-8 |
| `Calendly` | `Calendly-Webhook-Signature: t=<ts>,v1=<hex>` | `{t}.{body}` | UTF-8 |
| `Slack` | `X-Slack-Signature: v0=<hex>` + `X-Slack-Request-Timestamp` | `v0:{ts}:{body}` | UTF-8 |
| `Zoom` | `X-Zm-Signature: v0=<hex>` + `X-Zm-Request-Timestamp` | `v0:{ts}:{body}` | UTF-8 |
| `Shopify` | `X-Shopify-Hmac-SHA256: <base64>` | raw body | UTF-8 |
| `Twilio` | `X-Twilio-Signature: <base64>` (HMAC-SHA1, needs `AllowLegacySha1`) | `{url}{sorted form fields}` | UTF-8 |
| `Square` | `X-Square-HmacSha256-Signature: <base64>` | `{url}{body}` | UTF-8 |
| `Linear` | `Linear-Signature: <hex>` | raw body | UTF-8 |
| `Dropbox` | `X-Dropbox-Signature: <hex>` | raw body | UTF-8 |
| `Mailgun` | in the JSON body (`signature.signature`) | `{timestamp}{token}` | UTF-8 |
| `MicrosoftTeams` | `Authorization: HMAC <base64>` | raw body | base64-decoded token |
| `StandardWebhooks` | `webhook-signature: v1,<base64> …` + `webhook-id` + `webhook-timestamp` | `{webhook-id}.{webhook-timestamp}.{body}` | base64-decoded part after `whsec_` |
| `Generic` | `X-Signature: sha256=<hex>` | raw body | UTF-8 |
| `Custom` | from the [manifest fields](#custom-scheme-reference) | | |

All of them use HMAC-SHA256 unless noted, and compare every candidate signature
against the current and previous key in constant time.

The endpoint takes `POST` requests, starts a run and answers `{ "runId", "duplicate", "message" }`. It does not wait for the run, and
it does not answer in the format of a provider: see [Handshakes](#handshakes-dropbox-slack-zoom).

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
registered flow. On a host that has not seen the flow at startup, its deliveries are treated as the table says (EventId 4015):

| The trigger sets | Delivery | Do this |
| --- | --- | --- |
| `webhookHmacKey` without `webhookSignatureScheme` | `401` / `signature_scheme_missing` in `Enforce`, recorded in `Audit`, not looked at in `Off` | Name the scheme of the sender. If its requests are not signed, use `webhookSecret` instead, or set the scheme to `None`. |
| `webhookSecret` without a value, for example because the setting is missing | `401` / `secret_not_configured` in every mode. In `Enforce` and `Audit`, not when `webhookHmacKey` and its scheme stand beside it | Supply the value, or leave the input out if everybody may call the webhook. |
| `webhookSignatureScheme` and a `webhookHmacKey` without a value | `401` / `key_not_configured` in `Enforce`, recorded in `Audit`, not looked at in `Off` | Supply the value. |

A blank text counts as no value, and so does anything that is not a text or a number, such as `configuration.GetSection("Key")`
without `.Value`. A verifier registered with `AddWebhookSignatureVerifier` needs no key in the inputs.

### What stops the host from starting

`MapFlowDashboard` reads the webhook triggers of all registered flows. It throws, and names the flow, the trigger and the input, for:

| Problem | In `Off` too |
| --- | --- |
| A scheme that nothing can verify | no |
| [A key that nothing checks](#a-key-that-nothing-checks) | only `webhookSecret` without a value |
| [An IP list that cannot be read](#ip-allow--deny-list) | no |
| A limit that cannot be read: `webhookReplayToleranceSeconds`, `webhookRateLimitPermitsPerSecond`, `webhookRateLimitBurstSize`, `webhookRateLimitPerIp` ([allowed values](#replay-fields)) | no |
| An input that is set twice in different spellings, such as `webhookSecret` and `WebhookSecret`. The names of inputs are read in any case. | yes |

It also throws when `AddFlowDashboard` was not called, because the gates are registered there.

A flow that is registered later is not checked then. Its deliveries are refused for the first three problems. A limit that cannot be read
is ignored there, the value of the host applies, and EventId 4015 says so once.

### GitHub (`X-Hub-Signature-256`)

```csharp
Inputs = new Dictionary<string, object?>
{
    ["webhookSlug"] = "github-events",
    ["webhookHmacKey"] = "<secret from github.com/.../settings/hooks>",
    ["webhookSignatureScheme"] = "GitHub",
    ["webhookReplayToleranceSeconds"] = 300,
}
```

GitHub signs only the body, so [replay protection](#replay-protection) goes by the body: with 300 seconds, an identical one is refused
with `409` for ten minutes. That includes the *Redeliver* button of GitHub. The `X-GitHub-Delivery` header is not signed and is not used.

### Stripe (`Stripe-Signature`)

Multi-value `t=…,v1=…` header. The verifier parses the timestamp out of
`t=` and tries every `v1=` candidate: while a secret is being rolled, Stripe
sends one signature per secret.

```csharp
Inputs = new Dictionary<string, object?>
{
    ["webhookSlug"] = "stripe-events",
    ["webhookHmacKey"] = "<whsec_… from Stripe dashboard>",
    ["webhookSignatureScheme"] = "Stripe",
    ["webhookReplayToleranceSeconds"] = 300,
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

The answer is the id of the run, not a message for the user of a slash command. For the Events API you also have to
[answer a handshake](#handshakes-dropbox-slack-zoom).

### Shopify (`X-Shopify-Hmac-SHA256`)

Base64 SHA-256 over the raw body, as Shopify sends it for its classic webhooks. Its newer *Events* use another header
([`Shopify-Hmac-Sha256`](https://shopify.dev/docs/apps/build/webhooks/verify-deliveries)), which the scheme does not read.

```csharp
Inputs = new Dictionary<string, object?>
{
    ["webhookSlug"] = "shopify-orders",
    ["webhookHmacKey"] = "<client secret of the app, or the secret shown in the Shopify admin>",
    ["webhookSignatureScheme"] = "Shopify",
}
```

### Twilio (`X-Twilio-Signature`)

SHA-1 base64 over `{absoluteUrl}{sortedFormParams}`. Twilio sends
`application/x-www-form-urlencoded`, not JSON — make sure your reverse
proxy preserves the form body verbatim. Twilio and `GitHubLegacy` sign with HMAC-SHA1,
which is refused (`AlgorithmNotAllowed`) until the host allows it with `sec.AllowLegacySha1()`.

For a JSON body Twilio signs the URL, with the hash of the body in it (`bodySHA256`). The verifier compares that hash with the
body, whatever the body is, and refuses a body that is no form when the URL has no hash. The same applies to a `Custom` scheme
with the strategy `UrlPlusSortedForm`.

Keep the header `X-Twilio-Signature` out of the logs of your proxy: whoever sees the signature of one delivery may be able to
make another request that it fits, because Twilio does not separate the URL from the fields of a form when it signs them.
FlowOrchestrator stores it with the other headers of a delivery; the dashboard shows it to operators and masks it for viewers.

The webhook endpoint accepts form-encoded bodies for every webhook trigger. The
decoded fields are handed to the verifier, and the run's trigger body is a JSON
object with one string per field (a field that repeats becomes an array of its
values), so `@triggerBody()?.Body` and `@triggerBody()?.From` work as they would
for a JSON delivery. A form over the ASP.NET Core form limits (1,024 fields)
is answered `400 Invalid form payload.`; the `MaxBodyBytes` cap applies as for JSON.
Twilio signs a repeated parameter value by value — the verifier sees a repeated
field joined with `,`, so a Twilio request that repeats a parameter does not verify.
The absolute URL the verifier signs is the one the request arrived on. Behind a
proxy that changes the scheme or the host, restore them with ASP.NET Core's
`ForwardedHeadersMiddleware`, so that the URL is the one configured in Twilio
(`sec.UseForwardedHeaders` only finds the address of the caller). The same holds for `Square`.

```csharp
Inputs = new Dictionary<string, object?>
{
    ["webhookSlug"] = "twilio-sms",
    ["webhookHmacKey"] = "<Auth Token from Twilio console>",
    ["webhookSignatureScheme"] = "Twilio",
}
```

### Square, Zoom, Linear, Dropbox, Calendly, Bitbucket, Atlassian, MicrosoftTeams

Same shape — set `webhookSignatureScheme` to the exact enum name
(`"MicrosoftTeams"`, no space). Names are matched case-insensitively but must
otherwise be exact: an unrecognised name is rejected as described above
(`signature_scheme_unknown`). See `PartnerSchemeRegistry` for the exact spec
each one resolves to.

### Handshakes (Dropbox, Slack, Zoom)

These providers call the URL before they send events to it, and expect an answer that the endpoint does not give:

| Provider | Request | Expected answer |
| --- | --- | --- |
| [Dropbox](https://www.dropbox.com/developers/reference/webhooks) | `GET` with the query parameter `challenge` | The value of `challenge` as `text/plain`, within ten seconds |
| [Slack Events API](https://docs.slack.dev/reference/events/url_verification/) | `POST` with `"type": "url_verification"` | The value of `challenge` |
| [Zoom](https://developers.zoom.us/docs/api/webhooks/) | `POST` with `"event": "endpoint.url_validation"`, again every 72 hours | `plainToken`, and its HMAC as `encryptedToken`, within three seconds |

Answer them in the host. For Dropbox an endpoint for `GET` beside the dashboard is enough:

```csharp
app.MapGet("/flows/api/webhook/dropbox-events", (HttpContext http, string challenge) =>
{
    http.Response.Headers.XContentTypeOptions = "nosniff";
    return Results.Text(challenge);
});
```

Slack and Zoom send the handshake as a `POST` to the URL of the events, so the endpoint would take it for a delivery and answer with
the id of a run. Put a middleware in front that answers it, and that passes every other request on with its body unchanged and rewound:
the signature is checked over the raw bytes.

### Microsoft Teams (`Authorization: HMAC …`)

Teams signs the raw body with HMAC-SHA256 and sends the base64 digest in the
`Authorization` header. Paste the **security token Teams shows when you create
the outgoing webhook** into `webhookHmacKey` exactly as shown: it is base64, and
the verifier keys the HMAC with its decoded bytes, as
[Microsoft documents](https://learn.microsoft.com/microsoftteams/platform/webhooks-and-connectors/how-to/add-outgoing-webhook).
A key that is not valid base64 is rejected as `KeyNotConfigured`. The
`Authorization` header is handed to the verifier only — it is still never
captured as a trigger header or written to the delivery log.

Teams expects a message as the answer and shows it in the channel. The endpoint answers with the id of the run instead.

```csharp
Inputs = new Dictionary<string, object?>
{
    ["webhookSlug"] = "teams-bot",
    ["webhookHmacKey"] = "<security token from the Teams outgoing-webhook dialog>",
    ["webhookSignatureScheme"] = "MicrosoftTeams",
}
```

### Standard Webhooks (`webhook-signature`)

[Standard Webhooks](https://www.standardwebhooks.com) is an open signing
scheme. [OpenAI](https://developers.openai.com/api/docs/guides/webhooks), for example, uses it. Per the
[specification](https://github.com/standard-webhooks/standard-webhooks/blob/main/spec/standard-webhooks.md),
each delivery carries `webhook-id`, `webhook-timestamp` (Unix seconds) and
`webhook-signature`, a space-delimited list of `v1,<base64 HMAC-SHA256>`
entries over `{webhook-id}.{webhook-timestamp}.{body}`. Paste the signing
secret into `webhookHmacKey` exactly as the provider shows it — `whsec_…`; the
verifier keys the HMAC with the base64-decoded part after the prefix (a secret
without the prefix works too). A secret that is not valid base64 is rejected as
`KeyNotConfigured`.

The delivery is accepted when **any** `v1` entry matches. Entries of other
versions (`v1a`, the asymmetric `v2a`) and malformed entries are ignored, so a
publisher rolling its secret can send one signature per secret — and a digest
under any label other than `v1` never verifies. A missing `webhook-signature` or
`webhook-id` is `MissingHeader`; a missing `webhook-timestamp` is
`MissingTimestamp`.

```csharp
Inputs = new Dictionary<string, object?>
{
    ["webhookSlug"] = "openai-events",
    ["webhookHmacKey"] = "<whsec_… signing secret from the provider dashboard>",
    ["webhookSignatureScheme"] = "StandardWebhooks",
    ["webhookReplayToleranceSeconds"] = 300,
}
```

The spec asks receivers to check the timestamp against a tolerance and to use
`webhook-id` as an idempotency key. Both come from
[replay protection](#replay-protection), which `webhookReplayToleranceSeconds` turns
on. The skew window applies to the signed `webhook-timestamp`, and the signed
`webhook-id` is the replay key — once a message has been processed, a resend of the
same message id within the window is `409`, also when the publisher signs the retry
with a new timestamp. A first attempt that failed before its run started (a `5xx` from the
trigger, for example) does not count: its key is released, so the publisher's
retry is processed — see [Failed deliveries release their key](#failed-deliveries-release-their-key).

### Svix, Clerk, Resend (`svix-signature`)

[Svix](https://docs.svix.com/receiving/verifying-payloads/how-manual), and providers that deliver through it such as
[Clerk](https://clerk.com/docs/guides/development/webhooks/overview) and
[Resend](https://resend.com/docs/webhooks/verify-webhooks-requests), sign in the same way, but name the headers `svix-id`,
`svix-timestamp` and `svix-signature`. `StandardWebhooks` does not read those and refuses the delivery with `MissingHeader`. Describe
the headers with `Custom`:

```csharp
Inputs = new Dictionary<string, object?>
{
    ["webhookSlug"] = "clerk-events",
    ["webhookHmacKey"] = "<whsec_… signing secret from the provider dashboard>",
    ["webhookHmacKeyEncoding"] = "Base64",
    ["webhookSignatureScheme"] = "Custom",
    ["webhookSignatureHeader"] = "svix-signature",
    ["webhookSignatureEncoding"] = "Base64",
    ["webhookSignatureMultiValueDelimiter"] = " ",
    ["webhookSignatureKeyValueSeparator"] = ",",
    ["webhookSignatureValueKey"] = "v1",
    ["webhookIgnoreMalformedSignatureEntries"] = true,
    ["webhookMessageIdHeader"] = "svix-id",
    ["webhookTimestampHeader"] = "svix-timestamp",
    ["webhookSignedPayloadStrategy"] = "MessageIdTimestampBody",
    ["webhookReplayToleranceSeconds"] = 300,
}
```

With several such triggers, register the scheme once:

```csharp
using FlowOrchestrator.Dashboard.Webhooks.Signature;

builder.Services.AddFlowDashboard(builder.Configuration, opts => opts.UseWebhookSecurity(sec =>
    sec.RegisterScheme("Svix", PartnerSchemeRegistry.TryGet(WebhookSignatureScheme.StandardWebhooks)! with
    {
        HeaderName = "svix-signature",
        TimestampHeaderName = "svix-timestamp",
        MessageIdHeaderName = "svix-id",
    })));
```

A trigger then sets `webhookSignatureScheme = "Svix"` and the key. The name is yours: there is no built-in `Svix`. Customers of Svix can
change the prefix of the headers to `webhook-`; for such a sender use `StandardWebhooks`.

### Lemon Squeezy (`X-Signature`)

[Lemon Squeezy](https://docs.lemonsqueezy.com/help/webhooks/signing-requests) sends the hex HMAC-SHA256 of the raw body in `X-Signature`,
without a prefix. `Generic` reads the same header but expects `sha256=` in front, so use `Custom`; its defaults fit:

```csharp
Inputs = new Dictionary<string, object?>
{
    ["webhookSlug"] = "lemonsqueezy-events",
    ["webhookHmacKey"] = "<signing secret of the webhook>",
    ["webhookSignatureScheme"] = "Custom",
    ["webhookSignatureHeader"] = "X-Signature",
    ["webhookReplayToleranceSeconds"] = 300,
}
```

### Mailgun (body-resident signature)

Mailgun puts the signature triple (`timestamp`, `token`, `signature`) inside
the JSON body, not headers. The verifier extracts them and HMACs
`{timestamp}{token}`. The key is the
[HTTP webhook signing key](https://documentation.mailgun.com/docs/mailgun/user-manual/webhooks/securing-webhooks)
of the account (*Settings → API Security*), not an API key.

The signature does not cover the event itself. So turn on [replay protection](#replay-protection), which accepts each token once.
Mailgun warns of late deliveries and asks not to be too strict with the timestamp.

```csharp
Inputs = new Dictionary<string, object?>
{
    ["webhookSlug"] = "mailgun-events",
    ["webhookHmacKey"] = "<HTTP webhook signing key>",
    ["webhookSignatureScheme"] = "Mailgun",
    ["webhookReplayToleranceSeconds"] = 3600,
}
```

The requests of Mailgun *Routes* are forms with these values at the top level. The scheme does not read them.

### Custom (full manifest control)

Use this only if your publisher isn't in the built-in list. The full field set lives in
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
emit EventId 4010 so you can monitor when it's safe to retire the old value.

```csharp
Inputs["webhookHmacKey"] = "new-secret-2026-Q2";
Inputs["webhookHmacKeyPrevious"] = "old-secret-2026-Q1";
```

The v1.24 names `webhookSecret` / `webhookSecretPrevious` are legacy
aliases for the same rotation pair — see
[Migrating from v1.24](#migrating-from-v124). A shared key in `X-Webhook-Key` has
no such overlap: only the current `webhookSecret` is accepted there.

## Replay protection

> Refuses in `Enforce` only. In `Audit` an objection is recorded and the delivery [goes on](#what-audit-does); in `Off` nothing below happens.

`webhookReplayToleranceSeconds` turns it on for a trigger, and `UseReplayProtection(toleranceSeconds: 300)` for all webhook triggers of
the host. A trigger can set another value, or `0` for none. The default is `0`: no replay protection, whatever else is configured.

Two complementary defences:

- **Skew window.** A request whose timestamp drifts more than the configured
  number of seconds from the server's clock is refused (`skew_exceeded`).
- **Nonce ledger.** Every request that passes this gate registers a
  `(flowId, triggerKey, nonce)` row in `IWebhookReplayStore`; a duplicate
  is a replay and gets `409 Conflict` (`nonce_seen`). A nonce longer
  than 256 characters is registered as `sha256:` + its hex digest
  (`WebhookReplayNonceStorage`), so it still dedupes on every backend.

Which timestamp and which nonce count depends on the signature. Once a scheme
has verified the request, only signed material counts, because a replayer
chooses every unsigned header:

- **Signed timestamp** (Stripe, Slack, Zoom, Calendly, Mailgun, StandardWebhooks):
  the skew window applies to the signed timestamp. The replay key is
  `SHA-256(timestamp || body)`, or the signed token (Mailgun `token`, Standard Webhooks
  `webhook-id`). Unsigned timestamp / nonce headers are ignored.
- **Body-only signature** (GitHub, Shopify, Linear, Dropbox, Bitbucket,
  Atlassian, Teams, …): no timestamp header is required — these publishers send
  none — and any unsigned one is ignored. The replay key is `SHA-256(body)`, held
  for `2 × webhookReplayToleranceSeconds` from the server clock: a byte-identical
  delivery inside that window is rejected `409`, and after it no replay protection
  is possible without a signed timestamp. Note that a publisher's own "redeliver"
  of the same payload inside the window is rejected too.
- **No signature**: a timestamp header with Unix seconds is required (`409`,
  `missing_timestamp` or `invalid_timestamp` otherwise): the one that
  `webhookTimestampHeader` names, or `X-Webhook-Timestamp`. The value of the
  `webhookNonceHeader`, when configured and sent, is the key, otherwise
  `SHA-256(timestamp || body)`. This is the only case in which `webhookNonceHeader`
  is read. `UseReplayProtection` can name both headers for the whole host. All this
  stops repeated deliveries; it does not stop somebody who has captured the shared
  key and writes headers of their own.

The `WebhookReplayJanitor` background service purges expired entries
every minute. For multi-replica deployments use the SQL Server or
PostgreSQL backend (see [Storage](storage.md#webhook-hardening-backends-v125))
— the in-memory store is single-process and would let a replay through
on a second replica.

### Failed deliveries release their key

The replay key is recorded when the request passes the gate, before the run is
started. If the request then fails without starting a run — the
`X-Webhook-Key` check refuses it (`401`), the trigger throws (`5xx`), or the client
disconnects before the run is written — the endpoint releases the key again
(EventId 4014), so the publisher's retry is processed instead of being answered
`409`.

The release cannot open a replay window:

- Each registration carries a random owner token (`registrationId`) that never
  leaves the process; the store removes the entry only when the token matches. A
  replayer's own registration fails (the entry already exists), so it never holds
  the token of the entry that blocks it.
- It runs only on failure. A delivery whose trigger returned — run started,
  `Idempotency-Key` duplicate, or a flow that was disabled in this very moment
  (`202`; normally a disabled flow is refused with `403` before the gates) — keeps its key.
- It does not run once the engine has dispatched or skipped an entry step
  (`ITriggerContext.EntryStepsStarted`): that run is alive and recovery finishes
  it, so a retry would start a second one.
- It runs with `CancellationToken.None` and is best effort: if the store cannot
  be reached the original failure is still returned, EventId 4013 is logged, and
  the key expires as it always did.

Entries are owner-tagged in a nullable `RegistrationId` / `registration_id`
column that the SQL Server and PostgreSQL migrators add on startup; rows written
before the upgrade have no owner and simply expire.

## Rate limiting

> Refuses in `Enforce` only. In `Audit` an objection is recorded and the delivery [goes on](#what-audit-does); in `Off` nothing below happens.

Token-bucket limiter, keyed
per webhook trigger (`flowId|triggerKey`) or per `flowId|triggerKey|clientIp`
when `webhookRateLimitPerIp = true`. Two webhook triggers of one flow have
independent budgets, each sized by its own `webhookRateLimit*` inputs.

```csharp
Inputs["webhookRateLimitPermitsPerSecond"] = 10;
Inputs["webhookRateLimitBurstSize"] = 20;
Inputs["webhookRateLimitPerIp"] = true;
```

- **The rate** may be a fraction: `0.1` is one delivery in ten seconds, `1.5` are three in two seconds. `0` or less turns the limit off for the trigger.
- **The burst** is the size of the bucket: how many may come at once. Its default is the rate, rounded up. It does not change the rate.
- **A trigger with a rate has a limit of its own**, and takes nothing from the one of the host (`UseRateLimit`). A burst or
  `webhookRateLimitPerIp` without a rate changes these two in the limit of the host.
- **Every replica counts for itself.** The buckets are in the memory of the process: behind a load balancer, N replicas let up to N times
  the rate through. For a limit across all of them, use the gateway in front.
- **Requests are counted before their signature is checked.** With `webhookRateLimitPerIp = true`, those of a stranger do not use up the
  budget of your publisher. Behind a proxy, set [the number of proxies](#reverse-proxy--x-forwarded-for) first; otherwise all callers
  share one address.

429 responses emit EventId 4003; the retry-after hint is
not sent as a `Retry-After` header — it is exposed on the
`flow.webhook.rate_limit.retry_after_ms` span tag.

## IP allow / deny list

> Refuses in `Enforce` only. In `Audit` an objection is recorded and the delivery [goes on](#what-audit-does); in `Off` nothing below happens.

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

**Deny wins** when both are set: a request must match the allow
list AND not match the deny list to pass. If only the allow list is set the
request must match it; if only the deny list is set every non-matching IP
passes. The answer is `403`, with the reason `allowlist_miss` or `denylist_hit`.

**A list that cannot be read is an error, not "no list".** `MapFlowDashboard` throws for an entry that is none of the forms
above (an IPv4 address needs all four parts), for an unknown preset, and for an allow list that is set but empty. On a host that has not seen the flow at startup
its deliveries are refused with `403` / `ip_rules_invalid` (`Audit` records them).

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
| `github` | GitHub webhook ranges (`hooks` of api.github.com/meta) |
| `stripe` | Stripe webhook source IPs |
| `shopify` | Shopify webhook addresses (egress-ips.shopify.com) |
| `atlassian` | Jira and Confluence Cloud (ip-ranges.atlassian.com) |
| `bitbucket` | Bitbucket Cloud (ip-ranges.atlassian.com) |
| `twilio`, `square`, `slack`, `mailgun`, `zoom` | Do not rely on these — see the caveat below |
| `local` / `localhost` / `private` | Loopback, the private ranges of RFC 1918, and the unique-local and link-local ranges of IPv6 — for dev environments |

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

> **Caveat.** A preset is a snapshot of the list of the publisher, taken on 2026-12-29, and it drifts: a genuine delivery from an address
> that is not in it is refused with `403`. Compare it with the current list before you use it
> ([GitHub](https://api.github.com/meta), [Stripe](https://docs.stripe.com/ips), [Shopify](https://egress-ips.shopify.com/),
> [Atlassian](https://ip-ranges.atlassian.com/)), try it in `Audit`, and add what is missing with `webhookIpAllowList`.
>
> `twilio`, `square`, `slack`, `mailgun` and `zoom` were not compared with a list of the publisher. Twilio
> [has no fixed range of addresses](https://www.twilio.com/docs/usage/webhooks/webhooks-security), and some of these ranges belong to a
> cloud provider, so strangers can call from them too.
>
> An address list does not replace the signature.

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
- If the header has fewer than N entries, or the entry is not an address, the socket address is used.

Set it to exactly the number of proxies you operate. One too many lets a
caller choose its own address (allow-list bypass, rate-limit evasion); one too
few reports a proxy's address for every caller.

## Body size cap

`WebhookSecurityOptions.MaxBodyBytes` (default 1 MiB) is enforced
before JSON parsing and before the gates run, so the cap applies in every enforcement
mode. Oversized requests return `413 Payload Too Large`. They are logged with EventId 4004 and
counted in `webhook_rejected_total` with the reason `payload_too_large`.

## Delivery log + dashboard surface

Every delivery that reaches the gates is written to `IWebhookRejectionStore`,
accepted or refused. It is a log: nothing is delivered again from it.

| Delivery | Row | Log event | Reason in `webhook_rejected_total` |
| --- | --- | --- | --- |
| Accepted | yes | 4007, once the run has started | — |
| Refused by a gate or by the shared key; recorded in `Audit` | yes | 4001–4003, 4005, 4006, 4012, 4015 | the reason of the row |
| Disabled flow (`403`) | no | 4016, once a minute at the most | `flow_disabled` |
| Body over the cap (`413`) | no | 4004, once a minute at the most | `payload_too_large` |
| Body that is neither JSON nor a form (`400`) | no | — | — |
| Unknown id or slug (`404`) | no | — | — |

The row of an accepted delivery is written before the run is started, and says what the gates decided. If the run cannot be started,
the caller gets `5xx` and the row stays "accepted".

A row holds the time, the caller's address, the size, the status and reason, and the request headers without credentials such as
`Authorization`, `Cookie` and `X-Webhook-Key`. For a refused delivery it also holds the first 4,096 bytes of the body.

By default the log is in memory: the last 1,000 deliveries of this process. With
[SQL Server or PostgreSQL](storage.md#webhook-hardening-backends-v125) all replicas share it, and **the rows are kept until you delete
them**. Every refused request adds one, also one over the rate limit, so delete old rows regularly.

The dashboard exposes:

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

`result` is `accepted`, `rejected` or, in `Off`, `off`. `scheme` is the name of the header that carries the signature, such as
`X-Hub-Signature-256`, and not the name of the scheme. It is empty for Mailgun, and `(none)` without a signature scheme, for a verifier of
your own, in `Off`, and for a request that was refused before its signature was looked at, or by the shared key.

EventIds 4000–4099 are reserved for webhooks; 4000–4017 are allocated today. Nothing logs 4000 and 4009: they are
reserved. Full list in [Observability — EventIds](observability.md#logger-scopes-and-eventids).

The existing `flow.webhook.receive` activity gains tags
`flow.webhook.scheme`, `flow.webhook.client_ip`,
`flow.webhook.replay_skew_ms`, `flow.webhook.rate_limit.retry_after_ms`,
`flow.webhook.result`, and `flow.webhook.reject_reason`. Here
`flow.webhook.scheme` is the name of the header too, or the name of your own verifier.

## Custom scheme reference

When `webhookSignatureScheme = "Custom"` the verifier composes its
behaviour from the manifest fields below instead of looking up a
built-in spec in `PartnerSchemeRegistry`. Pick a built-in scheme first.

A value that is not in the list of an algorithm, encoding or strategy counts as the default. Then every
signature fails with `DigestMismatch`, so check the spelling when you see that.

### Signature fields

| Field                                  | Meaning                                                                                                |
| -------------------------------------- | ------------------------------------------------------------------------------------------------------ |
| `webhookSignatureHeader`               | Header carrying the digest (e.g. `X-MyApp-Signature`).                                                 |
| `webhookSignatureAlgorithm`            | `sha1`, `sha256` (default), `sha384`, `sha512`. SHA-1 also requires `AllowLegacySha1`.                 |
| `webhookSignatureEncoding`             | `hexLower` (default), `hexUpper`, `base64`, `base64Url`.                                               |
| `webhookSignaturePrefix`               | Prefix that the header value has to start with; stripped before decoding (e.g. `sha256=`). Not used together with a multi-value delimiter. |
| `webhookSignatureMultiValueDelimiter`  | Multi-value separator (Stripe `,`, etc.); enables key=value parsing.                                   |
| `webhookSignatureKeyValueSeparator`    | Key/value separator inside each segment; defaults to `=`.                                              |
| `webhookSignatureValueKey`             | Segment key whose value is the signature (Stripe `v1`).                                                |
| `webhookHeaderValuePrefix`             | Prefix on the whole header line, stripped before parsing (Microsoft Teams `HMAC `).                    |
| `webhookAcceptedVersions`              | Allowlist of segment keys (`new[] { "v0", "v1" }`); other segments ignored. Every segment that is left is tried, and one match is enough. |
| `webhookSignedPayloadStrategy`         | `RawBody` (default), `TimestampDotBody`, `ColonDelimited`, `UrlPlusSortedForm`, `UrlPlusBody`, `TimestampPlusToken`, `MessageIdTimestampBody`, `Custom`. |
| `webhookHmacKeyEncoding`               | `Utf8` (default) keys the HMAC with the key string's UTF-8 bytes; `Base64` with its decoded bytes (an optional `whsec_` prefix is stripped first). |
| `webhookMessageIdHeader`               | Header carrying the message id signed by `MessageIdTimestampBody` (Standard Webhooks `webhook-id`); it becomes the replay key. |
| `webhookIgnoreMalformedSignatureEntries` | When `true`, a multi-value entry without the key/value separator is skipped instead of failing the header as `MalformedHeader`. |
| `webhookSignedPayloadDelimiter`        | Delimiter between the parts for delimited strategies. Default `.`; for `ColonDelimited` it is `:`.      |
| `webhookSignedPayloadVersion`          | Version literal injected for `ColonDelimited` (e.g. Slack `v0`); required there.                       |
| `webhookCustomStrategyName`            | Name of a strategy registered through `AddCustomSignatureStrategy(...)`; required when strategy = `Custom`. |

### Timestamp fields

| Field                       | Meaning                                                                                                       |
| --------------------------- | ------------------------------------------------------------------------------------------------------------- |
| `webhookTimestampHeader`    | Header that carries the publisher timestamp when it is not embedded in the signature header. It is read whenever it is named. Replay protection also uses it for unsigned requests. |
| `webhookTimestampValueKey`  | Multi-value key whose value is the timestamp (Stripe `t`).                                                    |
| `webhookRequireTimestamp`   | When `true`, a request without a timestamp is refused (`MissingTimestamp`). A strategy that signs the timestamp refuses it anyway. |

### Replay fields

These and the rate-limit fields can be numbers or texts, as `appsettings.json` gives them. A value that cannot be read, such as `"5m"` or
a `TimeSpan`, stops the host from starting, except in `Off`. With `null` or a blank text they count as not set, and the value of the host applies.

| Field                              | Meaning                                                                                                       |
| ---------------------------------- | ------------------------------------------------------------------------------------------------------------- |
| `webhookReplayToleranceSeconds`    | Maximum allowed clock skew: a whole number of seconds, `0 … 2147483647`. `0` (default) disables replay protection. |
| `webhookNonceHeader`               | Header used for the nonce ledger of unsigned requests (e.g. `X-Request-Id`); falls back to SHA-256 of `timestamp \|\| body`. No effect once a signature was verified. |

### Rate-limit fields

| Field                                  | Meaning                                                                |
| -------------------------------------- | ---------------------------------------------------------------------- |
| `webhookRateLimitPermitsPerSecond`     | Deliveries per second. Fractions are allowed; `0` or less turns the limit off. |
| `webhookRateLimitBurstSize`            | Size of the bucket: a whole number from `1`. Default: the rate, rounded up. Without a rate on the trigger it changes the burst of the host's limit. |
| `webhookRateLimitPerIp`                | `true` or `false`. When `true`, the bucket key is `flowId\|triggerKey\|clientIp` instead of `flowId\|triggerKey`. Without a rate on the trigger it applies to the host's limit. |

### IP allow / deny fields

| Field                              | Meaning                                                                                                       |
| ---------------------------------- | ------------------------------------------------------------------------------------------------------------- |
| `webhookIpAllowList`               | Explicit list of CIDRs / ranges / wildcards / single addresses.                                               |
| `webhookIpDenyList`                | Same shape as the allow list; deny wins when both are set.                                                    |
| `webhookIpAllowListPreset`         | Single curated preset (`github`, `stripe`, …) drawn from `KnownPublisherCidrs`.                               |
| `webhookIpAllowListPresets`        | Plural form; comma-string or array. Merges with the singular form and the explicit list.                      |

For exotic byte compositions, register a custom strategy in DI and
reference it from `webhookCustomStrategyName`:

```csharp
opts.UseWebhookSecurity(sec => sec.AddCustomSignatureStrategy("myapp-canonical", ctx =>
{
    // The exact bytes that the publisher signed. Here: a date header, a line break, the body.
    var date = Encoding.UTF8.GetBytes(ctx.Headers.GetValueOrDefault("X-MyApp-Date") + "\n");
    return [.. date, .. ctx.Body.Span];
}));
```

```csharp
Inputs["webhookSignedPayloadStrategy"] = "Custom";
Inputs["webhookCustomStrategyName"] = "myapp-canonical";   // spelled as it was registered
```

## Register a named scheme without writing a verifier

When the wire format fits the built-in HMAC verifier but the publisher isn't in
`PartnerSchemeRegistry`, register a named spec once at startup instead of
repeating the `Custom` field set on every flow:

```csharp
using FlowOrchestrator.Dashboard.Webhooks.Signature;

builder.Services.AddFlowDashboard(builder.Configuration, opts => opts.UseWebhookSecurity(sec =>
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
using FlowOrchestrator.Dashboard.Webhooks.Signature;

public sealed class AcmeCorpVerifier(AcmePublicKeys keys) : IWebhookSignatureVerifier
{
    public WebhookSignatureResult Verify(WebhookSignatureContext context)
    {
        if (!context.Headers.TryGetValue("X-Acme-Signature", out var signature))
            return WebhookSignatureResult.Failure(WebhookSignatureFailureReason.MissingHeader);

        // AcmePublicKeys is your code: a public key, a KMS, …
        return keys.Verify(context.Body.Span, signature)
            ? WebhookSignatureResult.Success
            : WebhookSignatureResult.Failure(WebhookSignatureFailureReason.DigestMismatch);
    }
}

builder.Services.AddWebhookSignatureVerifier<AcmeCorpVerifier>("AcmeCorp");
```

```csharp
Inputs["webhookSignatureScheme"] = "AcmeCorp";
```

The verifier is resolved from the container for each delivery, in a scope of its own. If the signature covers a timestamp or a
delivery id, return them in `AuthenticatedTimestamp` and `AuthenticatedNonce` of the result, and
[replay protection](#replay-protection) uses them. Otherwise it goes by the body.

The pipeline resolves in this order: DI-registered verifier
(`AddWebhookSignatureVerifier<T>`) → operator-registered spec (`RegisterScheme`)
→ built-in `WebhookSignatureScheme` enum match → `Custom` manifest shape. Scheme
names are case-insensitive; DI names can never shadow a built-in because
collisions with a built-in scheme name (or the literal `"Custom"`) throw
`ArgumentException` at registration time.

## Recommended rollout

1. Ship `EnforcementMode = Audit` with `webhookSignatureScheme` and
   `webhookHmacKey` on every webhook trigger whose sender signs its requests.
   Verify legitimate traffic in the dashboard "Webhooks" tab; expect no
   rejections in the histogram.
2. Add `webhookReplayToleranceSeconds = 300` and an IP allow list.
   Watch for skew-related rejections — clock-drifted publishers will
   surface here.
3. Add rate limit values that match your normal traffic envelope plus a
   reasonable burst. They count per replica.
4. For multi-replica deployments, register Sql or Postgres backends
   (`AddSqlServerWebhookHardening` / `AddPostgreSqlWebhookHardening`) —
   otherwise replay protection is per-replica only.
5. After each correction, look again: [`Audit` records only the first
   objection](#what-audit-does) to a delivery.
6. Flip to `EnforcementMode = Enforce` once genuine deliveries pass without
   an objection.
