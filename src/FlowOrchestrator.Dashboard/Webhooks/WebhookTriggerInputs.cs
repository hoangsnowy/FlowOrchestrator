using System.Globalization;
using System.Text.Json;
using FlowOrchestrator.Dashboard.Webhooks.Signature;

namespace FlowOrchestrator.Dashboard.Webhooks;

/// <summary>
/// Reads the inputs of a webhook trigger, and finds keys in them that nothing would check. The startup check and the
/// endpoint both read through this type, so an input cannot mean one thing to one of them and something else to the other.
/// </summary>
internal static class WebhookTriggerInputs
{
    private const string Secret = "webhookSecret";
    private const string HmacKey = "webhookHmacKey";
    private const string Scheme = "webhookSignatureScheme";

    /// <summary>Reason recorded for a delivery to a trigger with an HMAC key and no scheme to check it with.</summary>
    internal const string SchemeMissingReason = "signature_scheme_missing";

    /// <summary>Reason recorded for a delivery to a trigger whose <c>webhookSecret</c> has no value.</summary>
    internal const string SecretMissingReason = "secret_not_configured";

    /// <summary>Reason answered to a delivery that asks for gates on a host that has none.</summary>
    internal const string GatesMissingReason = "webhook_security_missing";

    /// <summary>Copies the inputs of a trigger: names in any case, and plain values where the manifest was read from JSON.</summary>
    /// <param name="flowId">The flow, for the message of the exception.</param>
    /// <param name="triggerKey">The trigger, for the message of the exception.</param>
    /// <param name="inputs">The inputs as the manifest declares them.</param>
    /// <returns>The copy. One per delivery; O(inputs).</returns>
    /// <remarks>
    /// Without this, <c>WebhookSecret</c> or a secret held in a <see cref="JsonElement"/> looked like a trigger without a secret.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Two inputs differ only in case, so it is not clear which one counts.</exception>
    public static IReadOnlyDictionary<string, object?> Read(Guid flowId, string triggerKey, IEnumerable<KeyValuePair<string, object?>> inputs)
    {
        var read = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in inputs)
        {
            if (!read.TryAdd(name, value is JsonElement json ? ToPlainValue(json) : value))
            {
                throw new InvalidOperationException($"Flow {flowId}, webhook trigger '{triggerKey}', sets the input '{name}' twice, in different spellings.");
            }
        }

