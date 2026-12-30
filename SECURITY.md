# Security Policy

The FlowOrchestrator maintainers take security seriously. This document explains how to report a vulnerability and what you can expect in return.

---

## Supported versions

We provide security fixes for the **latest minor release** of each supported line. The full policy is in
[Support and Release Policy](docs/articles/support-policy.md).

| Version    | Runtimes              | Status       | Security fixes |
| ---------- | --------------------- | ------------ | -------------- |
| `2.x`      | .NET 10, .NET 11      | Current      | ✅ Yes         |
| `1.34.x`   | .NET 8, .NET 9, .NET 10 | Maintenance, until 2027-05-28 (six months after 2.0.0) | ✅ Security and critical fixes |
| `< 1.34`   | —                     | End of life  | ❌ No          |

If you depend on a version no longer supported, the recommended action is to upgrade to the latest minor of a supported line. Patch and minor releases do not break code that compiles against them. A minor can change behaviour; the changelog marks that with *Read this before you upgrade*. See the [support policy](docs/articles/support-policy.md).

---

## Reporting a vulnerability

**Please do not open a public GitHub issue for security problems.**

Use one of the following private channels:

1. **GitHub Private Vulnerability Reporting** *(preferred)*
   Open an advisory at <https://github.com/hoangsnowy/FlowOrchestrator/security/advisories/new>.
   GitHub notifies the maintainers privately and gives us a coordinated workspace to triage, draft a fix, and request a CVE.

2. **Email**
   If you cannot use the GitHub UI, email **nguyenminhhoang.dit12@gmail.com** with the subject line `[SECURITY] FlowOrchestrator — <short description>`.

Encrypted communication is available on request — reply to the acknowledgement email and we will exchange a public key.

### What to include

To help us triage quickly, please provide:

- A clear description of the issue and the impact (data exposure, RCE, auth bypass, DoS, etc.).
- The affected version(s) and the platform / runtime where you reproduced it.
- A minimal reproduction — code snippet, manifest, HTTP request, or failing test.
- Any proof-of-concept or exploit script (kept private; we will never publish without your consent).
- Whether you intend to disclose publicly, and your preferred timeline.

You do **not** need a finished PoC to report — early heads-up on a suspected issue is welcome.

---

## What to expect from us

| Stage                    | Target time          |
| ------------------------ | -------------------- |
| Initial acknowledgement  | within **3 business days** |
| Triage + severity rating | within **7 calendar days** |
| Fix or mitigation plan   | within **30 calendar days** for high/critical |
| Coordinated disclosure   | mutually agreed; default **90 days** from report |

We follow a **coordinated disclosure** model. Once a fix is ready we will:

1. Release it in the latest minor of every supported line.
2. Publish a GitHub Security Advisory with credit to you (unless you prefer to remain anonymous).
3. Request a CVE via GitHub's CNA.
4. Note the fix in [`CHANGELOG.md`](CHANGELOG.md) under a `### Security` heading, referencing the CVE.

If we do not respond within the window above, please escalate by replying to your original report — the inbox is monitored personally.

---

## Scope

### In scope

- Anything in `src/` that ships in a published NuGet package (`FlowOrchestrator.Core`, `FlowOrchestrator.Hangfire`, `FlowOrchestrator.InMemory`, `FlowOrchestrator.SqlServer`, `FlowOrchestrator.PostgreSQL`, `FlowOrchestrator.ServiceBus`, `FlowOrchestrator.Dashboard`, `FlowOrchestrator.OpenTelemetry`, `FlowOrchestrator.Testing`).
- The dashboard's HTTP surface (`/flows`, `/flows/api/*`, webhook endpoints) — auth bypass, IDOR, SSRF, injection, header smuggling, etc.
- Persistence layer SQL — injection, race-condition double-execution, claim-guard bypass, dispatch-ledger corruption.
- Expression resolver (`@triggerBody()`, `@triggerHeaders()`) — sandbox escape, code execution, information disclosure.
- Trigger paths — webhook secret validation, idempotency-key replay, cron parser.

### Out of scope

- The sample apps under `samples/` — they exist to demonstrate usage and intentionally use weak local credentials. Vulnerabilities there are acceptable unless they leak into a published library API.
- Integration test fixtures (`tests/integration/**`) — likewise intentionally permissive.
- Findings that require physical access to the host or a compromised process credential.
- Denial of service via resource exhaustion when the operator has not enabled the webhook rate limiter (`WebhookSecurityOptions.RateLimit`, or the per-trigger `webhookRateLimitPermitsPerSecond` / `webhookRateLimitBurstSize` / `webhookRateLimitPerIp` inputs) and has not set a run timeout (`FlowRunControlOptions.DefaultRunTimeout`) — this is a configuration concern.
- Vulnerabilities in transitive dependencies that already have a published advisory and a fix the operator can apply by version-pinning. Please report these to the upstream project; we will follow up with a release that bumps the floor version.

---

## Hardening checklist for operators

These are **deployment** concerns, not library bugs, but they materially affect your production posture:

- Put the dashboard behind your existing auth proxy (OIDC, mTLS, internal-only ingress). The built-in Basic Auth is a defence-in-depth control, not a primary perimeter.
- Protect every webhook trigger, in one of two ways: a strong `webhookHmacKey` **together with** the `webhookSignatureScheme` of the sender, or a `webhookSecret` that the caller sends in the `X-Webhook-Key` header. An HMAC key without a scheme stops the host from starting. Supply the key from configuration or a secret store — do not commit it to source. The host stores the manifest, with these keys in it, as plain text in `FlowDefinitions`, and operators see it on the flow page: protect the database and its backups like the secret store. See [Webhook hardening](docs/articles/webhook-hardening.md).
- Keep `WebhookSecurityOptions.EnforcementMode` at `Enforce`, which is the default. In `Audit` a delivery with a wrong signature is recorded and still starts a run, unless a `webhookSecret` is asked for as well.
- Rotate a signing key without downtime by moving the outgoing key to `webhookHmacKeyPrevious` before replacing `webhookHmacKey`; both are accepted during the overlap. A shared key in `X-Webhook-Key` has no overlap.
- Do not set `webhookHmacKey` and `webhookSecret` on the same trigger. `webhookSecret` is also the v1.24 name of the signing key and still works as such, but `webhookHmacKey` wins. On a trigger with a scheme, EventId 4011 (Warning) says so once per flow, when the first delivery arrives and not at startup.
- Use the SQL Server / PostgreSQL persistence with **least-privilege** credentials. A host needs `SELECT/INSERT/UPDATE/DELETE` on the tables of FlowOrchestrator: `Flow*`, `WebhookReplayNonces` and `WebhookRejections` on SQL Server; `flow_*`, `webhook_replay_nonces` and `webhook_rejections` on PostgreSQL, and there also `USAGE` on the sequence `webhook_rejections_id_seq`. The migrator checks the schema on **every** startup, not just the first, and needs the right to create and alter tables and indexes only when something is missing. So another account can own the schema: [Owning DDL changes](docs/articles/production-checklist.md#owning-ddl-changes) has the steps.
- Enable TLS on every database connection string and Service Bus namespace.
- Pin the Hangfire dashboard behind separate auth — `app.UseHangfireDashboard("/hangfire", new DashboardOptions { Authorization = ... })`.
- Subscribe to this repo's **Security advisories** via the *Watch → Custom → Security alerts* dropdown so you get notified the moment a CVE is published.

---

## Hall of fame

We credit every reporter who follows this process responsibly. To be added to the in-repo acknowledgements list, simply ask in your report or in the advisory thread.

Thank you for helping keep FlowOrchestrator and its users safe.
