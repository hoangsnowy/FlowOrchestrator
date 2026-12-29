using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.Dashboard.Webhooks;
using Microsoft.Extensions.DependencyInjection;

namespace FlowOrchestrator.Dashboard.Tests;

/// <summary>
/// Twilio signs the URL and the fields of a form. For a JSON body it puts the hash of the body into the URL as
/// <c>bodySHA256</c>, and only a comparison with that hash tells the genuine body from any other one.
/// </summary>
/// <remarks>Each test owns its server (<c>using var</c>) so NSubstitute arrangements never leak across tests.</remarks>
public sealed class WebhookTwilioBodyTests
{
    private const string Path = "/flows/api/webhook/orders";
    private const string Key = "twilio-auth-token";
    private const string OldKey = "twilio-auth-token-of-last-year";
    private const string Body = """{"status":"delivered"}""";
    private const string OtherBody = """{"status":"failed"}""";
    private static readonly string _account = "AC" + new string('a', 32);
    private static readonly string _hash = HashOf(Body);
    private static readonly string _otherHash = HashOf(OtherBody);

    private static string HashOf(string body) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();

    private static DashboardTestServer ServerWith(WebhookSecuritySetup setup, params (string Name, object? Value)[] signature)
    {
        var id = Guid.NewGuid();
        var inputs = new Dictionary<string, object?> { ["webhookSlug"] = "orders", ["webhookHmacKey"] = Key };
        foreach (var (name, value) in signature)
            inputs[name] = value;
        var flow = Substitute.For<IFlowDefinition>();
        flow.Id.Returns(id);
        flow.Manifest.Returns(new FlowManifest
        {
            Triggers = new FlowTriggerCollection { ["webhook"] = new TriggerMetadata { Type = TriggerType.Webhook, Inputs = inputs } },
        });
        var server = DashboardTestServer.WithServices(s => s.AddFlowDashboard(o => o.UseWebhookSecurity(w => setup(w))));
        server.FlowRepository.GetAllFlowsAsync().Returns(new[] { flow });
        server.FlowStore.GetByIdAsync(id).Returns(new FlowDefinitionRecord { Id = id, IsEnabled = true });
        return server;
    }

    private delegate void WebhookSecuritySetup(WebhookSecurityOptionsBuilder security);

    private static DashboardTestServer TwilioServer(WebhookEnforcementMode mode = WebhookEnforcementMode.Enforce)
        => ServerWith(w => w.UseEnforcementMode(mode).AllowLegacySha1(), ("webhookSignatureScheme", "Twilio"), ("webhookHmacKeyPrevious", OldKey));

