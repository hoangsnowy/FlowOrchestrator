using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.Dashboard.Webhooks;
using FlowOrchestrator.Dashboard.Webhooks.Network;
using FlowOrchestrator.Dashboard.Webhooks.Signature;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Dashboard.Tests;

/// <summary>What <c>webhook-hardening.md</c> promises about the gates, sent through the endpoint.</summary>
/// <remarks>Each test owns its server (<c>using var</c>) so NSubstitute arrangements never leak across tests.</remarks>
public sealed class WebhookDocumentedGateTests
{
    private const string Key = "a-key-for-the-tests";

    private sealed class Log : ILoggerProvider, ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(int Id, string Text)> _lines = new();

        // A copy: the host goes on logging, for example the end of a request, while a test reads.
        public IReadOnlyList<(int Id, string Text)> Lines => [.. _lines];

        public Action<int>? OnLine { get; init; }

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            _lines.Enqueue((eventId.Id, formatter(state, exception)));
            OnLine?.Invoke(eventId.Id);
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
    [InlineData("webhookRateLimitPermitsPerSecond", 0.001)]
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
        { "webhookRateLimitPermitsPerSecond", double.NaN },
        { "webhookReplayToleranceSeconds", -1 },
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
    public async Task Deliveries_that_are_turned_away_early_are_all_counted_and_logged_once_a_minute()
    {
        // Arrange - nothing limits these requests, so a line for each would let everybody fill the log.
        var log = new Log();
        var flow = Flow();
        var flowId = flow.Id.ToString();
        var counted = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) => { if (instrument.Name is "webhook_received_total" or "webhook_rejected_total") l.EnableMeasurementEvents(instrument); };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            var all = tags.ToArray().ToDictionary(t => t.Key, t => t.Value?.ToString());
            if (all["flow"] == flowId)
                counted.Add($"{instrument.Name}:{all.GetValueOrDefault("reason") ?? all.GetValueOrDefault("result")}");
        });
        listener.Start();
        using var server = Server(flow, WebhookEnforcementMode.Enforce, s => s.AddLogging(b => b.AddProvider(log)).AddSingleton<FlowOrchestratorTelemetry>(), isEnabled: false);

        // Act
        for (var i = 0; i < 3; i++)
            await SendAsync(server, "{}");

        // Assert
        Assert.Single(log.Lines, l => l.Id == 4016);
        Assert.Equal(["webhook_received_total:rejected 3", "webhook_rejected_total:flow_disabled 3"], counted.GroupBy(c => c).Select(c => $"{c.Key} {c.Count()}").Order());
    }

    public static TheoryData<string, object?, string, object?> LimitsThatAreOff() => new()
    {
        { "webhookRateLimitPermitsPerSecond", 0, "webhookRateLimitBurstSize", 0 },
        { "webhookRateLimitPermitsPerSecond", -1, "webhookRateLimitBurstSize", null },
        { "webhookRateLimitPermitsPerSecond", "", "webhookRateLimitBurstSize", " " },
        { "webhookReplayToleranceSeconds", "", "webhookRateLimitPerIp", "" },
        { "webhookRateLimitPermitsPerSecond", double.PositiveInfinity, "webhookRateLimitPerIp", 0 },
        { "webhookRateLimitPermitsPerSecond", 5, "webhookRateLimitBurstSize", 2.5m },
    };

    [Theory]
    [MemberData(nameof(LimitsThatAreOff))]
    public async Task Limit_that_was_always_read_as_off_or_not_set_does_not_stop_the_host(string first, object? a, string second, object? b)
    {
        // Arrange
        using var server = Server(Flow((first, a), (second, b)), WebhookEnforcementMode.Enforce);

        // Act
        var status = await SendAsync(server, "{}");

        // Assert
        Assert.Equal(HttpStatusCode.OK, status);
    }

    [Fact]
    public async Task Off_mode_does_not_look_at_limits()
    {
        // Arrange
        using var server = Server(Flow(("webhookReplayToleranceSeconds", "5m"), ("webhookRateLimitPerIp", "yes")), WebhookEnforcementMode.Off);

        // Act
        var status = await SendAsync(server, "{}");

        // Assert
        Assert.Equal(HttpStatusCode.OK, status);
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData("5m")]
    public async Task Tolerance_that_the_startup_check_has_not_seen_leaves_that_of_the_host_in_force(object tolerance)
    {
        // Arrange - the registry is filled after the dashboard was mapped.
        var log = new Log();
        using var server = DashboardTestServer.WithServices(s =>
        {
            s.AddLogging(b => b.AddProvider(log));
            s.AddFlowDashboard(o => o.UseWebhookSecurity(w => w.UseEnforcementMode(WebhookEnforcementMode.Enforce).UseReplayProtection(300)));
        });
        var flow = Flow(("webhookReplayToleranceSeconds", tolerance));
        server.Flows = new FlowRegistry([flow]);

        // Act - without a timestamp, which the protection of the host asks for.
        var statuses = new[] { await SendAsync(server, "{}"), await SendAsync(server, "{}") };

        // Assert
        Assert.Equal([HttpStatusCode.Conflict, HttpStatusCode.Conflict], statuses);
        var line = Assert.Single(log.Lines, l => l.Id == 4015).Text;
        Assert.Contains("webhookReplayToleranceSeconds", line, StringComparison.Ordinal);
        Assert.EndsWith("the value of the host applies.", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PerIp_and_burst_of_a_trigger_change_the_limit_of_the_host()
    {
        // Arrange - they were ignored without a rate on the trigger.
        void Limit(IServiceCollection s) => s.Configure<FlowDashboardOptions>(o => o.UseWebhookSecurity(w => w.UseRateLimit(0.001, burstSize: 1)));
        using var shared = Server(Flow(), WebhookEnforcementMode.Enforce, Limit);
        using var perIp = Server(Flow(("webhookRateLimitPerIp", true)), WebhookEnforcementMode.Enforce, Limit);
        using var burst = Server(Flow(("webhookRateLimitBurstSize", 2)), WebhookEnforcementMode.Enforce, Limit);
        using var noBurst = Server(Flow(("webhookRateLimitBurstSize", 0)), WebhookEnforcementMode.Enforce, s => s.Configure<FlowDashboardOptions>(o => o.UseWebhookSecurity(w => w.UseRateLimit(0.001, burstSize: 2))));
        // What the trigger does not set stays as the host has it.
        using var perIpWithBurst = Server(Flow(("webhookRateLimitPerIp", true)), WebhookEnforcementMode.Enforce, s => s.Configure<FlowDashboardOptions>(o => o.UseWebhookSecurity(w => w.UseRateLimit(0.001, burstSize: 2))));
        using var burstPerIp = Server(Flow(("webhookRateLimitBurstSize", 1)), WebhookEnforcementMode.Enforce, s => s.Configure<FlowDashboardOptions>(o => o.UseWebhookSecurity(w => w.UseRateLimit(0.001, burstSize: 5, perIp: true))));

        // Act
        async Task<string> SendTwo(DashboardTestServer server, string second = "203.0.113.2") =>
            $"{(int)await SendAsync(server, "{}", ("X-Forwarded-For", "203.0.113.1"))} {(int)await SendAsync(server, "{}", ("X-Forwarded-For", second))}";

        // Assert
        Assert.Equal(("200 429", "200 200", "200 200", "200 200"), (await SendTwo(shared), await SendTwo(perIp), await SendTwo(burst), await SendTwo(noBurst)));
        Assert.Equal(("200 200", "200 200"), (await SendTwo(perIpWithBurst, "203.0.113.1"), await SendTwo(burstPerIp)));
    }

    private sealed class NoVerifier : IWebhookSignatureVerifier
    {
        public WebhookSignatureResult Verify(WebhookSignatureContext context) => WebhookSignatureResult.Failure(WebhookSignatureFailureReason.DigestMismatch);
    }

    [Theory]
    [InlineData("acme", HttpStatusCode.OK)]
    [InlineData("Acme", HttpStatusCode.Unauthorized)]
    public async Task Of_two_verifiers_that_differ_in_case_the_one_that_is_named_decides(string scheme, HttpStatusCode expected)
    {
        // Arrange
        using var server = Server(Flow(("webhookSignatureScheme", scheme)), WebhookEnforcementMode.Enforce, s => s.AddWebhookSignatureVerifier<YesVerifier>("acme").AddWebhookSignatureVerifier<NoVerifier>("Acme"));

        // Act
        var status = await SendAsync(server, "{}");

        // Assert
        Assert.Equal(expected, status);
    }

    private sealed class CountingVerifier(CountingVerifier.Calls calls) : IWebhookSignatureVerifier
    {
        public sealed class Calls
        {
            public int Count;
        }

        public WebhookSignatureResult Verify(WebhookSignatureContext context)
        {
            Interlocked.Increment(ref calls.Count);
            throw new InvalidOperationException("no header");
        }
    }

    [Theory]
    [InlineData(null, HttpStatusCode.OK, 0)]
    [InlineData(Key, HttpStatusCode.Unauthorized, 1)]
    public async Task Audit_does_not_bother_the_verifier_of_the_host_after_an_objection_unless_a_shared_key_depends_on_it(string? secret, HttpStatusCode expected, int calls)
    {
        // Arrange - the verifier may call a key vault, and may throw at a delivery that Enforce would never have shown it.
        var counter = new CountingVerifier.Calls();
        var inputs = new List<(string, object?)> { ("webhookSignatureScheme", "Acme"), ("webhookIpAllowList", "203.0.113.0/24") };
        if (secret is not null)
            inputs.Add(("webhookSecret", secret));
        using var server = Server(Flow([.. inputs]), WebhookEnforcementMode.Audit, s => s.AddSingleton(counter).AddWebhookSignatureVerifier<CountingVerifier>("Acme"));

        // Act
        var status = await SendAsync(server, "{}", ("X-Forwarded-For", "198.51.100.9"));

        // Assert
        Assert.Equal((expected, calls), (status, counter.Count));
    }

    [Fact]
    public void Scoped_delivery_log_of_the_host_does_not_stop_the_start_in_Development()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Services.AddSingleton(new FlowRegistry([])).AddSingleton(Substitute.For<IFlowStore>());
        builder.Services.AddScoped(_ => Substitute.For<IWebhookRejectionStore>());
        builder.Services.AddFlowDashboard();
        builder.Host.UseDefaultServiceProvider(o => (o.ValidateScopes, o.ValidateOnBuild) = (true, false));
        var app = builder.Build();

        // Act
        var ex = Record.Exception(() => app.MapFlowDashboard());

        // Assert
        Assert.Null(ex);
    }

    [Fact]
    public async Task Twilio_signs_the_hash_of_a_body_that_is_no_form()
    {
        // Arrange - for JSON only the URL is signed, and it has the hash of the body. Nothing compared it, so a signature that somebody had seen was good for any body.
        const string body = """{"MessageStatus":"delivered"}""";
        using var server = Server(Flow(("webhookHmacKey", Key), ("webhookSignatureScheme", "Twilio")), WebhookEnforcementMode.Enforce,
            s => s.Configure<FlowDashboardOptions>(o => o.UseWebhookSecurity(w => w.AllowLegacySha1())));
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));

        async Task<HttpStatusCode> SendSignedAsync(string query, string content, string type = "application/json", string? signedFields = null)
        {
            var path = "/flows/api/webhook/orders" + query;
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(content, Encoding.UTF8, type) };
            request.Headers.Add("X-Twilio-Signature", Convert.ToBase64String(HMACSHA1.HashData(Encoding.UTF8.GetBytes(Key), Encoding.UTF8.GetBytes($"{server.Client.BaseAddress!.ToString().TrimEnd('/')}{path}{signedFields ?? (type == "application/json" ? "" : "ab")}"))));
            using var response = await server.Client.SendAsync(request);
            return response.StatusCode;
        }

        // Act
        var genuine = await SendSignedAsync($"?bodySHA256={hash}", body);
        var otherBody = await SendSignedAsync($"?bodySHA256={hash}", body.Replace("delivered", "failed", StringComparison.Ordinal));
        var withoutHash = await SendSignedAsync("", body);
        var otherQuery = await SendSignedAsync("?tenant=7", body);
        var form = await SendSignedAsync("", "a=b", "application/x-www-form-urlencoded");
        var formWithQuery = await SendSignedAsync("?tenant=7", "a=b", "application/x-www-form-urlencoded");
        // Somebody who has seen the signed URL, and sends something that adds nothing to the signed text.
        var nothing = await SendSignedAsync($"?bodySHA256={hash}", "");
        var emptyForm = await SendSignedAsync($"?bodySHA256={hash}", "&", "application/x-www-form-urlencoded", signedFields: "");
        // The hash moved from the signed URL into a form: the signed text is the same.
        var moved = await SendSignedAsync("", $"%3FbodySHA256%3D={hash}", "application/x-www-form-urlencoded", signedFields: $"?bodySHA256={hash}");
        // Twilio has been seen to send the hash twice, with parameters after it: github.com/twilio/twilio-php/issues/861.
        var twice = await SendSignedAsync($"?bodySHA256={hash}&bodySHA256={hash}&AccountSid=AC{hash[..32]}&Status=pending-review", body);
        var twoHashes = await SendSignedAsync($"?bodySHA256={hash}&bodySHA256={new string('0', 64)}", body);
        // The signature of a message, whose fields are signed without separators, with the fields moved into the URL. The sender of the message chose its text.
        var otherHash = Convert.ToHexStringLower(SHA256.HashData("{}"u8));
        var movedFields = await SendSignedAsync($"?tenant=7AccountSidAC{hash[..32]}Body&bodySHA256={otherHash}&From+15551234567", "{}");
        var movedFieldsAlone = await SendSignedAsync($"?tenant=7AccountSidAC{hash[..32]}BodyHelloFrom+15551234567", "");
        var movedInPart = await SendSignedAsync($"?tenant=7AccountSidAC{hash[..32]}", "a=b", "application/x-www-form-urlencoded");
        // JSON is read out of any body, so its type must not decide whether the hash is compared.
        var otherType = await SendSignedAsync($"?bodySHA256={hash}", "{}", "text/plain", signedFields: "");

        // Assert
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK), (genuine, form, formWithQuery, twice));
        Assert.All([otherBody, withoutHash, otherQuery, nothing, emptyForm, moved, movedFields, movedFieldsAlone, movedInPart, twoHashes, otherType], status => Assert.Equal(HttpStatusCode.Unauthorized, status));
    }

    [Fact]
    public async Task Custom_scheme_that_signs_URL_and_form_compares_the_hash_of_the_body_too()
    {
        // Arrange - nothing in it is as Twilio has it, except what is signed.
        const string body = """{"status":"delivered"}""";
        using var server = Server(
            Flow(("webhookHmacKey", Key), ("webhookSignatureScheme", "Custom"), ("webhookSignatureHeader", "X-Sig"), ("webhookSignedPayloadStrategy", "UrlPlusSortedForm")),
            WebhookEnforcementMode.Enforce);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
        async Task<HttpStatusCode> SendSignedAsync(string query, string content)
        {
            var path = "/flows/api/webhook/orders" + query;
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
            request.Headers.Add("X-Sig", Hex(server.Client.BaseAddress!.ToString().TrimEnd('/') + path));
            using var response = await server.Client.SendAsync(request);
            return response.StatusCode;
        }

        // Act
        var genuine = await SendSignedAsync($"?bodySHA256={hash}", body);
        var otherBody = await SendSignedAsync($"?bodySHA256={hash}", "{}");
        var withoutHash = await SendSignedAsync("", body);

        // Assert
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized), (genuine, otherBody, withoutHash));
    }

    private static readonly byte[] _svixKey = Encoding.UTF8.GetBytes("0123456789abcdef01234567");

    private static (string, string)[] SvixHeaders(string body, string id) =>
    [
        ("svix-id", id), ("svix-timestamp", Now), ("svix-signature", "v1a,AAAA v1," + Convert.ToBase64String(HMACSHA256.HashData(_svixKey, Encoding.UTF8.GetBytes($"{id}.{Now}.{body}")))),
    ];

    private static readonly string Now = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Svix_recipes_of_the_documentation_work(bool perTrigger)
    {
        // Arrange - both ways: described in the trigger, and once for the host.
        const string body = """{"type":"user.created"}""";
        var key = "whsec_" + Convert.ToBase64String(_svixKey);
        var flow = perTrigger
            ? Flow(
                ("webhookHmacKey", key), ("webhookHmacKeyEncoding", "Base64"), ("webhookSignatureScheme", "Custom"), ("webhookSignatureHeader", "svix-signature"), ("webhookSignatureEncoding", "Base64"),
                ("webhookSignatureMultiValueDelimiter", " "), ("webhookSignatureKeyValueSeparator", ","), ("webhookSignatureValueKey", "v1"), ("webhookIgnoreMalformedSignatureEntries", true),
                ("webhookMessageIdHeader", "svix-id"), ("webhookTimestampHeader", "svix-timestamp"), ("webhookSignedPayloadStrategy", "MessageIdTimestampBody"), ("webhookReplayToleranceSeconds", 300))
            : Flow(("webhookHmacKey", key), ("webhookSignatureScheme", "Svix"), ("webhookReplayToleranceSeconds", 300));
        using var server = Server(flow, WebhookEnforcementMode.Enforce, s => s.Configure<FlowDashboardOptions>(o => o.UseWebhookSecurity(sec =>
            sec.RegisterScheme("Svix", PartnerSchemeRegistry.TryGet(WebhookSignatureScheme.StandardWebhooks)! with { HeaderName = "svix-signature", TimestampHeaderName = "svix-timestamp", MessageIdHeaderName = "svix-id" }))));

        // Act
        var genuine = await SendAsync(server, body, SvixHeaders(body, "msg_1"));
        var again = await SendAsync(server, body, SvixHeaders(body, "msg_1"));
        var forged = await SendAsync(server, "{}", SvixHeaders(body, "msg_2"));

        // Assert
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Conflict, HttpStatusCode.Unauthorized), (genuine, again, forged));
    }

    [Fact]
    public async Task Lemon_Squeezy_recipe_of_the_documentation_works()
    {
        // Arrange
        const string body = """{"meta":{"event_name":"order_created"}}""";
        using var server = Server(Flow(("webhookHmacKey", Key), ("webhookSignatureScheme", "Custom"), ("webhookSignatureHeader", "X-Signature"), ("webhookReplayToleranceSeconds", 300)), WebhookEnforcementMode.Enforce);

        // Act
        var genuine = await SendAsync(server, body, ("X-Signature", Hex(body)));
        var forged = await SendAsync(server, "{}", ("X-Signature", Hex(body)));

        // Assert
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Unauthorized), (genuine, forged));
    }

    [Fact]
    public async Task Dropbox_handshake_of_the_documentation_stands_beside_the_endpoint()
    {
        // Arrange
        var flow = Flow(("webhookSlug", "dropbox-events"));
        using var server = DashboardTestServer.WithServices(
            s => s.AddFlowDashboard(),
            mapBeside: app => app.MapGet("/flows/api/webhook/dropbox-events", (HttpContext http, string challenge) =>
            {
                http.Response.Headers.XContentTypeOptions = "nosniff";
                return Results.Text(challenge);
            }));
        server.Flows = new FlowRegistry([flow]);
        using var body = new StringContent("{}", Encoding.UTF8, "application/json");

        // Act
        var answer = await server.Client.GetStringAsync("/flows/api/webhook/dropbox-events?challenge=abc");
        using var delivery = await server.Client.PostAsync("/flows/api/webhook/dropbox-events", body);

        // Assert
        Assert.Equal("abc", answer);
        Assert.Equal(HttpStatusCode.OK, delivery.StatusCode);
    }

    [Fact]
    public async Task Versions_of_a_manifest_from_JSON_are_read()
    {
        // Arrange - a list from JSON was ignored, so a signature with another label was accepted.
        const string body = "{}";
        var versions = System.Text.Json.JsonSerializer.SerializeToElement(new[] { "v1" });
        using var server = Server(
            Flow(
                ("webhookHmacKey", Key), ("webhookSignatureScheme", "Custom"), ("webhookSignatureHeader", "X-Sig"), ("webhookSignatureMultiValueDelimiter", ","), ("webhookSignatureKeyValueSeparator", "="),
                ("webhookAcceptedVersions", versions)),
            WebhookEnforcementMode.Enforce);

        // Act
        var accepted = await SendAsync(server, body, ("X-Sig", "v1=" + Hex(body)));
        var other = await SendAsync(server, body, ("X-Sig", "v0=" + Hex(body)));

        // Assert
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Unauthorized), (accepted, other));
    }

    [Fact]
    public async Task Row_of_an_accepted_delivery_that_cannot_be_written_is_reported()
    {
        // Arrange - the caller does not wait for it, so nobody heard of the failure.
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var log = new Log { OnLine = id => { if (id == 4008) reported.TrySetResult(); } };
        var store = Substitute.For<IWebhookRejectionStore>();
        store.WriteAsync(Arg.Any<WebhookRejectionRecord>(), Arg.Any<CancellationToken>()).Returns(ValueTask.FromException(new InvalidOperationException("permission denied")));
        using var server = Server(Flow(), WebhookEnforcementMode.Enforce, s => { s.AddLogging(b => b.AddProvider(log)); s.AddSingleton(store); });

        // Act
        var status = await SendAsync(server, "{}");

        // Assert
        Assert.Equal(HttpStatusCode.OK, status);
        await reported.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void Presets_have_the_addresses_that_the_providers_publish()
    {
        // Arrange - one address from each published list of December 2026 that the presets did not have.
        (string Preset, string Address)[] expected = [("github", "9.234.106.50"), ("stripe", "3.69.109.8"), ("shopify", "23.227.58.10"), ("atlassian", "185.166.140.5"), ("bitbucket", "34.199.54.113")];

        // Act
        var missing = expected.Where(e => !KnownPublisherCidrs.TryGet(e.Preset)!.Any(cidr => IPNetwork.Parse(cidr).Contains(IPAddress.Parse(e.Address))));

        // Assert
        Assert.Empty(missing);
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