        return read;
    }

    /// <summary>The value of an input as text.</summary>
    /// <param name="inputs">What <see cref="Read"/> returned.</param>
    /// <param name="name">The input.</param>
    /// <returns>The text; <see langword="null"/> when the input is not set, has a blank value, or one that is not a text, a number or the like.</returns>
    /// <remarks>
    /// A configuration section, a byte array or a list is no text: what .NET makes of it is the name of its type, and as a key
    /// that would be known to everybody. So would "False".
    /// </remarks>
    public static string? GetText(IReadOnlyDictionary<string, object?> inputs, string name)
    {
        var text = inputs.GetValueOrDefault(name) switch
        {
            string value => value,
            IFormattable value => value.ToString(null, CultureInfo.InvariantCulture),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    /// <summary>
    /// Whether the trigger sets <c>webhookSecret</c> to nothing, most often because the setting it is read from is missing.
    /// Such a trigger was meant to be protected, and there is nothing to compare a caller's key with.
    /// </summary>
    /// <param name="inputs">What <see cref="Read"/> returned.</param>
    /// <param name="gatesRun">Whether signatures are checked at all: not in <see cref="WebhookEnforcementMode.Off"/>, and not on a host without <c>AddFlowDashboard</c>.</param>
    /// <param name="hostVerifiers">The schemes that a verifier of the host checks, if there are any.</param>
    /// <returns>
    /// Where the gates run, <see langword="false"/> also for a trigger that does not need the secret: it has a <c>webhookHmacKey</c> and its
    /// scheme, or a verifier of the host, which can do without a key in the inputs (KMS, asymmetric keys).
    /// </returns>
    /// <remarks>Where they do not run, the secret is the only thing that protects a webhook, whatever stands beside it.</remarks>
    public static bool HasSecretWithoutValue(IReadOnlyDictionary<string, object?> inputs, bool gatesRun, WebhookCustomVerifierRegistry? hostVerifiers)
        => inputs.ContainsKey(Secret) && GetText(inputs, Secret) is null
            && !(gatesRun && ((NamesScheme(inputs) && GetText(inputs, HmacKey) is not null) || IsCheckedByHost(inputs, hostVerifiers)));

    /// <summary>
    /// Whether the trigger has a key that is only used to check signatures, and no scheme that says how. No signature is
    /// checked then, and <c>webhookHmacKey</c> alone protects nothing.
    /// </summary>
    /// <param name="inputs">What <see cref="Read"/> returned.</param>
    /// <returns>
    /// <see langword="false"/> when the scheme is <c>None</c>, which is how a trigger says that it is not signed, or when a
    /// <c>webhookSecret</c> protects it.
    /// </returns>
    public static bool HasKeyWithoutScheme(IReadOnlyDictionary<string, object?> inputs)
        => GetText(inputs, Scheme) is null && GetText(inputs, Secret) is null && KeyWithoutScheme(inputs) is not null;

    /// <summary>Says what is wrong with the keys of a trigger.</summary>
    /// <param name="inputs">What <see cref="Read"/> returned.</param>
    /// <param name="checksSignatures">Whether signatures are checked at all: not in <see cref="WebhookEnforcementMode.Off"/>, and not on a host without <c>AddFlowDashboard</c>.</param>
    /// <param name="hostVerifiers">The schemes that a verifier of the host checks, if there are any.</param>
    /// <returns>The end of a sentence that starts with the trigger, without any key in it; <see langword="null"/> when all is well.</returns>
    public static string? DescribeUncheckedKey(IReadOnlyDictionary<string, object?> inputs, bool checksSignatures, WebhookCustomVerifierRegistry? hostVerifiers)
    {
        if (HasSecretWithoutValue(inputs, checksSignatures, hostVerifiers))
        {
            return $"sets {Secret} to nothing that can be a key: it is empty, or not a text. Is the setting that it is read from missing? "
                + (NamesScheme(inputs) && !checksSignatures
                    ? $"Signatures are not checked on this host, so without a value everybody could call this webhook. Give {Secret} a value, or set EnforcementMode to Enforce, put the key into {HmacKey} and leave {Secret} out"
                    : NamesScheme(inputs)
                    ? $"The key of a signature belongs into {HmacKey}. Leave {Secret} out then: its value has to come as X-Webhook-Key with every delivery, a signed one too"
                    : "Leave the input out if everybody may call this webhook");
        }

        if (checksSignatures && NamesScheme(inputs) && inputs.ContainsKey(HmacKey) && GetText(inputs, HmacKey) is null
            && GetText(inputs, Secret) is null && !IsCheckedByHost(inputs, hostVerifiers))
        {
            return $"sets {HmacKey} to nothing that can be a key: it is empty, or not a text. Is the setting that it is read from missing? "
                + "No signature can be verified without it";
        }

        return checksSignatures && HasKeyWithoutScheme(inputs)
            ? $"sets {KeyWithoutScheme(inputs)} without {Scheme}, so nothing would check it and everybody could call this webhook. "
                + $"Name the scheme of the sender, or 'None' if its requests are not signed; or use {Secret} for a key that is sent in the X-Webhook-Key header"
            : null;
    }

    /// <summary>The first input of a trigger that only the webhook gates look at: a scheme, a key for signatures, or an IP list.</summary>
    /// <param name="inputs">What <see cref="Read"/> returned.</param>
    /// <returns>The name of the input; <see langword="null"/> for a trigger that relies on no gate, as one with a <c>webhookSecret</c> alone.</returns>
    /// <remarks>Without the gates, or with them in <see cref="WebhookEnforcementMode.Off"/>, the endpoint only looks at <c>webhookSecret</c>.</remarks>
    public static string? FindGateInput(IReadOnlyDictionary<string, object?> inputs)
        => NamesScheme(inputs) ? Scheme
            : HasKeyWithoutScheme(inputs) ? KeyWithoutScheme(inputs)
            : Network.WebhookIpRules.FindInput(inputs);

    // Only what the inputs of a webhook trigger can be: texts, numbers, flags, and lists of them. Anything else stays as it is, and is
    // reported by whoever reads the input.
    private static object? ToPlainValue(JsonElement json) => json.ValueKind switch
    {
        JsonValueKind.String => json.GetString(),
        // As it is written, when it is no whole number: it can be a key, and the limits are read from a text as well.
        JsonValueKind.Number => json.TryGetInt64(out var whole) ? whole : json.GetRawText(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Array => json.EnumerateArray().Select(ToPlainValue).ToList(),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => json,
    };

    private static string? KeyWithoutScheme(IReadOnlyDictionary<string, object?> inputs)
        => inputs.ContainsKey(HmacKey) ? HmacKey
            : GetText(inputs, "webhookHmacKeyPrevious") is not null ? "webhookHmacKeyPrevious"
            : GetText(inputs, "webhookSecretPrevious") is not null ? "webhookSecretPrevious"
            : null;

    private static bool IsCheckedByHost(IReadOnlyDictionary<string, object?> inputs, WebhookCustomVerifierRegistry? hostVerifiers)
        => hostVerifiers is not null && GetText(inputs, Scheme) is { } scheme && hostVerifiers.Contains(scheme);

    private static bool NamesScheme(IReadOnlyDictionary<string, object?> inputs)
        // Not GetText: a value that is no text names no scheme that can be verified, and that is not "no scheme".
        => inputs.GetValueOrDefault(Scheme)?.ToString() is { } scheme && !string.IsNullOrWhiteSpace(scheme)
            && !string.Equals(scheme.Trim(), nameof(WebhookSignatureScheme.None), StringComparison.OrdinalIgnoreCase);
}