    /// <summary>Sends a request whose signature is right for its URL and <paramref name="signedFields"/>, whatever its body is.</summary>
    private static Task<HttpStatusCode> DeliverAsync(DashboardTestServer server, string query, string body, string? type = "application/json", string signedFields = "", string key = Key)
        => SendAsync(server, query, body, type, "X-Twilio-Signature", Convert.ToBase64String(HMACSHA1.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(UrlOf(server, query) + signedFields))));

    private static string UrlOf(DashboardTestServer server, string query) => server.Client.BaseAddress!.ToString().TrimEnd('/') + Path + query;

    private static async Task<HttpStatusCode> SendAsync(DashboardTestServer server, string query, string body, string? type, string header, string signature)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Path + query) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)) };
        request.Content.Headers.ContentType = type is null ? null : new MediaTypeHeaderValue(type);
        request.Headers.Add(header, signature);
        using var response = await server.Client.SendAsync(request);
        return response.StatusCode;
    }

    private static Task AssertStartedAsync(DashboardTestServer server, int runs)
        => server.FlowOrchestrator.Received(runs).TriggerAsync(Arg.Any<ITriggerContext>(), Arg.Any<CancellationToken>()).AsTask();

    public static TheoryData<string, string> GenuineDeliveries() => new()
    {
        { $"?bodySHA256={_hash}", Body },
        { $"?tenant=7&bodySHA256={_hash}", Body },
        { $"?bodySHA256={_hash.ToUpperInvariant()}", Body },
        // Twilio has been seen to send the hash twice, with parameters after it: github.com/twilio/twilio-php/issues/861.
        { $"?bodySHA256={_hash}&bodySHA256={_hash}&AccountSid={_account}&Status=pending-review&FailureReason=", Body },
        // Nothing is in the body, so there is nothing that the signature of the URL leaves out.
        { "", "" },
        { "?tenant=7", "" },
    };

    [Theory]
    [MemberData(nameof(GenuineDeliveries))]
    public async Task Body_ThatTheSignedUrlHasTheHashOf_IsAccepted(string query, string body)
    {
        // Arrange
        using var server = TwilioServer();

        // Act
        var statuses = new[] { await DeliverAsync(server, query, body), await DeliverAsync(server, query, body, key: OldKey) };

        // Assert
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK], statuses);
        await AssertStartedAsync(server, 2);
    }

    public static TheoryData<string, string> OtherDeliveries() => new()
    {
        // Somebody has seen a signed request, and sends its URL and signature with another body, or with none.
        { $"?bodySHA256={_hash}", OtherBody },
        { $"?tenant=7&bodySHA256={_hash}", OtherBody },
        { $"?bodySHA256={_hash}&bodySHA256={_hash}", OtherBody },
        { $"?bodySHA256={_hash}", Body + " " },
        { $"?bodySHA256={_hash}", "" },
        // The signature says nothing about the body.
        { "", Body },
        { "?tenant=7", Body },
        // The signature of a message, whose fields are signed without separators, with the fields moved into the URL. The sender of the message chose its text.
        { $"?tenant=7AccountSid{_account}ApiVersion2010-04-01Body&bodySHA256={_otherHash}&From+15551234567", OtherBody },
        { $"?tenant=7AccountSid{_account}ApiVersion2010-04-01BodyHelloFrom+15551234567", "" },
        // It is not clear which hash counts, or it is none.
        { $"?bodySHA256={_hash}&bodySHA256={_otherHash}", Body },
        { $"?bodySHA256={_hash}&bodySHA256={_otherHash}", OtherBody },
        { $"?bodySHA256={_hash}&BODYSHA256={_otherHash}", Body },
        { "?bodySHA256=", Body },
        { "?bodySHA256", Body },
        { "?bodySHA256=", "" },
        { $"?bodySHA256={_hash[..63]}", Body },
        { $"?bodySHA256={_hash}0", Body },
    };

    [Theory]
    [MemberData(nameof(OtherDeliveries))]
    public async Task Body_ThatTheSignedUrlDoesNotCover_IsRefused(string query, string body)
    {
        // Arrange - both keys, because during a rotation a signature with the previous one counts as well.
        using var server = TwilioServer();

        // Act
        var statuses = new[] { await DeliverAsync(server, query, body), await DeliverAsync(server, query, body, key: OldKey) };

        // Assert
        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized], statuses);
        await AssertStartedAsync(server, 0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("text/plain")]
    [InlineData("application/octet-stream")]
    [InlineData("application/x-www-form-urlencoded")]
    public async Task OtherBody_IsRefused_WhateverItSaysThatItIs(string? contentType)
    {
        // Arrange - the endpoint reads JSON out of every body, so the type must not decide whether the hash is compared.
        using var server = TwilioServer();

        // Act
        var statuses = new[] { await DeliverAsync(server, $"?bodySHA256={_hash}", OtherBody, contentType), await DeliverAsync(server, "", OtherBody, contentType) };

        // Assert
        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized], statuses);
        await AssertStartedAsync(server, 0);
    }

    [Fact]
    public async Task Body_ThatTheSignedUrlDoesNotCover_InAuditMode_IsRecordedAndAccepted()
    {
        // Arrange - Audit never blocks what a gate finds, by definition.
        using var server = TwilioServer(WebhookEnforcementMode.Audit);

        // Act
        var status = await DeliverAsync(server, $"?bodySHA256={_hash}", OtherBody);

        // Assert
        Assert.Equal(HttpStatusCode.OK, status);
        await AssertStartedAsync(server, 1);
        var row = Assert.Single((await server.Services.GetRequiredService<IWebhookRejectionStore>()
            .QueryAsync(new WebhookRejectionQuery(null, null, null, IncludeAccepted: true, IncludeRejected: true, Skip: 0, Take: 50))).Items);
        Assert.Equal(("DigestMismatch", false), (row.Reason, row.IsAccepted));
    }

    [Fact]
    public async Task CustomScheme_ThatSignsUrlAndForm_ComparesTheHashToo()
    {
        // Arrange - nothing in it is as Twilio has it, except what is signed.
        using var server = ServerWith(w => w.UseEnforcementMode(WebhookEnforcementMode.Enforce),
            ("webhookSignatureScheme", "Custom"), ("webhookSignatureHeader", "X-Events-Signature"), ("webhookSignatureAlgorithm", "sha256"),
            ("webhookSignedPayloadStrategy", "UrlPlusSortedForm"));
        Task<HttpStatusCode> Deliver(string query, string body) => SendAsync(server, query, body, "application/json", "X-Events-Signature",
            Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Key), Encoding.UTF8.GetBytes(UrlOf(server, query)))).ToLowerInvariant());

        // Act
        var genuine = await Deliver($"?bodySHA256={_hash}", Body);
        var other = await Deliver($"?bodySHA256={_hash}", OtherBody);
        var withoutHash = await Deliver("", Body);

        // Assert
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized), (genuine, other, withoutHash));
    }

    [Fact]
    public async Task Form_IsNotReadBy1x_AsTheDocumentationSays()
    {
        // Arrange - a message as Twilio sends it, with the right signature. Version 2 reads it.
        using var server = TwilioServer();

        // Act
        var status = await DeliverAsync(server, "", "Body=Hello&From=%2B15551234567", "application/x-www-form-urlencoded", signedFields: "BodyHelloFrom+15551234567");

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, status);
        await AssertStartedAsync(server, 0);
    }
}
