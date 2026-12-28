using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.Dashboard.Webhooks;
using FlowOrchestrator.Dashboard.Webhooks.Signature;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Dashboard.Tests;

/// <summary>What <c>webhook-hardening.md</c> promises about the gates, sent through the endpoint.</summary>
/// <remarks>Each test owns its server (<c>using var</c>) so NSubstitute arrangements never leak across tests.</remarks>
public sealed class WebhookDocumentedGateTests
{
    private const string Key = "a-key-for-the-tests";

    private sealed class Log : ILoggerProvider, ILogger
    {
        public List<(int Id, string Text)> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines)
            {
                Lines.Add((eventId.Id, formatter(state, exception)));
            }
        }

        public void Dispose()
        {
        }
    }

    private static IFlowDefinition Flow(params (string Name, object? Value)[] inputs)
    {
        var id = Guid.NewGuid();
        var flow = Substitute.For<IFlowDefinition>();
        flow.Id.Returns(id);
        var all = new Dictionary<string, object?> { ["webhookSlug"] = "orders" };
        foreach (var (name, value) in inputs)
            all[name] = value;
        flow.Manifest.Returns(new FlowManifest { Triggers = new FlowTriggerCollection { ["webhook"] = new TriggerMetadata { Type = TriggerType.Webhook, Inputs = all } } });
        return flow;
    }

    private static DashboardTestServer Server(IFlowDefinition flow, WebhookEnforcementMode mode, Action<IServiceCollection>? more = null, bool isEnabled = true)
    {
        var id = flow.Id;
        var server = DashboardTestServer.WithServices(s =>
        {
            s.AddSingleton(new FlowRegistry([flow]));
            s.AddFlowDashboard(o => o.UseWebhookSecurity(w => w.UseEnforcementMode(mode).UseForwardedHeaders(depth: 1).UseMaxBodyBytes(200)));
            more?.Invoke(s);
        });
        server.Flows = new FlowRegistry([flow]);
        server.FlowStore.GetByIdAsync(id).Returns(new FlowDefinitionRecord { Id = id, IsEnabled = isEnabled });
        return server;
    }

    private static string Hex(string content) => Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Key), Encoding.UTF8.GetBytes(content)));

    private static async Task<HttpStatusCode> SendAsync(DashboardTestServer server, string body, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/flows/api/webhook/orders") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        foreach (var (name, value) in headers)
            request.Headers.TryAddWithoutValidation(name, value);
        using var response = await server.Client.SendAsync(request);
        return response.StatusCode;
    }

    [Theory]
    [InlineData("webhookReplayToleranceSeconds", 300)]
    [InlineData("webhookIpAllowList", "203.0.113.0/24")]
    [InlineData("webhookRateLimitPermitsPerSecond", 1)]
    public async Task Audit_accepts_a_signed_delivery_that_another_gate_objects_to_also_with_the_key_in_webhookSecret(string gate, object value)
    {
        // Arrange - the same body twice within a second, from an address that is not on the list: a replay, a miss, and one too many.
        var body = $$"""{"at":{{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}}}""";
        using var server = Server(Flow(("webhookSecret", Key), ("webhookSignatureScheme", "GitHub"), (gate, value)), WebhookEnforcementMode.Audit);
        (string, string)[] headers = [("X-Hub-Signature-256", "sha256=" + Hex(body)), ("X-Forwarded-For", "198.51.100.9"), ("X-Webhook-Timestamp", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture))];

        // Act
        var statuses = new[] { await SendAsync(server, body, headers), await SendAsync(server, body, headers) };

        // Assert - Audit is for a dry run: it records what Enforce would refuse.
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK], statuses);
        var log = await server.Services.GetRequiredService<IWebhookRejectionStore>().QueryAsync(new WebhookRejectionQuery(null, null, null, IncludeAccepted: false, IncludeRejected: true, Skip: 0, Take: 10));
        Assert.NotEmpty(log.Items);
    }

    [Fact]
    public async Task Audit_still_needs_the_key_of_a_delivery_whose_signature_is_wrong()
    {
        // Arrange - the shared secret is checked in every mode.
        using var server = Server(Flow(("webhookSecret", Key), ("webhookSignatureScheme", "GitHub"), ("webhookIpAllowList", "203.0.113.0/24")), WebhookEnforcementMode.Audit);

        // Act
        var status = await SendAsync(server, "{}", ("X-Hub-Signature-256", "sha256=" + Hex("other")), ("X-Forwarded-For", "198.51.100.9"));

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    public async Task Custom_scheme_reads_the_timestamp_header_that_it_names(bool? required)
    {
        // Arrange
        const string body = """{"a":1}""";
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        using var server = Server(
            Flow(
                ("webhookHmacKey", Key), ("webhookSignatureScheme", "Custom"), ("webhookSignatureHeader", "X-Sig"), ("webhookSignedPayloadStrategy", "TimestampDotBody"),
                ("webhookTimestampHeader", "X-Ts"), ("webhookRequireTimestamp", required)),
            WebhookEnforcementMode.Enforce);

        // Act
        var genuine = await SendAsync(server, body, ("X-Sig", Hex($"{timestamp}.{body}")), ("X-Ts", timestamp));
        var otherTime = await SendAsync(server, body, ("X-Sig", Hex($"{timestamp}.{body}")), ("X-Ts", "1700000000"));
        var withoutTime = await SendAsync(server, body, ("X-Sig", Hex($"{timestamp}.{body}")));

        // Assert
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized), (genuine, otherTime, withoutTime));
    }

    private sealed class YesVerifier : IWebhookSignatureVerifier
    {
        public WebhookSignatureResult Verify(WebhookSignatureContext context) => WebhookSignatureResult.Success;
    }

    [Theory]
    [InlineData("AcmeCorp")]
    [InlineData("acmecorp")]
    [InlineData("ACMECORP")]
    public async Task Verifier_of_the_host_is_found_in_any_case(string scheme)
    {
        // Arrange
        using var server = Server(Flow(("webhookSignatureScheme", scheme)), WebhookEnforcementMode.Enforce, s => s.AddWebhookSignatureVerifier<YesVerifier>("AcmeCorp"));

        // Act
        var status = await SendAsync(server, "{}");

        // Assert
        Assert.Equal(HttpStatusCode.OK, status);
    }

    public static TheoryData<string, object> UnreadableNumbers() => new()
    {
        { "webhookReplayToleranceSeconds", "5m" },
        { "webhookReplayToleranceSeconds", 0.5 },
        { "webhookReplayToleranceSeconds", TimeSpan.FromMinutes(5) },
        { "webhookRateLimitPermitsPerSecond", "ten" },
        { "webhookRateLimitPermitsPerSecond", -1 },
        { "webhookRateLimitBurstSize", "many" },
        { "webhookRateLimitPerIp", "yes" },
    };

    [Theory]
    [MemberData(nameof(UnreadableNumbers))]
    public void Limit_that_cannot_be_read_stops_the_host(string name, object value)
    {
        // Arrange - it used to be ignored, which left the endpoint without the protection.
        var flow = Flow((name, value));

        // Act
        var ex = Record.Exception(() => { using var server = Server(flow, WebhookEnforcementMode.Enforce); });

        // Assert
        Assert.Contains(name, Assert.IsType<InvalidOperationException>(ex).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Limits_are_read_in_every_form_that_configuration_has()
    {
        // Arrange - appsettings.json gives texts, a manifest in code may use any number.
        var perIp = Flow(("webhookReplayToleranceSeconds", 0m), ("webhookRateLimitPermitsPerSecond", "1"), ("webhookRateLimitBurstSize", 1L), ("webhookRateLimitPerIp", "true"));
        using var server = Server(perIp, WebhookEnforcementMode.Enforce);

        // Act - each address has a budget of its own.
        var first = await SendAsync(server, "{}", ("X-Forwarded-For", "203.0.113.1"));
        var second = await SendAsync(server, "{}", ("X-Forwarded-For", "203.0.113.2"));

        // Assert
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (first, second));
    }

    [Fact]
    public async Task Deliveries_that_are_turned_away_early_leave_a_trace()
    {
        // Arrange
        var log = new Log();
        void AddLog(IServiceCollection s) => s.AddLogging(b => b.AddProvider(log));
        using var disabled = Server(Flow(), WebhookEnforcementMode.Enforce, AddLog, isEnabled: false);
        using var enabled = Server(Flow(), WebhookEnforcementMode.Enforce, AddLog);

        // Act
        var toDisabledFlow = await SendAsync(disabled, "{}");
        var tooLarge = await SendAsync(enabled, new string(' ', 500));

        // Assert
        Assert.Equal((HttpStatusCode.Forbidden, HttpStatusCode.RequestEntityTooLarge), (toDisabledFlow, tooLarge));
        Assert.Contains(log.Lines, l => l.Id == 4016);
        Assert.Contains(log.Lines, l => l.Id == 4004);
    }

    [Fact]
    public void MapFlowDashboard_without_AddFlowDashboard_says_what_is_missing()
    {
        // Arrange - the dashboard came up, without a gate for the webhooks and without Basic Auth.
        var app = WebApplication.CreateBuilder().Build();

        // Act
        var ex = Record.Exception(() => app.MapFlowDashboard());

        // Assert
        Assert.Contains("AddFlowDashboard", Assert.IsType<InvalidOperationException>(ex).Message, StringComparison.Ordinal);
    }
}
