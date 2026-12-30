using FlowOrchestrator.Dashboard.Webhooks.Signature;

namespace FlowOrchestrator.Dashboard.UnitTests.Signature;

/// <summary>Vector tests for Twilio (SHA-1 base64 over <c>{url}{sortedForm}</c>).</summary>
public sealed class TwilioVectorTests
{
    private static readonly WebhookSignatureSpec _spec =
        PartnerSchemeRegistry.TryGet(WebhookSignatureScheme.Twilio)!;

    [Fact]
    public void Verify_succeeds_with_url_and_sorted_form_fields()
    {
        // Arrange
        const string key = "AuthToken123";
        const string url = "https://example.com/twilio/webhook";
        var fields = new Dictionary<string, string>
        {
            ["From"] = "+15551234567",
            ["To"] = "+15557654321",
            ["Body"] = "Hello",
        };
        // Twilio composes signed payload as URL + sorted-by-key concat of "{key}{value}".
        var sorted = string.Concat(fields.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                                          .Select(kv => kv.Key + kv.Value));
        var payload = System.Text.Encoding.UTF8.GetBytes(url + sorted);
        var digest = SignatureTestHelper.Hmac(HmacAlgorithm.Sha1, key, payload);
        var ctx = SignatureTestHelper.Context(_spec, Array.Empty<byte>(),
            new Dictionary<string, string> { ["X-Twilio-Signature"] = SignatureTestHelper.ToBase64(digest) },
            key, absoluteUrl: url, formFields: fields, allowLegacySha1: true);
        var verifier = new HmacSignatureVerifier();

        // Act
        var result = verifier.Verify(ctx);

        // Assert
        Assert.True(result.IsValid);
    }

    [Fact]
    public void Verify_rejects_when_url_missing()
    {
        // Arrange
        var ctx = SignatureTestHelper.Context(_spec, Array.Empty<byte>(),
            new Dictionary<string, string> { ["X-Twilio-Signature"] = "Y29tcHV0ZWQ=" },
            "key", formFields: new Dictionary<string, string>(), allowLegacySha1: true);
        var verifier = new HmacSignatureVerifier();

        // Act
        var result = verifier.Verify(ctx);

        // Assert
        Assert.False(result.IsValid);
        Assert.Equal(WebhookSignatureFailureReason.AbsoluteUrlRequired, result.Reason);
    }

    private const string Key = "AuthToken123";
    private const string Url = "https://example.com/twilio/webhook";
    private const string JsonBody = """{"status":"delivered"}""";
    private static readonly string _hash = SignatureTestHelper.ToHex(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(JsonBody)));

    private static readonly string _account = "AC" + new string('a', 32);

    /// <summary>A context whose signature is right for the URL and the fields, whatever the body is.</summary>
    private static WebhookSignatureContext Signed(string url, string body, Dictionary<string, string>? fields, string? previous = null)
    {
        var text = url + string.Concat((fields ?? []).OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + kv.Value));
        var digest = SignatureTestHelper.Hmac(HmacAlgorithm.Sha1, previous ?? Key, System.Text.Encoding.UTF8.GetBytes(text));
        return SignatureTestHelper.Context(_spec, System.Text.Encoding.UTF8.GetBytes(body),
            new Dictionary<string, string> { ["X-Twilio-Signature"] = SignatureTestHelper.ToBase64(digest) },
            Key, previous, absoluteUrl: url, formFields: fields, allowLegacySha1: true);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("AuthTokenOld")]
    public void Verify_accepts_what_the_signature_covers(string? previousKey)
    {
        // Arrange
        var verifier = new HmacSignatureVerifier();
        WebhookSignatureContext[] covered =
        [
            Signed($"{Url}?bodySHA256={_hash}", JsonBody, fields: null, previousKey),
            Signed($"{Url}?bodySHA256={_hash}&bodySHA256={_hash}", JsonBody, fields: [], previousKey),
            Signed(Url, "Body=Hello&From=%2B1555", new() { ["Body"] = "Hello", ["From"] = "+1555" }, previousKey),
            Signed($"{Url}?tenant=7", "Body=Hello", new() { ["Body"] = "Hello" }, previousKey),
            // The words alone are no hash: a message may speak of them.
            Signed(Url, "Body=bodySHA256%3Dnone", new() { ["Body"] = "bodySHA256=none" }, previousKey),
            // The account as a parameter of the URL, which has an equals sign, is no field of a form.
            Signed($"{Url}?bodySHA256={_hash}&AccountSid={_account}", JsonBody, fields: null, previousKey),
            Signed($"{Url}?page=AccountSidAC&bodySHA256={_hash}", JsonBody, fields: null, previousKey),
            // Nothing is there that could be left out.
            Signed(Url, "", fields: null, previousKey),
            Signed(Url, "", fields: [], previousKey),
        ];

        // Act
        var results = covered.Select(verifier.Verify).ToList();

        // Assert
        Assert.All(results, result => Assert.Equal((true, previousKey is not null), (result.IsValid, result.UsedRotationKey)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("AuthTokenOld")]
    public void Verify_rejects_a_body_that_the_signature_does_not_cover(string? previousKey)
    {
        // Arrange - every signature is right for its URL and fields.
        var verifier = new HmacSignatureVerifier();
        WebhookSignatureContext[] uncovered =
        [
            Signed($"{Url}?bodySHA256={_hash}", """{"status":"failed"}""", fields: null, previousKey),
            Signed(Url, JsonBody, fields: null, previousKey),
            // No fields: whoever calls the verifier may say so with an empty list as well.
            Signed(Url, JsonBody, fields: [], previousKey),
            // A form without fields adds nothing to the signed text of a URL that somebody has seen.
            Signed($"{Url}?bodySHA256={_hash}", "&", fields: [], previousKey),
            Signed($"{Url}?bodySHA256={_hash}", "", fields: [], previousKey),
            // The text has no separators: the end of a signed URL can be moved into a field, and the signature stays right.
            Signed(Url, $"%3FbodySHA256%3D={_hash}", new() { ["?bodySHA256="] = _hash }, previousKey),
            Signed(Url, $"%3FbodySHA256={_hash}", new() { ["?bodySHA256"] = "=" + _hash }, previousKey),
            Signed($"{Url}?tenant=7", $"%26bodySHA256%3D={_hash}", new() { ["&bodySHA256="] = _hash }, previousKey),
            Signed($"{Url}?bodySHA25", $"6%3D={_hash}", new() { ["6="] = _hash }, previousKey),
            Signed(Url, $"%3FbodySHA256%3D{_hash[..10]}={_hash[10..]}", new() { ["?bodySHA256=" + _hash[..10]] = _hash[10..] }, previousKey),
            // The other way round: the fields of a signed message moved into the URL. The sender chose its text, and so the hash in it.
            Signed($"{Url}?tenant=7AccountSid{_account}Body&bodySHA256={_hash}&From+1555", JsonBody, fields: null, previousKey),
            Signed($"{Url}?tenant=7AccountSid{_account}BodyHelloFrom+1555", "", fields: null, previousKey),
            Signed($"{Url}?tenant=7AccountSid{_account}", "Body=Hello", new() { ["Body"] = "Hello" }, previousKey),
            Signed($"{Url}/AccountSid{_account}BodyHello", "", fields: [], previousKey),
        ];

        // Act
        var results = uncovered.Select(verifier.Verify).ToList();

        // Assert
        Assert.All(results, result => Assert.Equal((false, WebhookSignatureFailureReason.DigestMismatch), (result.IsValid, result.Reason)));
    }
}
