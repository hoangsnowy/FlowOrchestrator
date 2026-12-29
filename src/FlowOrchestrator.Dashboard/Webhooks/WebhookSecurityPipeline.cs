using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.Dashboard.Webhooks.Logging;
using FlowOrchestrator.Dashboard.Webhooks.Network;
using FlowOrchestrator.Dashboard.Webhooks.RateLimit;
using FlowOrchestrator.Dashboard.Webhooks.Replay;
using FlowOrchestrator.Dashboard.Webhooks.Signature;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Dashboard.Webhooks;

/// <summary>
/// Coordinates the webhook hardening gate chain for a single inbound request.
/// v1.25.0 covers HMAC signature verification + replay protection; later
/// phases plug rate-limit, IP-allowlist, and DLQ persistence into the same
/// pipeline.
/// </summary>
internal sealed class WebhookSecurityPipeline
{
    private readonly IWebhookSignatureVerifier _verifier;
    private readonly ReplayProtectionGate? _replayGate;
    private readonly IWebhookRateLimiter? _rateLimiter;
    private readonly IWebhookRejectionStore? _rejectionStore;
    private readonly FlowOrchestratorTelemetry? _telemetry;
    private readonly TimeProvider _clock;
    private readonly WebhookSecurityOptions _options;
    private readonly ILogger<WebhookSecurityPipeline>? _logger;

    /// <summary>
    /// Per-flow latch tracking flows that have already emitted EventId 4011
    /// (both <c>webhookHmacKey</c> and <c>webhookSecret</c> set on the same trigger).
    /// One warning per flow keeps logs quiet under high traffic while still
    /// alerting operators about the misconfiguration.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, byte> _warnedConflictFlows = new();

    /// <summary>The problems that EventId 4015 was logged for. Bounded by the triggers of the host.</summary>
    private readonly ConcurrentDictionary<(Guid FlowId, string TriggerKey, string Problem), byte> _reportedProblems = new();

    private readonly Signature.WebhookCustomVerifierRegistry? _customRegistry;
    private readonly IServiceScopeFactory? _scopeFactory;

    /// <summary>Constructs the pipeline with required dependencies.</summary>
    /// <param name="verifier">Signature verifier (typically <see cref="HmacSignatureVerifier"/>).</param>
    /// <param name="options">Operator-supplied webhook security options.</param>
    /// <param name="replayGate">Optional replay-protection gate. <see langword="null"/> when not configured.</param>
    /// <param name="rateLimiter">Optional rate limiter; <see langword="null"/> falls back to "no rate-limit".</param>
    /// <param name="rejectionStore">Optional DLQ + recent-deliveries store.</param>
    /// <param name="telemetry">Optional metrics emitter; counters/histograms are no-ops when null.</param>
    /// <param name="clock">Time provider used for receive timestamps.</param>
    /// <param name="logger">Optional logger for structured event emission.</param>
    /// <param name="customRegistry">
    /// Optional sidecar registry of DI-registered custom-verifier scheme names.
    /// When set together with <paramref name="scopeFactory"/>, the pipeline dispatches
    /// matching scheme names to the keyed <see cref="IWebhookSignatureVerifier"/> service.
    /// </param>
    /// <param name="scopeFactory">
    /// Optional <see cref="IServiceScopeFactory"/> used to resolve scoped custom verifiers.
    /// </param>
    public WebhookSecurityPipeline(
        IWebhookSignatureVerifier verifier,
        WebhookSecurityOptions options,
        ReplayProtectionGate? replayGate = null,
        IWebhookRateLimiter? rateLimiter = null,
        IWebhookRejectionStore? rejectionStore = null,
        FlowOrchestratorTelemetry? telemetry = null,
        TimeProvider? clock = null,
        ILogger<WebhookSecurityPipeline>? logger = null,
        Signature.WebhookCustomVerifierRegistry? customRegistry = null,
        IServiceScopeFactory? scopeFactory = null)
    {
        _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _replayGate = replayGate;
        _rateLimiter = rateLimiter;
        _rejectionStore = rejectionStore;
        _telemetry = telemetry;
        _clock = clock ?? TimeProvider.System;
        _logger = logger;
        _customRegistry = customRegistry;
        _scopeFactory = scopeFactory;
    }

    /// <summary>Outcome chip emitted by the pipeline.</summary>
    public enum Decision
    {
        /// <summary>Continue with normal trigger dispatch.</summary>
        Accept,

        /// <summary>Reject with the given status code (Enforce mode).</summary>
        Reject,

        /// <summary>Audit mode — log + accept but mark the trace.</summary>
        AuditFail,
    }

    /// <summary>Verdict including the HTTP status code and a precise reason chip.</summary>
    public readonly record struct PipelineResult(Decision Decision, int StatusCode, string Reason, bool UsedRotationKey)
    {
        /// <summary>
        /// <see langword="true"/> when a signature scheme configured on the trigger verified this request
        /// (built-in or DI-registered custom verifier). The endpoint skips the legacy <c>X-Webhook-Key</c>
        /// shared-secret check in that case: the signature already authenticated the sender, and a
        /// <c>webhookSecret</c> used as the HMAC key is never sent back as a header by the publisher.
        /// </summary>
        public bool SignatureVerified { get; init; }

        /// <summary>
        /// The replay-protection entry this request recorded, or <see langword="null"/> when replay protection
        /// did not register one. A caller whose request then fails before the run is started passes the result
        /// to <see cref="ReleaseReplayRegistrationAsync"/>, so the publisher's retry is not answered as a replay.
        /// </summary>
        public WebhookReplayRegistration? ReplayRegistration { get; init; }
    }

