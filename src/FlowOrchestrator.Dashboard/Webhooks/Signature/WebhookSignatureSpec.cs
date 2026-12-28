namespace FlowOrchestrator.Dashboard.Webhooks.Signature;

/// <summary>
/// Declarative description of a webhook signature dialect: which header carries
/// the digest, what algorithm and encoding was used, how the signed payload is
/// composed, and how multi-value (Stripe / Slack) headers should be parsed.
/// </summary>
/// <remarks>
/// Specs are immutable value objects. Built-in partner schemes resolve to a
/// fixed spec via <see cref="PartnerSchemeRegistry"/>; the <see cref="WebhookSignatureScheme.Custom"/>
/// scheme builds a spec at runtime from manifest inputs. Supplying a spec is
/// equivalent to declaring the protocol — the verifier is a single
/// algorithm parameterised by the spec.
/// </remarks>
public sealed record WebhookSignatureSpec
{
    /// <summary>HTTP header that carries the signature value. Empty when the signature lives in the body (Mailgun).</summary>
    public string HeaderName { get; init; } = string.Empty;

    /// <summary>HMAC algorithm. SHA-1 is gated by <c>AllowLegacySha1</c> on the verifier options.</summary>
    public HmacAlgorithm Algorithm { get; init; } = HmacAlgorithm.Sha256;

    /// <summary>Wire-format encoding of the digest.</summary>
    public SignatureEncoding Encoding { get; init; } = SignatureEncoding.HexLower;

    /// <summary>
    /// How the configured key string becomes the HMAC key bytes. <see cref="HmacKeyEncoding.Utf8"/> for every
    /// built-in scheme except Microsoft Teams, which keys with the base64-decoded security token.
    /// </summary>
    public HmacKeyEncoding KeyEncoding { get; init; } = HmacKeyEncoding.Utf8;

    /// <summary>Optional prefix stripped from each candidate value before decoding (e.g. <c>"sha256="</c>).</summary>
    public string? Prefix { get; init; }

    /// <summary>
    /// Delimiter splitting key/value pairs in a multi-value header
    /// (Stripe <c>t=…,v1=…</c> uses <c>","</c>). When <see langword="null"/>
    /// the header value is treated as a single signature.
    /// </summary>
    public string? MultiValueDelimiter { get; init; }

    /// <summary>Separator between key and value inside one segment (e.g. <c>"="</c>).</summary>
    public string? KeyValueSeparator { get; init; }

    /// <summary>Key whose value is the actual signature in a multi-value header (e.g. <c>"v1"</c> for Stripe).</summary>
    public string? SignatureValueKey { get; init; }

    /// <summary>Key whose value is the timestamp in a multi-value header (e.g. <c>"t"</c> for Stripe).</summary>
    public string? TimestampValueKey { get; init; }

    /// <summary>Header that carries the timestamp when it lives outside the signature header (Slack, Zoom).</summary>
    public string? TimestampHeaderName { get; init; }

    /// <summary>
    /// Header that carries the per-delivery message id signed by <see cref="SignedPayloadStrategy.MessageIdTimestampBody"/>
    /// (Standard Webhooks <c>webhook-id</c>). A request without it fails with
    /// <see cref="WebhookSignatureFailureReason.MissingHeader"/>.
    /// </summary>
    /// <remarks>
    /// The id is covered by the digest, so a verified delivery reports it as
    /// <see cref="WebhookSignatureResult.AuthenticatedNonce"/> and replay protection uses it as the replay key.
    /// </remarks>
    public string? MessageIdHeaderName { get; init; }

    /// <summary>Versions accepted from a multi-value header (Stripe defaults to <c>["v1"]</c>).</summary>
    public IReadOnlyList<string>? AcceptedVersions { get; init; }

    /// <summary>Strategy that builds the byte sequence covered by the HMAC.</summary>
    public SignedPayloadStrategy SignedPayloadStrategy { get; init; } = SignedPayloadStrategy.RawBody;

    /// <summary>Delimiter passed to the strategy (e.g. <c>"."</c> for Stripe, <c>":"</c> for Slack).</summary>
    public string? SignedPayloadDelimiter { get; init; }

    /// <summary>Version literal used by colon-delimited strategies (e.g. <c>"v0"</c> for Slack).</summary>
    public string? SignedPayloadVersion { get; init; }

    /// <summary>When <see langword="true"/> the verifier rejects the request if no timestamp is present.</summary>
    public bool RequireTimestamp { get; init; }

    /// <summary>Has no effect: every signature in the header is checked, whatever this says. Kept for source compatibility.</summary>
    public bool AcceptMultipleSignatures { get; init; }

    /// <summary>
    /// When <see langword="true"/>, a multi-value header entry without a <see cref="KeyValueSeparator"/> (or with an
    /// empty key) is skipped instead of failing the whole header with
    /// <see cref="WebhookSignatureFailureReason.MalformedHeader"/>.
    /// </summary>
    /// <remarks>
    /// Standard Webhooks reference libraries accept a header such as <c>",,, v1 v1,&lt;valid&gt;"</c>: the
    /// signature list is a set of candidates and one valid <c>v1</c> entry is enough. Skipping a malformed entry
    /// cannot help a forger — it only removes a candidate that could never have matched.
    /// </remarks>
    public bool IgnoreMalformedEntries { get; init; }

    /// <summary>Strip this prefix from the entire header value before parsing (e.g. <c>"HMAC "</c> for Microsoft Teams).</summary>
    public string? HeaderValuePrefix { get; init; }

    /// <summary>Name of a custom strategy registered via <c>WebhookSecurityOptionsBuilder.AddCustomSignatureStrategy</c>.</summary>
    public string? CustomStrategyName { get; init; }
}