    /// <summary>
    /// Compensates a delivery that passed the gate chain and then failed before its run was started (a refused
    /// legacy key, a trigger that threw, a client disconnect before the trigger write): releases the replay entry
    /// the request recorded, so the publisher's retry is processed instead of rejected with <c>409</c>.
    /// </summary>
    /// <param name="flowId">Flow the delivery targeted (logging).</param>
    /// <param name="triggerKey">Trigger the delivery targeted (logging).</param>
    /// <param name="registration">The <see cref="PipelineResult.ReplayRegistration"/> of the failed request.</param>
    /// <remarks>
    /// Runs with <see cref="CancellationToken.None"/>: it executes on a failure path that may have been caused by
    /// the caller disconnecting, and the release must still happen. Best effort — a store failure is logged
    /// (EventId 4013) and never masks the original failure; the entry then simply expires as before.
    /// Only the owner token in <paramref name="registration"/> can release the entry, so this cannot open a
    /// replay window for anybody else.
    /// </remarks>
    internal async ValueTask ReleaseReplayRegistrationAsync(Guid flowId, string triggerKey, WebhookReplayRegistration registration)
    {
        if (_replayGate is null)
            return;
        try
        {
            var released = await _replayGate.ReleaseAsync(registration, CancellationToken.None).ConfigureAwait(false);
            if (released && _logger is not null)
                WebhookLog.ReplayKeyReleased(_logger, flowId, triggerKey);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger is not null) WebhookLog.ReplayKeyReleaseFailed(_logger, ex, flowId, triggerKey);
        }
    }

    /// <summary>Logs, once per problem, that a trigger is not protected as it says (EventId 4015).</summary>
    /// <param name="flowId">The flow.</param>
    /// <param name="triggerKey">The trigger.</param>
    /// <param name="problem">What is wrong, as the end of a sentence that starts with the trigger.</param>
    /// <param name="consequence">What becomes of its deliveries.</param>
    /// <remarks>Once, because anybody can send deliveries. Each of them has its row in the delivery log.</remarks>
    internal void ReportMisconfigured(Guid flowId, string triggerKey, string problem, string consequence = "Its deliveries are refused; in Audit mode, those with an unchecked HMAC key or an unreadable IP list are only recorded")
    {
        if (_logger is not null && _reportedProblems.TryAdd((flowId, triggerKey, problem), 0))
            WebhookLog.TriggerMisconfigured(_logger, flowId, triggerKey, problem, consequence);
    }

    // Bounded: registered flows, times the two reasons.
    private readonly ConcurrentDictionary<(Guid FlowId, string Reason), long> _turnedAwayLoggedAt = new();

    /// <summary>Counts and logs a delivery that the endpoint turns away before the gates: it has no signature that was looked at, and gets no row in the delivery log.</summary>
    /// <param name="flowId">The flow.</param>
    /// <param name="triggerKey">The trigger.</param>
    /// <param name="reason">The reason for the <c>webhook_rejected_total</c> metric.</param>
    /// <param name="log">Writes the log event.</param>
    internal void CountTurnedAway(Guid flowId, string triggerKey, string reason, Action<ILogger, Guid, string> log)
    {
        // Nothing limits these requests. Once a minute is enough to see them, and the metric counts them all.
        var now = Environment.TickCount64;
        if (_logger is not null && (!_turnedAwayLoggedAt.TryGetValue((flowId, reason), out var last) || now - last >= 60_000))
        {
            _turnedAwayLoggedAt[(flowId, reason)] = now;
            log(_logger, flowId, triggerKey);
        }

        var flowTag = new KeyValuePair<string, object?>("flow", flowId.ToString());
        _telemetry?.WebhookReceivedCounter.Add(1, flowTag, new KeyValuePair<string, object?>("result", "rejected"), new KeyValuePair<string, object?>("scheme", "(none)"));
        _telemetry?.WebhookRejectedCounter.Add(1, flowTag, new KeyValuePair<string, object?>("reason", reason));
    }

    /// <summary>
    /// Runs the active gate chain (signature → replay). Caller passes the
    /// resolved flow / trigger info plus the buffered body bytes.
    /// </summary>
    /// <param name="http">HTTP context (used for client IP, absolute URL, activity tags).</param>
    /// <param name="flowId">Resolved flow identifier.</param>
    /// <param name="triggerKey">Resolved trigger key (manifest key).</param>
    /// <param name="triggerInputs">Manifest inputs for the matching webhook trigger.</param>
    /// <param name="bodyBytes">Raw body bytes (already capped to MaxBodyBytes).</param>
    /// <param name="headers">Inbound request headers (case-insensitive).</param>
    /// <param name="ct">Cancellation token.</param>
    public ValueTask<PipelineResult> EvaluateAsync(
        HttpContext http,
        Guid flowId,
        string triggerKey,
        IReadOnlyDictionary<string, object?> triggerInputs,
        ReadOnlyMemory<byte> bodyBytes,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken ct = default)
        => EvaluateAsync(http, flowId, triggerKey, triggerInputs, bodyBytes, headers, formFields: null, ct);

    /// <summary>
    /// Runs the active gate chain for a request whose body may be form-encoded. Caller passes the
    /// resolved flow / trigger info, the buffered body bytes and — for an
    /// <c>application/x-www-form-urlencoded</c> body — its decoded fields.
    /// </summary>
    /// <param name="http">HTTP context (used for client IP, absolute URL, activity tags).</param>
    /// <param name="flowId">Resolved flow identifier.</param>
    /// <param name="triggerKey">Resolved trigger key (manifest key).</param>
    /// <param name="triggerInputs">Manifest inputs for the matching webhook trigger.</param>
    /// <param name="bodyBytes">Raw body bytes (already capped to MaxBodyBytes).</param>
    /// <param name="headers">Inbound request headers (case-insensitive).</param>
    /// <param name="formFields">
    /// Decoded form fields (<see cref="WebhookRequestBuffer.BufferedBody.FormFields"/>), handed to the
    /// verifier for schemes that sign them (Twilio's <see cref="SignedPayloadStrategy.UrlPlusSortedForm"/>);
    /// <see langword="null"/> for a JSON body.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// An accepted request is recorded in the delivery log (and counted as received) before this returns. A
    /// caller that may still refuse the request after the pipeline — the webhook endpoint's legacy
    /// <c>X-Webhook-Key</c> check — uses <see cref="EvaluateDeferringAcceptanceAsync"/> instead, so the log
    /// never shows a refused delivery as accepted.
    /// </remarks>
    public ValueTask<PipelineResult> EvaluateAsync(
        HttpContext http,
        Guid flowId,
        string triggerKey,
        IReadOnlyDictionary<string, object?> triggerInputs,
        ReadOnlyMemory<byte> bodyBytes,
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string>? formFields,
        CancellationToken ct = default)
        => EvaluateDeferringAcceptanceAsync(http, flowId, triggerKey, triggerInputs, bodyBytes, headers, formFields, deferredAcceptance: null, ct);

    /// <summary>
    /// Runs the gate chain like <c>EvaluateAsync</c>, but when <paramref name="deferredAcceptance"/> is
    /// given, an accepted request is NOT yet recorded: the caller finishes its own checks and then calls
    /// <see cref="CommitAcceptance"/> or <see cref="RecordRejectionAfterPipelineAsync"/>.
    /// </summary>
    /// <param name="http">HTTP context (used for client IP, absolute URL, activity tags).</param>
    /// <param name="flowId">Resolved flow identifier.</param>
    /// <param name="triggerKey">Resolved trigger key (manifest key).</param>
    /// <param name="triggerInputs">Manifest inputs for the matching webhook trigger.</param>
    /// <param name="bodyBytes">Raw body bytes (already capped to MaxBodyBytes).</param>
    /// <param name="headers">Inbound request headers (case-insensitive).</param>
    /// <param name="formFields">Decoded form fields for a form-encoded body; <see langword="null"/> for JSON.</param>
    /// <param name="deferredAcceptance">Receives the accepted-delivery bookkeeping; <see langword="null"/> records it at once.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The pipeline verdict. Rejections are recorded before this returns, deferred or not.</returns>
    internal async ValueTask<PipelineResult> EvaluateDeferringAcceptanceAsync(
        HttpContext http,
        Guid flowId,
        string triggerKey,
        IReadOnlyDictionary<string, object?> triggerInputs,
        ReadOnlyMemory<byte> bodyBytes,
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string>? formFields,
        DeferredAcceptance? deferredAcceptance,
        CancellationToken ct = default)
    {
        var stopwatch = ValueStopwatch.StartNew();
        var clientIp = ResolveClientIp(http, _options.ForwardedHeaderDepth);

        // Always emit body-size histogram + activity tag, even when enforcement off,
        // so dashboards see traffic shape regardless of mode.
        Activity.Current?.SetTag("flow.webhook.bytes", bodyBytes.Length);
        Activity.Current?.SetTag("flow.webhook.client_ip", clientIp?.ToString() ?? "(unknown)");
        _telemetry?.WebhookBodyBytes.Record(bodyBytes.Length, new KeyValuePair<string, object?>("flow", flowId.ToString()));

        if (_options.EnforcementMode == WebhookEnforcementMode.Off)
        {
            Accept(deferredAcceptance, flowId, triggerKey, "off", clientIp, bodyBytes.Length, headers, stopwatch, scheme: null);
            return new PipelineResult(Decision.Accept, StatusCodes.Status200OK, "ok", false);
        }

        // ── IP allow / deny gate ──
        var ipRules = WebhookIpRules.Read(triggerInputs);
        if (ipRules.Problem is { } ipProblem)
            ReportMisconfigured(flowId, triggerKey, ipProblem);
        // On a host that has not checked it at startup. The value of the host applies then.
        if (DescribeUnreadableLimit(triggerInputs) is { } limitProblem)
            ReportMisconfigured(flowId, triggerKey, limitProblem, "Until that is corrected, the value of the host applies");

        // In Audit, a delivery that a gate objects to goes on to the signature if the trigger has a shared key: the endpoint asks for that key when the signature was not verified.
        var needsSignature = WebhookTriggerInputs.GetText(triggerInputs, "webhookSecret") is not null;
        PipelineResult? objection = null;
        if (ipRules.Refuses(clientIp) is { } reason)
        {
            objection = await PersistRejectIpAsync(flowId, triggerKey, clientIp, reason, bodyBytes, headers, stopwatch, ct).ConfigureAwait(false);
            if (objection.Value.Decision == Decision.Reject || !needsSignature)
                return objection.Value;
        }

        // ── Rate-limit gate (per flow + trigger [+ IP]) ──
        if (_rateLimiter is not null && objection is null)
        {
            var rateOpts = ResolveRateLimit(triggerInputs);
            if (rateOpts.IsEnabled)
            {
                // Keyed per trigger, not per flow: two webhook triggers of one flow may declare different
                // webhookRateLimit* inputs, and a shared bucket would hold both to whichever was hit first.
                var key = rateOpts.PerIp && clientIp is not null
                    ? $"{flowId}|{triggerKey}|{clientIp}"
                    : $"{flowId}|{triggerKey}";
                var rl = _rateLimiter.TryAcquire(key, rateOpts);
                if (!rl.Allowed)
                {
                    objection = await PersistRejectRateLimitAsync(flowId, triggerKey, key, rl.RetryAfter, clientIp, bodyBytes, headers, stopwatch, ct).ConfigureAwait(false);
                    if (objection.Value.Decision == Decision.Reject || !needsSignature)
                        return objection.Value;
                }
            }
        }

        // Resolve the requested scheme. Built-in enum match → DI-registered custom
        // verifier (T3) → manifest "Custom" shape are checked in that order; the
        // custom-verifier registry pre-validates that user-chosen names do not
        // collide with any built-in WebhookSignatureScheme value.
        var schemeName = TryGetString(triggerInputs, "webhookSignatureScheme");
        var customDispatch = schemeName is not null
            && _customRegistry?.Contains(schemeName) == true
            && _scopeFactory is not null;

        WebhookSignatureSpec? spec = null;
        if (!customDispatch)
        {
            var customSchemesRo = _options.CustomSchemes.Count == 0
                ? null
                : (IReadOnlyDictionary<string, WebhookSignatureSpec>)new Dictionary<string, WebhookSignatureSpec>(_options.CustomSchemes, StringComparer.OrdinalIgnoreCase);
            spec = WebhookSignatureSpecResolver.Resolve(triggerInputs, customSchemesRo);
        }

        // A scheme the trigger names but nothing can verify (a typo, an unsupported provider, Custom with an
        // unregistered strategy) must not silently skip the signature gate: that would accept unsigned
        // deliveries on an endpoint the operator believes is signed. Rejected in Enforce; recorded (and let
        // through) in Audit like every other violation.
        if (!customDispatch && DescribeUnverifiableScheme(schemeName, spec, _options, _verifier is HmacSignatureVerifier) is { } schemeProblem)
        {
            if (_logger is not null) WebhookLog.SignatureSchemeUnknown(_logger, flowId, triggerKey, schemeProblem);
            return objection ?? await PersistRejectAsync(flowId, triggerKey, UnknownSchemeReason, StatusCodes.Status401Unauthorized, clientIp, bodyBytes, headers, spec: null, stopwatch, ct).ConfigureAwait(false);
        }

        // A key without a scheme: there is no signature gate to run, and the key protects nothing.
        if (WebhookTriggerInputs.HasKeyWithoutScheme(triggerInputs))
        {
            ReportMisconfigured(flowId, triggerKey, WebhookTriggerInputs.DescribeUncheckedKey(triggerInputs, checksSignatures: true, _customRegistry)!);
            return objection ?? await PersistRejectAsync(flowId, triggerKey, WebhookTriggerInputs.SchemeMissingReason, StatusCodes.Status401Unauthorized, clientIp, bodyBytes, headers, spec: null, stopwatch, ct).ConfigureAwait(false);
        }

        // ── Signature gate ──
        var usedRotation = false;
        var signatureVerified = false;
        string? authenticatedTimestamp = null;
        string? authenticatedNonce = null;
        if (spec is not null || customDispatch)
        {
            var (key, previous, conflicted) = ResolveHmacKeys(triggerInputs);
            if (conflicted && _logger is not null && _warnedConflictFlows.TryAdd(flowId, 0))
                WebhookLog.ConflictingKeyFields(_logger, flowId, triggerKey);

            // Built-in path requires a key; custom verifiers may be keyless
            // (KMS, asymmetric, etc.) so they handle credential checks themselves.
            if (!customDispatch && string.IsNullOrEmpty(key))
            {
                if (WebhookTriggerInputs.DescribeUncheckedKey(triggerInputs, checksSignatures: true, _customRegistry) is { } keyProblem)
                    ReportMisconfigured(flowId, triggerKey, keyProblem);
                else
                    _logger?.LogWarning("Webhook signature scheme set on flow {FlowId} but no key configured.", flowId);
                return objection ?? await PersistRejectSignatureAsync(flowId, triggerKey, "key_not_configured", clientIp, bodyBytes, headers, spec, stopwatch, ct).ConfigureAwait(false);
            }

            var sigCtx = new WebhookSignatureContext
            {
                Body = bodyBytes,
                Headers = WithSignatureHeader(http, headers, spec),
                AbsoluteUrl = BuildAbsoluteUrl(http),
                FormFields = formFields,
                Spec = spec,
                HmacKey = key ?? string.Empty,
                HmacKeyPrevious = previous,
                AllowLegacySha1 = _options.AllowLegacySha1,
            };

            WebhookSignatureResult sigResult;
            if (customDispatch)
            {
                try
                {
                    using var scope = _scopeFactory!.CreateScope();
                    var customVerifier = scope.ServiceProvider.GetRequiredKeyedService<IWebhookSignatureVerifier>(_customRegistry!.NameOf(schemeName)!);
                    sigResult = customVerifier.Verify(sigCtx);
                }
                catch (Exception ex) when (objection is not null && ex is not OutOfMemoryException)
                {
                    // Enforce would not have asked it about this delivery.
                    if (_logger is not null)
                        WebhookLog.HostVerifierFailed(_logger, ex, flowId, triggerKey);
                    return objection.Value;
                }
            }
            else
            {
                sigResult = _verifier.Verify(sigCtx);
            }

            Activity.Current?.SetTag("flow.webhook.scheme", spec?.HeaderName ?? schemeName);
            if (!sigResult.IsValid)
                return objection ?? await PersistRejectSignatureAsync(flowId, triggerKey, sigResult.Reason.ToString(), clientIp, bodyBytes, headers, spec, stopwatch, ct).ConfigureAwait(false);
            if (sigResult.UsedRotationKey && _logger is not null)
                WebhookLog.RotationUsedPreviousKey(_logger, flowId, triggerKey);
            usedRotation = sigResult.UsedRotationKey;
            signatureVerified = true;
            authenticatedTimestamp = sigResult.AuthenticatedTimestamp;
            authenticatedNonce = sigResult.AuthenticatedNonce;
        }

        if (objection is { } recorded)
            return recorded with { SignatureVerified = signatureVerified, UsedRotationKey = usedRotation };

        // ── Replay-protection gate ──
        WebhookReplayRegistration? replayRegistration = null;
        if (_replayGate is not null)
        {
            var tolerance = TryGetInt(triggerInputs, "webhookReplayToleranceSeconds")
                            ?? _options.ReplayToleranceSeconds;
            var tsHeader = TryGetString(triggerInputs, "webhookTimestampHeader")
                           ?? _options.DefaultTimestampHeader
                           ?? spec?.TimestampHeaderName;
            var nonceHeader = TryGetString(triggerInputs, "webhookNonceHeader")
                              ?? _options.DefaultNonceHeader;

            if (tolerance > 0)
            {
                var verdict = await _replayGate.EvaluateAsync(
                    flowId, triggerKey, headers, bodyBytes, tolerance, tsHeader, nonceHeader,
                    signatureVerified, authenticatedTimestamp, authenticatedNonce, ct).ConfigureAwait(false);

                Activity.Current?.SetTag("flow.webhook.replay_skew_ms", verdict.Skew.TotalMilliseconds);

                switch (verdict.Decision)
                {
                    case ReplayProtectionGate.Decision.SkewRejected:
                    case ReplayProtectionGate.Decision.ReplayRejected:
                    case ReplayProtectionGate.Decision.TimestampMissing:
                        return (await PersistRejectReplayAsync(flowId, triggerKey, verdict.Reason ?? verdict.Decision.ToString(), clientIp, bodyBytes, headers, spec, stopwatch, ct).ConfigureAwait(false))
                            with { SignatureVerified = signatureVerified, UsedRotationKey = usedRotation };
                }
                replayRegistration = verdict.Registration;
            }
        }

        Activity.Current?.SetTag("flow.webhook.result", "accepted");
        Accept(deferredAcceptance, flowId, triggerKey, "accepted", clientIp, bodyBytes.Length, headers, stopwatch, spec?.HeaderName);
        return new PipelineResult(Decision.Accept, StatusCodes.Status200OK, "ok", usedRotation)
        {
            SignatureVerified = signatureVerified,
            ReplayRegistration = replayRegistration,
        };
    }

    /// <summary>
    /// Accepted-delivery bookkeeping (log row + received counter) for a request the gate chain let through,
    /// held back by <see cref="EvaluateDeferringAcceptanceAsync"/> until the caller has made its final decision.
    /// </summary>
    /// <remarks>Single use: the first <see cref="CommitAcceptance"/> or <see cref="RecordRejectionAfterPipelineAsync"/> consumes it.</remarks>
    internal sealed class DeferredAcceptance
    {
        /// <summary><see langword="true"/> between the pipeline accepting the request and the caller's decision.</summary>
        internal bool IsPending { get; private set; }

        internal Guid FlowId { get; private set; }

        internal string TriggerKey { get; private set; } = string.Empty;

        internal string Result { get; private set; } = string.Empty;

        internal IPAddress? ClientIp { get; private set; }

        internal long Bytes { get; private set; }

        internal IReadOnlyDictionary<string, string>? Headers { get; private set; }

        internal string? Scheme { get; private set; }

        internal long StartTimestamp { get; private set; }

        internal void Hold(Guid flowId, string triggerKey, string result, IPAddress? ip, long bytes, IReadOnlyDictionary<string, string> headers, string? scheme, long startTimestamp)
        {
            FlowId = flowId;
            TriggerKey = triggerKey;
            Result = result;
            ClientIp = ip;
            Bytes = bytes;
            Headers = headers;
            Scheme = scheme;
            StartTimestamp = startTimestamp;
            IsPending = true;
        }

        internal bool TryConsume()
        {
            if (!IsPending)
                return false;
            IsPending = false;
            return true;
        }
    }

    /// <summary>Records a request held by <see cref="EvaluateDeferringAcceptanceAsync"/> as accepted.</summary>
    /// <param name="acceptance">The held bookkeeping; a no-op when nothing is pending.</param>
    internal void CommitAcceptance(DeferredAcceptance acceptance)
    {
        if (!acceptance.TryConsume())
            return;
        EmitAccept(acceptance.FlowId, acceptance.TriggerKey, acceptance.Result, acceptance.ClientIp, acceptance.Bytes,
            acceptance.Headers!, Stopwatch.GetElapsedTime(acceptance.StartTimestamp).TotalMilliseconds, acceptance.Scheme);
    }

    /// <summary>
    /// Records a delivery the caller refused after the gate chain (e.g. a wrong legacy <c>X-Webhook-Key</c>) as
    /// rejected with its real status code and reason, and drops any acceptance still held for it.
    /// </summary>
    /// <param name="http">HTTP context (client IP).</param>
    /// <param name="flowId">Resolved flow identifier.</param>
    /// <param name="triggerKey">Resolved trigger key.</param>
    /// <param name="reason">Reason chip shown in the delivery log.</param>
    /// <param name="statusCode">The status code the caller answers with.</param>
    /// <param name="bodyBytes">Raw body bytes (an excerpt is kept, as for every rejection).</param>
    /// <param name="headers">Inbound request headers.</param>
    /// <param name="acceptance">Bookkeeping held for this request, if any; discarded.</param>
    /// <returns>A task that completes once the rejection is recorded.</returns>
    /// <remarks>
    /// The write uses <see cref="CancellationToken.None"/>: the decision is final, and a client that hangs up
    /// right after a refused attempt must not be able to keep it out of the log.
    /// </remarks>
    internal async ValueTask RecordRejectionAfterPipelineAsync(
        HttpContext http, Guid flowId, string triggerKey, string reason, int statusCode,
        ReadOnlyMemory<byte> bodyBytes, IReadOnlyDictionary<string, string> headers, DeferredAcceptance? acceptance)
    {
        var held = acceptance is not null && acceptance.TryConsume();
        var timing = held ? ValueStopwatch.FromTimestamp(acceptance!.StartTimestamp) : ValueStopwatch.StartNew();
        var clientIp = held ? acceptance!.ClientIp : ResolveClientIp(http, _options.ForwardedHeaderDepth);
        await RecordRejectedAsync(flowId, triggerKey, reason, statusCode, clientIp, bodyBytes, headers, spec: null, timing, CancellationToken.None).ConfigureAwait(false);
    }

    private void Accept(
        DeferredAcceptance? deferred, Guid flowId, string triggerKey, string result, IPAddress? ip, long bytes,
        IReadOnlyDictionary<string, string> headers, ValueStopwatch stopwatch, string? scheme)
    {
        if (deferred is not null)
            deferred.Hold(flowId, triggerKey, result, ip, bytes, headers, scheme, stopwatch.StartTimestamp);
        else
            EmitAccept(flowId, triggerKey, result, ip, bytes, headers, stopwatch.Elapsed.TotalMilliseconds, scheme);
    }

    private async ValueTask<PipelineResult> PersistRejectSignatureAsync(
        Guid flowId, string triggerKey, string reason, IPAddress? ip,
        ReadOnlyMemory<byte> body, IReadOnlyDictionary<string, string> headers,
        WebhookSignatureSpec? spec, ValueStopwatch sw, CancellationToken ct)
    {
        if (_logger is not null) WebhookLog.SignatureRejected(_logger, flowId, triggerKey, reason);
        return await PersistRejectAsync(flowId, triggerKey, reason, StatusCodes.Status401Unauthorized, ip, body, headers, spec, sw, ct).ConfigureAwait(false);
    }

    private async ValueTask<PipelineResult> PersistRejectReplayAsync(
        Guid flowId, string triggerKey, string reason, IPAddress? ip,
        ReadOnlyMemory<byte> body, IReadOnlyDictionary<string, string> headers,
        WebhookSignatureSpec? spec, ValueStopwatch sw, CancellationToken ct)
    {
        if (_logger is not null) WebhookLog.ReplayRejected(_logger, flowId, triggerKey, reason);
        return await PersistRejectAsync(flowId, triggerKey, reason, StatusCodes.Status409Conflict, ip, body, headers, spec, sw, ct).ConfigureAwait(false);
    }

    private async ValueTask<PipelineResult> PersistRejectIpAsync(
        Guid flowId, string triggerKey, IPAddress? ip, string reason,
        ReadOnlyMemory<byte> body, IReadOnlyDictionary<string, string> headers,
        ValueStopwatch sw, CancellationToken ct)
    {
        if (_logger is not null) WebhookLog.IpDenied(_logger, flowId, triggerKey, ip?.ToString() ?? "(unknown)");
        return await PersistRejectAsync(flowId, triggerKey, reason, StatusCodes.Status403Forbidden, ip, body, headers, spec: null, sw, ct).ConfigureAwait(false);
    }

    private async ValueTask<PipelineResult> PersistRejectRateLimitAsync(
        Guid flowId, string triggerKey, string clientKey, TimeSpan retryAfter, IPAddress? ip,
        ReadOnlyMemory<byte> body, IReadOnlyDictionary<string, string> headers,
        ValueStopwatch sw, CancellationToken ct)
    {
        if (_logger is not null) WebhookLog.RateLimited(_logger, flowId, triggerKey, clientKey);
        Activity.Current?.SetTag("flow.webhook.rate_limit.retry_after_ms", retryAfter.TotalMilliseconds);
        return await PersistRejectAsync(flowId, triggerKey, "rate_limited", StatusCodes.Status429TooManyRequests, ip, body, headers, spec: null, sw, ct).ConfigureAwait(false);
    }

    private async ValueTask<PipelineResult> PersistRejectAsync(
        Guid flowId, string triggerKey, string reason, int statusCode, IPAddress? ip,
        ReadOnlyMemory<byte> body, IReadOnlyDictionary<string, string> headers,
        WebhookSignatureSpec? spec, ValueStopwatch sw, CancellationToken ct)
    {
        await RecordRejectedAsync(flowId, triggerKey, reason, statusCode, ip, body, headers, spec, sw, ct).ConfigureAwait(false);

        return _options.EnforcementMode switch
        {
            WebhookEnforcementMode.Audit => new PipelineResult(Decision.AuditFail, statusCode, reason, false),
            WebhookEnforcementMode.Enforce => new PipelineResult(Decision.Reject, statusCode, reason, false),
            _ => new PipelineResult(Decision.Accept, StatusCodes.Status200OK, reason, false),
        };
    }

    private async ValueTask RecordRejectedAsync(
        Guid flowId, string triggerKey, string reason, int statusCode, IPAddress? ip,
        ReadOnlyMemory<byte> body, IReadOnlyDictionary<string, string> headers,
        WebhookSignatureSpec? spec, ValueStopwatch sw, CancellationToken ct)
    {
        Activity.Current?.SetTag("flow.webhook.result", "rejected");
        Activity.Current?.SetTag("flow.webhook.reject_reason", reason);

        var processingMs = sw.Elapsed.TotalMilliseconds;
        var flowTag = new KeyValuePair<string, object?>("flow", flowId.ToString());
        var resultTag = new KeyValuePair<string, object?>("result", "rejected");
        var reasonTag = new KeyValuePair<string, object?>("reason", reason);
        var schemeTag = new KeyValuePair<string, object?>("scheme", spec?.HeaderName ?? "(none)");
        _telemetry?.WebhookReceivedCounter.Add(1, flowTag, resultTag, schemeTag);
        _telemetry?.WebhookRejectedCounter.Add(1, flowTag, reasonTag);
        _telemetry?.WebhookProcessingMs.Record(processingMs, flowTag, resultTag);

        if (_rejectionStore is not null)
        {
            try
            {
                await _rejectionStore.WriteAsync(BuildRecord(flowId, triggerKey, reason, statusCode, ip, body, headers, spec, processingMs, isAccepted: false), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (_logger is not null)
            {
                WebhookLog.RejectionStoreFailed(_logger, ex, flowId, triggerKey);
            }
        }
    }

    private void EmitAccept(
        Guid flowId, string triggerKey, string result, IPAddress? ip, long bytes,
        IReadOnlyDictionary<string, string> headers, double processingMs, string? scheme)
    {
        var flowTag = new KeyValuePair<string, object?>("flow", flowId.ToString());
        var resultTag = new KeyValuePair<string, object?>("result", result);
        var schemeTag = new KeyValuePair<string, object?>("scheme", scheme ?? "(none)");
        _telemetry?.WebhookReceivedCounter.Add(1, flowTag, resultTag, schemeTag);
        _telemetry?.WebhookProcessingMs.Record(processingMs, flowTag, resultTag);

        if (_rejectionStore is not null)
        {
            try
            {
                var rec = BuildRecord(flowId, triggerKey, reason: string.Empty, StatusCodes.Status200OK, ip, body: ReadOnlyMemory<byte>.Empty, headers, spec: null, processingMs, isAccepted: true);
                _ = WriteAcceptedAsync(_rejectionStore, rec with { BodyBytes = (int)bytes, BodyTruncated = null, Scheme = scheme }, flowId, triggerKey);
            }
            catch (Exception ex) when (_logger is not null)
            {
                WebhookLog.RejectionStoreFailed(_logger, ex, flowId, triggerKey);
            }
        }
    }

    private WebhookRejectionRecord BuildRecord(
        Guid flowId, string triggerKey, string reason, int statusCode, IPAddress? ip,
        ReadOnlyMemory<byte> body, IReadOnlyDictionary<string, string> headers,
        WebhookSignatureSpec? spec, double processingMs, bool isAccepted)
    {
        var truncated = body.IsEmpty
            ? null
            : System.Text.Encoding.UTF8.GetString(body.Span.Slice(0, Math.Min(body.Length, 4096)));
        string? headersJson = null;
        try
        {
            headersJson = JsonSerializer.Serialize(headers);
        }
        catch (JsonException) { /* headers shouldn't fail to serialize but stay defensive */ }
        return new WebhookRejectionRecord
        {
            FlowId = flowId,
            TriggerKey = triggerKey,
            ReceivedAt = _clock.GetUtcNow(),
            RemoteIp = ip?.ToString(),
            Reason = reason,
            StatusCode = statusCode,
            BodyBytes = body.Length,
            BodyTruncated = truncated,
            HeadersJson = headersJson,
            Scheme = spec?.HeaderName,
            ProcessingMs = processingMs,
            IsAccepted = isAccepted,
        };
    }

    /// <summary>
    /// Returns the header map the signature verifier sees: <paramref name="headers"/> plus the spec's
    /// signature header read straight from the request when the endpoint stripped it from the captured
    /// headers (Microsoft Teams signs in <c>Authorization</c>, which is never captured).
    /// </summary>
    /// <remarks>
    /// The re-added value reaches the verifier only — the trigger headers, the delivery log and the log
    /// lines keep using <paramref name="headers"/>, so a credential header is still never persisted.
    /// Allocates a copy only for the schemes that need it; every other request returns the same instance.
    /// </remarks>
    private static IReadOnlyDictionary<string, string> WithSignatureHeader(
        HttpContext http,
        IReadOnlyDictionary<string, string> headers,
        WebhookSignatureSpec? spec)
    {
        var name = spec?.HeaderName;
        if (string.IsNullOrEmpty(name) || headers.ContainsKey(name))
            return headers;
        if (!http.Request.Headers.TryGetValue(name, out var raw) || Microsoft.Extensions.Primitives.StringValues.IsNullOrEmpty(raw))
            return headers;

        return new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase) { [name] = raw.ToString() };
    }

    /// <summary>Reason recorded for a delivery whose trigger names a signature scheme nothing can verify.</summary>
    internal const string UnknownSchemeReason = "signature_scheme_unknown";

    /// <summary>
    /// Describes why a trigger's <c>webhookSignatureScheme</c> cannot be verified, or returns
    /// <see langword="null"/> when it can — or when the trigger names no scheme.
    /// </summary>
    /// <param name="schemeName">The trigger's <c>webhookSignatureScheme</c> value.</param>
    /// <param name="spec">What <see cref="WebhookSignatureSpecResolver.Resolve"/> made of it.</param>
    /// <param name="options">Host webhook options (registered custom payload strategies).</param>
    /// <param name="checkStrategies">
    /// <see langword="true"/> when the built-in <see cref="HmacSignatureVerifier"/> is in use, whose custom
    /// payload strategies come from <paramref name="options"/>; a replacement verifier resolves its own.
    /// </param>
    /// <returns>A sentence fragment naming the problem, or <see langword="null"/>.</returns>
    /// <remarks>
    /// Callers check DI-registered custom verifiers (<see cref="WebhookCustomVerifierRegistry"/>) first: a name
    /// one of them handles is verifiable. <c>None</c> is the documented way to say "no signature" and stays valid.
    /// </remarks>
    internal static string? DescribeUnverifiableScheme(
        string? schemeName, WebhookSignatureSpec? spec, WebhookSecurityOptions options, bool checkStrategies)
    {
        if (string.IsNullOrWhiteSpace(schemeName)
            || string.Equals(schemeName.Trim(), nameof(WebhookSignatureScheme.None), StringComparison.OrdinalIgnoreCase))
            return null;
        if (spec is null)
            return $"'{schemeName}', which is neither a built-in scheme, a scheme registered with RegisterScheme, nor a verifier registered with AddWebhookSignatureVerifier";
        if (checkStrategies
            && spec.SignedPayloadStrategy == SignedPayloadStrategy.Custom
            && (string.IsNullOrEmpty(spec.CustomStrategyName) || !options.CustomSignatureStrategies.ContainsKey(spec.CustomStrategyName)))
            return $"'{schemeName}' with signed-payload strategy Custom, but the strategy '{spec.CustomStrategyName}' is not registered with AddCustomSignatureStrategy";
        return null;
    }

    private static string? TryGetString(IReadOnlyDictionary<string, object?> map, string key) =>
        map.TryGetValue(key, out var v) && v is not null ? v as string ?? v.ToString() : null;

    /// <summary>
    /// Resolves the HMAC key pair from manifest inputs. Prefers the v1.25 names
    /// (<c>webhookHmacKey</c> / <c>webhookHmacKeyPrevious</c>) and falls back to
    /// the legacy v1.24 names (<c>webhookSecret</c> / <c>webhookSecretPrevious</c>).
    /// The returned <c>Conflicted</c> flag is <see langword="true"/> when both
    /// the modern and legacy current-key fields are populated, signalling that
    /// the operator should drop the legacy field.
    /// </summary>
    internal static (string? Key, string? Previous, bool Conflicted) ResolveHmacKeys(
        IReadOnlyDictionary<string, object?> inputs)
    {
        // A blank key is no key: with it, everybody could sign, and it would hide the one beside it.
        var modern = WebhookTriggerInputs.GetText(inputs, "webhookHmacKey");
        var legacy = WebhookTriggerInputs.GetText(inputs, "webhookSecret");
        var modernPrev = WebhookTriggerInputs.GetText(inputs, "webhookHmacKeyPrevious");
        var legacyPrev = WebhookTriggerInputs.GetText(inputs, "webhookSecretPrevious");
        var conflicted = modern is not null && legacy is not null;
        return (modern ?? legacy, modernPrev ?? legacyPrev, conflicted);
    }

    /// <summary>The protections that an input turns on or limits, and what each has to be.</summary>
    private static readonly (string Input, Func<object, bool> IsReadable, string Expected)[] LimitInputs =
    [
        ("webhookReplayToleranceSeconds", static value => ToDouble(value) is { } seconds and >= 0 and <= int.MaxValue && double.IsInteger(seconds), $"a whole number of seconds from 0, which turns replay protection off, to {int.MaxValue}"),
        ("webhookRateLimitPermitsPerSecond", static value => ToDouble(value) is { } rate && !double.IsNaN(rate), "a number of deliveries per second; 0 or less turns the limit off"),
        ("webhookRateLimitBurstSize", static value => ToDouble(value) is { } size && !double.IsNaN(size), "a whole number from 1"),
        ("webhookRateLimitPerIp", static value => ToFlag(value) is not null, "true or false"),
    ];

    /// <summary>
    /// Fails fast when a registered webhook trigger declares a limit that cannot be read. It would be ignored on every request,
    /// and the endpoint would be without the protection.
    /// </summary>
    /// <param name="registry">The flows registered on the dashboard host.</param>
    /// <exception cref="InvalidOperationException">Thrown for the first such input; the message names the trigger and what the input has to be.</exception>
    /// <remarks>Startup-only: one pass over the registered triggers. An input without a value counts as not set, and the value of the host applies.</remarks>
    internal static void ValidateTriggerInputs(FlowRegistry registry)
    {
        foreach (var flow in registry.Flows)
        {
            foreach (var (triggerKey, trigger) in flow.Manifest.Triggers.Where(t => t.Value.Type == TriggerType.Webhook))
            {
                var inputs = WebhookTriggerInputs.Read(flow.Id, triggerKey, trigger.Inputs);
                if (DescribeUnreadableLimit(inputs) is { } problem)
                    throw new InvalidOperationException($"Flow '{flow.Id}' webhook trigger '{triggerKey}' {problem}.");
            }
        }
    }

    private static string? DescribeUnreadableLimit(IReadOnlyDictionary<string, object?> inputs)
    {
        foreach (var (input, isReadable, expected) in LimitInputs)
        {
            if (IsSet(inputs, input, out var value) && !isReadable(value))
                return $"sets {input} = {Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)}, which has to be {expected}";
        }

        // Without a rate the burst is not used, and "rate 0, burst 0" is how some write "off".
        return TryGetDouble(inputs, "webhookRateLimitPermitsPerSecond") > 0 && TryGetDouble(inputs, "webhookRateLimitBurstSize") < 1
            ? "sets webhookRateLimitBurstSize to less than 1, so that no delivery could ever pass"
            : null;
    }

    // A blank text is what a missing setting gives, and counts as not set.
    private static bool IsSet(IReadOnlyDictionary<string, object?> inputs, string input, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out object? value)
        => inputs.TryGetValue(input, out value) && value is not null && !(value is string text && string.IsNullOrWhiteSpace(text));

    private static int? TryGetInt(IReadOnlyDictionary<string, object?> map, string key)
        // Clamp, never truncate: (int)4294967296L is 0, which silently disabled replay protection, as 0.5 and -1 would.
        // ValidateTriggerInputs rejects such a value at startup; for flows it never saw, one that is no whole number counts as not set.
        => ToDouble(map.GetValueOrDefault(key)) is { } number and >= 0 && (double.IsInteger(number) || double.IsPositiveInfinity(number)) ? (int)Math.Min(number, int.MaxValue) : null;

    private static double? TryGetDouble(IReadOnlyDictionary<string, object?> map, string key) => ToDouble(map.GetValueOrDefault(key));

    /// <summary>A number in any form that a manifest in code, JSON or a configuration file gives.</summary>
    private static double? ToDouble(object? value) => value switch
    {
        string text => double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : null,
        byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal => Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture),
        _ => null,
    };

    private static bool? ToFlag(object? value) => value switch
    {
        bool flag => flag,
        string text when bool.TryParse(text, out var parsed) => parsed,
        _ => ToDouble(value) switch { 0 => false, 1 => true, _ => null },
    };

    private static string BuildAbsoluteUrl(HttpContext http)
    {
        var req = http.Request;
        return $"{req.Scheme}://{req.Host}{req.PathBase}{req.Path}{req.QueryString}";
    }

    /// <summary>
    /// Resolves the effective client IP used for the allowlist/denylist gate and the rate-limit key,
    /// honouring <see cref="WebhookSecurityOptions.ForwardedHeaderDepth"/> trusted proxies.
    /// </summary>
    /// <param name="http">The current request context.</param>
    /// <param name="forwardedDepth">Number of trusted reverse proxies in front of the host; <c>0</c> ignores <c>X-Forwarded-For</c>.</param>
    /// <returns>
    /// The <c>X-Forwarded-For</c> entry <paramref name="forwardedDepth"/> positions from the right when the header
    /// has at least that many entries; otherwise the transport-level <see cref="ConnectionInfo.RemoteIpAddress"/>
    /// (which may be <see langword="null"/>).
    /// </returns>
    /// <remarks>
    /// <para>Every proxy APPENDS the address of the peer it received the request from — never its own. Behind
    /// N trusted proxies the socket peer is the innermost proxy and the last N entries were written by trusted
    /// proxies, the leftmost of them (<c>hops[^N]</c>) by the outermost proxy: that is the client. Everything
    /// further left arrived in the caller's own <c>X-Forwarded-For</c> and is attacker-controlled. This matches
    /// ASP.NET Core's <c>ForwardedHeadersMiddleware</c> with <c>ForwardLimit = N</c>.</para>
    /// <para>With fewer than N entries the chain did not pass through all trusted proxies (a misconfiguration, or
    /// a request that bypassed one), so no entry is trusted and the socket address is used; the allowlist fails
    /// safe on a <see langword="null"/> / unknown address. An unparseable entry falls back the same way.</para>
    /// <para>Per webhook request; parsed over spans, allocation-free apart from the header string itself.</para>
    /// </remarks>
    internal static IPAddress? ResolveClientIp(HttpContext http, int forwardedDepth)
    {
        if (forwardedDepth > 0
            && http.Request.Headers.TryGetValue("X-Forwarded-For", out var xff)
            && !string.IsNullOrWhiteSpace(xff))
        {
            // Several X-Forwarded-For header lines are one comma-joined list, in arrival order.
            var rest = xff.ToString().AsSpan();
            var remaining = forwardedDepth;
            while (true)
            {
                var comma = rest.LastIndexOf(',');
                var entry = (comma < 0 ? rest : rest[(comma + 1)..]).Trim();
                if (!entry.IsEmpty && --remaining == 0)
                {
                    // Some proxies append the port of the caller (Azure Application Gateway: "203.0.113.7:51234").
                    return IPAddress.TryParse(entry, out var client) ? client
                        : IPEndPoint.TryParse(entry, out var endpoint) ? endpoint.Address
                        : http.Connection.RemoteIpAddress;
                }
                if (comma < 0)
                    break;
                rest = rest[..comma];
            }
        }
        return http.Connection.RemoteIpAddress;
    }

    // A trigger that sets a rate has a limit of its own. One that sets only the other two changes these in the limit of the host.
    private WebhookRateLimitOptions ResolveRateLimit(IReadOnlyDictionary<string, object?> inputs)
    {
        var rate = TryGetDouble(inputs, "webhookRateLimitPermitsPerSecond") is { } own && !double.IsNaN(own) ? own : (double?)null;
        var burst = (int?)TryGetDouble(inputs, "webhookRateLimitBurstSize");
        var perIp = ToFlag(inputs.GetValueOrDefault("webhookRateLimitPerIp"));
        // Without a rate, a burst below 1 was never used. "Rate 0, burst 0" is how some write "off".
        burst = rate is null && burst < 1 ? null : burst;
        if (rate is null && burst is null && perIp is null)
            return _options.RateLimit;

        return new WebhookRateLimitOptions
        {
            PermitsPerSecond = rate ?? _options.RateLimit.PermitsPerSecond,
            BurstSize = burst ?? (rate is null ? _options.RateLimit.BurstSize : null),
            PerIp = perIp ?? (rate is null && _options.RateLimit.PerIp),
        };
    }

    // The caller does not wait for the row, so a failure has to be reported here.
    private async Task WriteAcceptedAsync(IWebhookRejectionStore store, WebhookRejectionRecord record, Guid flowId, string triggerKey)
    {
        try
        {
            await store.WriteAsync(record, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_logger is not null)
                WebhookLog.RejectionStoreFailed(_logger, ex, flowId, triggerKey);
        }
    }

    /// <summary>Compact stopwatch-equivalent without allocation.</summary>
    private readonly struct ValueStopwatch
    {
        private readonly long _start;
        private ValueStopwatch(long start) { _start = start; }
        public static ValueStopwatch StartNew() => new(Stopwatch.GetTimestamp());
        public static ValueStopwatch FromTimestamp(long start) => new(start);
        public long StartTimestamp => _start;
        public TimeSpan Elapsed => Stopwatch.GetElapsedTime(_start);
    }
}
