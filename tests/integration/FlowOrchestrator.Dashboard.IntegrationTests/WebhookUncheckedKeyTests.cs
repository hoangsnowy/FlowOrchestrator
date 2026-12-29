using System.Net;
using System.Text;
using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.Dashboard.Webhooks;
using FlowOrchestrator.Dashboard.Webhooks.Signature;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Dashboard.Tests;

/// <summary>
/// A webhook trigger that configures a key which nothing checks must not be open to everybody: an HMAC key without a
/// signature scheme, a secret whose value is missing, or a secret the endpoint could not read. Such a trigger is refused
/// at startup, and its deliveries are refused when a host has not seen the flow at startup.
/// </summary>
/// <remarks>Each test owns its server (<c>using var</c>) so NSubstitute arrangements never leak across tests.</remarks>
public sealed class WebhookUncheckedKeyTests
{
    private const string Key = "key-that-must-not-be-printed-0123";

    private static JsonElement Json(string text) => JsonSerializer.SerializeToElement(text);

    private static IFlowDefinition WebhookFlow(params (string Name, object? Value)[] inputs)
    {
        var id = Guid.NewGuid();
        var flow = Substitute.For<IFlowDefinition>();
        flow.Id.Returns(id);
        var all = new Dictionary<string, object?> { ["webhookSlug"] = "orders" };
        foreach (var (name, value) in inputs)
            all[name] = value;
        flow.Manifest.Returns(new FlowManifest
        {
            Triggers = new FlowTriggerCollection { ["webhook"] = new TriggerMetadata { Type = TriggerType.Webhook, Inputs = all } },
        });
        return flow;
    }

    private static IFlowRepository Repository(IFlowDefinition flow)
    {
        var repository = Substitute.For<IFlowRepository>();
        repository.GetAllFlowsAsync().Returns(new ValueTask<IReadOnlyList<IFlowDefinition>>([flow]));
        return repository;
    }

    // The flow is registered after the dashboard is mapped, so the startup check has not seen it: only the request can refuse.
    private static DashboardTestServer ServerWith(WebhookEnforcementMode mode, IFlowDefinition flow, WebhookLogs? logs = null)
    {
        var server = DashboardTestServer.WithServices(s =>
        {
            if (logs is not null)
                s.AddSingleton<ILoggerProvider>(logs);
            s.AddFlowDashboard(o => o.UseWebhookSecurity(w => w.UseEnforcementMode(mode)));
        });
        var id = flow.Id;
        server.FlowRepository.GetAllFlowsAsync().Returns(new[] { flow });
        server.FlowStore.GetByIdAsync(id).Returns(new FlowDefinitionRecord { Id = id, IsEnabled = true });
        return server;
    }

    private static async Task<HttpStatusCode> DeliverAsync(DashboardTestServer server, string? webhookKey = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/flows/api/webhook/orders")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        if (webhookKey is not null)
            request.Headers.Add("X-Webhook-Key", webhookKey);
        using var response = await server.Client.SendAsync(request);
        return response.StatusCode;
    }

    private static async Task<WebhookRejectionRecord> OnlyLogRowAsync(DashboardTestServer server, Guid flowId)
        => Assert.Single((await server.Services.GetRequiredService<IWebhookRejectionStore>()
            .QueryAsync(new WebhookRejectionQuery(flowId, null, null, IncludeAccepted: true, IncludeRejected: true, Skip: 0, Take: 50))).Items);

    private static async Task AssertNothingWasStartedAsync(DashboardTestServer server)
        => await server.FlowOrchestrator.DidNotReceive().TriggerAsync(Arg.Any<ITriggerContext>(), Arg.Any<CancellationToken>());

    private static Exception? StartHostWith(WebhookEnforcementMode mode, IFlowDefinition flow)
        => Record.Exception(() =>
        {
            using var server = DashboardTestServer.WithServices(s =>
            {
                s.AddSingleton(Repository(flow));
                s.AddFlowDashboard(o => o.UseWebhookSecurity(w => w.UseEnforcementMode(mode)));
            });
        });

    [Theory]
    [InlineData("webhookHmacKey")]
    [InlineData("WebhookHmacKey")]
    [InlineData("webhookHmacKeyPrevious")]
    public async Task HmacKey_WithoutAScheme_RefusesTheDelivery(string name)
    {
        // Arrange
        var flow = WebhookFlow((name, Key));
        using var server = ServerWith(WebhookEnforcementMode.Enforce, flow);

        // Act
        var status = await DeliverAsync(server);

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        await AssertNothingWasStartedAsync(server);
        Assert.Equal("signature_scheme_missing", (await OnlyLogRowAsync(server, flow.Id)).Reason);
    }

    [Fact]
    public async Task HmacKey_WithoutAScheme_InAuditMode_IsRecordedAndAccepted()
    {
        // Arrange - Audit never blocks what the pipeline finds, by definition.
        var flow = WebhookFlow(("webhookHmacKey", Key));
        using var server = ServerWith(WebhookEnforcementMode.Audit, flow);

        // Act
        var status = await DeliverAsync(server);

        // Assert
        Assert.Equal(HttpStatusCode.OK, status);
        var row = await OnlyLogRowAsync(server, flow.Id);
        Assert.Equal(("signature_scheme_missing", false), (row.Reason, row.IsAccepted));
    }

    public static TheoryData<WebhookEnforcementMode, object?> MissingSecrets()
    {
        var data = new TheoryData<WebhookEnforcementMode, object?>();
        foreach (var mode in new[] { WebhookEnforcementMode.Off, WebhookEnforcementMode.Audit, WebhookEnforcementMode.Enforce })
        {
            data.Add(mode, null);
            data.Add(mode, "");
            data.Add(mode, "  ");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(MissingSecrets))]
    public async Task Secret_WithoutAValue_RefusesTheDelivery_InEveryMode(WebhookEnforcementMode mode, object? secret)
    {
        // Arrange - the shared-secret check does not depend on the enforcement mode, so neither does this one.
        var flow = WebhookFlow(("webhookSecret", secret));
        using var server = ServerWith(mode, flow);

        // Act
        var withoutKey = await DeliverAsync(server);
        var withAnyKey = await DeliverAsync(server, "guess");

        // Assert
        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized), (withoutKey, withAnyKey));
        await AssertNothingWasStartedAsync(server);
    }

    [Theory]
    [InlineData(WebhookEnforcementMode.Off)]
    [InlineData(WebhookEnforcementMode.Audit)]
    [InlineData(WebhookEnforcementMode.Enforce)]
    public async Task Secret_WithoutAValue_BesideAScheme_RefusesTheDelivery_InEveryMode(WebhookEnforcementMode mode)
    {
        // Arrange - the secret is the key of the scheme here. With a value, a delivery whose signature was not verified needs it as its key, also in Audit and Off.
        using var server = ServerWith(mode, WebhookFlow(("webhookSecret", ""), ("webhookSignatureScheme", "GitHub")));

        // Act
        var status = await DeliverAsync(server);

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        await AssertNothingWasStartedAsync(server);
    }

    [Theory]
    [InlineData(WebhookEnforcementMode.Off, HttpStatusCode.Unauthorized)]
    [InlineData(WebhookEnforcementMode.Audit, HttpStatusCode.OK)]
    [InlineData(WebhookEnforcementMode.Enforce, HttpStatusCode.Unauthorized)]
    public async Task HmacKey_WithItsScheme_BesideAnEmptySecret_FollowsTheMode_ExceptInOff(WebhookEnforcementMode mode, HttpStatusCode expected)
    {
        // Arrange - in Off, the default of 1.x, nothing checks the signature. The secret would be the only protection, and has no value.
        using var server = ServerWith(mode, WebhookFlow(("webhookHmacKey", Key), ("webhookSignatureScheme", "GitHub"), ("webhookSecret", null)));

        // Act - without a signature
        var status = await DeliverAsync(server);

        // Assert
        Assert.Equal(expected, status);
    }

    public static TheoryData<string, object> ReadableSecrets() => new()
    {
        { "webhookSecret", Key },
        { "webhookSecret", Json(Key) },
        { "WebhookSecret", Key },
    };

    [Theory]
    [MemberData(nameof(ReadableSecrets))]
    public async Task Secret_IsChecked_HoweverItsInputIsSpelledOrTyped(string name, object secret)
    {
        // Arrange - a JsonElement is what a manifest that was read from JSON carries.
        var flow = WebhookFlow((name, secret));
        using var server = ServerWith(WebhookEnforcementMode.Enforce, flow);

        // Act
        var withoutKey = await DeliverAsync(server);
        var wrongKey = await DeliverAsync(server, "guess");
        await AssertNothingWasStartedAsync(server);
        var rightKey = await DeliverAsync(server, Key);

        // Assert
        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.OK), (withoutKey, wrongKey, rightKey));
    }

    public static TheoryData<object, string> NumericSecrets() => new()
    {
        { 48151623, "48151623" },
        { JsonSerializer.Deserialize<JsonElement>("48151623"), "48151623" },
        { JsonSerializer.Deserialize<JsonElement>("12345678901234567890"), "12345678901234567890" },
        { JsonSerializer.Deserialize<JsonElement>("1.10"), "1.10" },
    };

    [Theory]
    [MemberData(nameof(NumericSecrets))]
    public async Task Secret_ThatIsANumber_IsChecked(object secret, string key)
    {
        // Arrange
        var flow = WebhookFlow(("webhookSecret", secret));
        using var server = ServerWith(WebhookEnforcementMode.Enforce, flow);

        // Act
        var withoutKey = await DeliverAsync(server);
        var rightKey = await DeliverAsync(server, key);

        // Assert
        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.OK), (withoutKey, rightKey));
    }

    [Fact]
    public async Task TriggerWithoutAnyKey_AndHmacKeyWithSchemeNone_StayOpen()
    {
        // Arrange - "None" is the documented way to say that a trigger is not signed.
        using var plain = ServerWith(WebhookEnforcementMode.Enforce, WebhookFlow());
        using var none = ServerWith(WebhookEnforcementMode.Enforce, WebhookFlow(("webhookHmacKey", Key), ("webhookSignatureScheme", "None")));

        // Act
        var statuses = (await DeliverAsync(plain), await DeliverAsync(none));

        // Assert
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), statuses);
    }

    [Fact]
    public async Task HmacKey_WithASharedSecret_IsProtectedByTheSecret()
    {
        // Arrange
        using var server = ServerWith(WebhookEnforcementMode.Enforce, WebhookFlow(("webhookHmacKey", Key), ("webhookSecret", "shared-secret")));

        // Act
        var statuses = (await DeliverAsync(server), await DeliverAsync(server, "shared-secret"));

        // Assert
        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.OK), statuses);
    }

    public static TheoryData<WebhookEnforcementMode, string, object?> RefusedAtStartup() => new()
    {
        { WebhookEnforcementMode.Enforce, "webhookHmacKey", Key },
        { WebhookEnforcementMode.Audit, "webhookHmacKey", Key },
        { WebhookEnforcementMode.Enforce, "webhookHmacKey", null },
        { WebhookEnforcementMode.Enforce, "webhookSecret", null },
        { WebhookEnforcementMode.Enforce, "webhookSecret", "" },
        { WebhookEnforcementMode.Enforce, "webhookSecretPrevious", Key },
    };

    [Theory]
    [InlineData("webhookSecret", null)]
    [InlineData("webhookHmacKey", null)]
    [InlineData("webhookHmacKey", " ")]
    public void Host_WithASchemeWhoseKeyHasNoValue_DoesNotStart(string name, string? value)
    {
        // Arrange - the documented set-up, with the setting for the key missing.
        var flow = WebhookFlow((name, value), ("webhookSignatureScheme", "GitHub"));

        // Act
        var ex = StartHostWith(WebhookEnforcementMode.Enforce, flow);

        // Assert
        Assert.Contains(name, Assert.IsType<InvalidOperationException>(ex).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Secret_ThatIsNotAText_IsNoSecret()
    {
        // Arrange - config.GetSection("Key") without .Value, a byte array or a list: as a text each is the name of a .NET type, which everybody can guess. So is "False".
        object[] values = [new byte[] { 1, 2, 3 }, new[] { Key }, new object(), false, JsonSerializer.SerializeToElement(false)];

        // Act
        var answers = new List<(HttpStatusCode Status, Exception? AtStartup)>();
        foreach (var value in values)
        {
            using var server = ServerWith(WebhookEnforcementMode.Enforce, WebhookFlow(("webhookSecret", value)));
            answers.Add((await DeliverAsync(server, value.ToString()), StartHostWith(WebhookEnforcementMode.Enforce, WebhookFlow(("webhookSecret", value)))));
        }

        // Assert
        Assert.All(answers, answer =>
        {
            Assert.Equal(HttpStatusCode.Unauthorized, answer.Status);
            Assert.IsType<InvalidOperationException>(answer.AtStartup);
        });
    }

    [Theory]
    [InlineData(WebhookEnforcementMode.Enforce)]
    [InlineData(WebhookEnforcementMode.Audit)]
    public void Scheme_ThatIsNotAText_StopsTheHost(WebhookEnforcementMode mode)
    {
        // Arrange - config.GetSection("Scheme") without .Value names no scheme, and is not "no scheme" either. The shared key makes it look protected.
        var flow = WebhookFlow(("webhookSignatureScheme", new object()), ("webhookSecret", Key));

        // Act
        var ex = StartHostWith(mode, flow);

        // Assert
        Assert.Contains("webhookSignatureScheme", Assert.IsType<InvalidOperationException>(ex).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeyWithoutAValue_IsReportedOnce_HoweverManyDeliveriesCome()
    {
        // Arrange - anybody can send deliveries, so they must not fill the log.
        var logs = new WebhookLogs();
        var flow = WebhookFlow(("webhookSignatureScheme", "GitHub"), ("webhookHmacKey", ""));
        using var server = ServerWith(WebhookEnforcementMode.Enforce, flow, logs);

        // Act
        for (var i = 0; i < 3; i++)
            await DeliverAsync(server);

        // Assert
        Assert.Single(logs.Entries, entry => entry.Id == 4015);
        Assert.DoesNotContain(logs.Entries, entry => entry.Id == 0);
    }

    [Fact]
    public void InputSetTwiceInDifferentSpellings_StopsTheHost_AndNamesTheTrigger()
    {
        // Arrange
        var flow = WebhookFlow(("webhookSecret", Key), ("WebhookSecret", "other"));

        // Act
        var ex = StartHostWith(WebhookEnforcementMode.Enforce, flow);

        // Assert
        var message = Assert.IsType<InvalidOperationException>(ex).Message;
        Assert.Contains(flow.Id.ToString(), message, StringComparison.Ordinal);
        Assert.Contains("'webhook'", message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(RefusedAtStartup))]
    public void Host_WithAKeyThatNothingChecks_DoesNotStart(WebhookEnforcementMode mode, string name, object? value)
    {
        // Arrange
        var flow = WebhookFlow((name, value));

        // Act
        var ex = StartHostWith(mode, flow);

        // Assert - the message says what to change, and never prints a key.
        var invalid = Assert.IsType<InvalidOperationException>(ex);
        Assert.Contains(name, invalid.Message, StringComparison.Ordinal);
        Assert.Contains(flow.Id.ToString(), invalid.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Key, invalid.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Host_WithKeysThatAreChecked_OrDeliberatelyNone_Starts()
    {
        // Arrange
        (WebhookEnforcementMode Mode, IFlowDefinition Flow)[] hosts =
        [
            (WebhookEnforcementMode.Enforce, WebhookFlow()),
            (WebhookEnforcementMode.Enforce, WebhookFlow(("webhookSecret", Key))),
            (WebhookEnforcementMode.Enforce, WebhookFlow(("webhookHmacKey", Key), ("webhookSignatureScheme", "GitHub"))),
            (WebhookEnforcementMode.Enforce, WebhookFlow(("webhookHmacKey", Key), ("webhookSignatureScheme", "GitHub"), ("webhookSecret", null))),
            (WebhookEnforcementMode.Enforce, WebhookFlow(("webhookHmacKey", Key), ("webhookSignatureScheme", "None"))),
            (WebhookEnforcementMode.Off, WebhookFlow(("webhookHmacKey", Key))),
        ];

        // Act
        var failures = hosts.Select(h => StartHostWith(h.Mode, h.Flow)).ToArray();

        // Assert
        Assert.All(failures, Assert.Null);
    }

    [Fact]
    public void Host_WithItsGatesOff_Starts_AndSaysWhatNothingChecks()
    {
        // Arrange - Off is the default of 1.x: a patch must not stop such a host, but its operator has to hear of it.
        (string Name, object? Value, int EventId)[] inputs =
        [
            ("webhookSecret", "", 4015),
            ("webhookHmacKey", Key, 4018),
            ("webhookSignatureScheme", "GitHub", 4018),
            ("webhookIpAllowListPreset", "github", 4018),
            ("webhookSecret", Key, 0),
            ("webhookReplayToleranceSeconds", 60, 0),
        ];

        // Act
        var logged = inputs.Select(input =>
        {
            var logs = new WebhookLogs();
            using var server = DashboardTestServer.WithServices(s =>
            {
                s.AddSingleton(Repository(WebhookFlow((input.Name, input.Value))));
                s.AddSingleton<ILoggerProvider>(logs);
                s.AddFlowDashboard();
            });
            return logs.Entries.ToArray();
        }).ToArray();

        // Assert
        Assert.Equal(inputs.Select(i => i.EventId), logged.Select(l => l.SingleOrDefault().Id));
        Assert.All(logged.SelectMany(l => l), entry => Assert.DoesNotContain(Key, entry.Text, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Host_WithItsGatesOff_Starts_WhenItsRepositoryCannotAnswerYet(bool throwsAtOnce)
    {
        // Arrange - a repository of the host's own, whose table is made by a hosted service: nothing asked it for the flows here up to 1.34.9.
        var repository = Substitute.For<IFlowRepository>();
        var pending = new TaskCompletionSource<IReadOnlyList<IFlowDefinition>>();
        repository.GetAllFlowsAsync().Returns(_ => throwsAtOnce ? throw new InvalidOperationException("no such table") : new ValueTask<IReadOnlyList<IFlowDefinition>>(pending.Task));

        // Act
        var ex = Record.Exception(() =>
        {
            using var server = DashboardTestServer.WithServices(s =>
            {
                s.AddSingleton(repository);
                s.AddFlowDashboard();
            });
        });

        // Assert
        Assert.Null(ex);
    }

    [Fact]
    public void Host_WithItsGatesOff_Starts_WithAnInputThatIsSetTwice()
    {
        // Arrange
        var flow = WebhookFlow(("webhookSecret", Key), ("WebhookSecret", "other"));

        // Act
        var ex = StartHostWith(WebhookEnforcementMode.Off, flow);

        // Assert
        Assert.Null(ex);
    }

    // The README calls AddFlowDashboard optional. Without it there are no gates, and the endpoint only looks at webhookSecret.
    private static DashboardTestServer HostWithoutGates(IFlowDefinition atStartup, WebhookEnforcementMode mode = WebhookEnforcementMode.Enforce, WebhookLogs? logs = null)
        => DashboardTestServer.WithServices(s =>
        {
            if (logs is not null)
                s.AddSingleton<ILoggerProvider>(logs);
            s.AddSingleton(Repository(atStartup));
            s.Configure<FlowDashboardOptions>(o => o.WebhookSecurity.EnforcementMode = mode);
        });

    [Theory]
    [InlineData("webhookSignatureScheme", "GitHub")]
    [InlineData("webhookIpAllowList", "203.0.113.0/24")]
    [InlineData("webhookIpDenyList", "203.0.113.0/24")]
    public void HostWithoutGates_DoesNotStart_WithATriggerThatNeedsThem(string name, string value)
    {
        // Arrange
        var flow = WebhookFlow((name, value), ("webhookHmacKey", Key), ("webhookSecret", Key));

        // Act
        var ex = Record.Exception(() =>
        {
            using var server = HostWithoutGates(flow);
        });

        // Assert
        var message = Assert.IsType<InvalidOperationException>(ex).Message;
        Assert.Contains(name, message, StringComparison.Ordinal);
        Assert.Contains("AddFlowDashboard", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HostWithoutGates_RefusesADeliveryThatNeedsThem_AndGoesOnCheckingASharedSecret()
    {
        // Arrange - the flows come after the start, so only the request can refuse.
        var logs = new WebhookLogs();
        async Task<(HttpStatusCode, HttpStatusCode)> DeliverToAsync(WebhookEnforcementMode mode, params (string, object?)[] inputs)
        {
            using var server = HostWithoutGates(WebhookFlow(), mode, logs);
            var late = Repository(WebhookFlow(inputs));
            var repository = server.Services.GetRequiredService<IFlowRepository>();
            var flows = await late.GetAllFlowsAsync();
            repository.GetAllFlowsAsync().Returns(new ValueTask<IReadOnlyList<IFlowDefinition>>(flows));
            return (await DeliverAsync(server), await DeliverAsync(server, Key));
        }

        // Act
        var signed = await DeliverToAsync(WebhookEnforcementMode.Enforce, ("webhookHmacKey", Key), ("webhookSignatureScheme", "GitHub"));
        var listed = await DeliverToAsync(WebhookEnforcementMode.Enforce, ("webhookIpAllowListPreset", "github"));
        var off = await DeliverToAsync(WebhookEnforcementMode.Off, ("webhookHmacKey", Key), ("webhookSignatureScheme", "GitHub"));
        var shared = await DeliverToAsync(WebhookEnforcementMode.Enforce, ("webhookSecret", Key));
        var reported = logs.Entries.Count(entry => entry.Id == 4015);
        var blank = await DeliverToAsync(WebhookEnforcementMode.Off, ("webhookSecret", ""), ("webhookHmacKey", Key), ("webhookSignatureScheme", "GitHub"));

        // Assert
        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized), signed);
        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized), listed);
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), off);
        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.OK), shared);
        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized), blank);
        Assert.Equal((2, 3), (reported, logs.Entries.Count(entry => entry.Id == 4015)));   // once for each trigger, not for each delivery
    }

    [Theory]
    [InlineData(WebhookEnforcementMode.Enforce, true, HttpStatusCode.OK)]
    [InlineData(WebhookEnforcementMode.Enforce, false, HttpStatusCode.Unauthorized)]
    [InlineData(WebhookEnforcementMode.Audit, false, HttpStatusCode.OK)]
    [InlineData(WebhookEnforcementMode.Off, false, HttpStatusCode.Unauthorized)]   // nobody asks it then
    public async Task VerifierOfTheHost_NeedsNoKeyInTheInputs(WebhookEnforcementMode mode, bool accepts, HttpStatusCode expected)
    {
        // Arrange - such a verifier can ask a key vault, or use a public key. The flow is there at startup.
        var flow = WebhookFlow(("webhookSignatureScheme", "Acme"), ("webhookSecret", null));
        var id = flow.Id;
        using var server = DashboardTestServer.WithServices(s =>
        {
            s.AddSingleton(Repository(flow));
            s.AddSingleton(new KeylessVerifier.Answer(accepts));
            s.AddFlowDashboard(o => o.UseWebhookSecurity(w => w.UseEnforcementMode(mode)));
            s.AddWebhookSignatureVerifier<KeylessVerifier>("Acme");
        });
        server.FlowRepository.GetAllFlowsAsync().Returns(new[] { flow });
        server.FlowStore.GetByIdAsync(id).Returns(new FlowDefinitionRecord { Id = id, IsEnabled = true });

        // Act
        var status = await DeliverAsync(server);

        // Assert
        Assert.Equal(expected, status);
    }

    /// <summary>What the webhook endpoint logs.</summary>
    private sealed class WebhookLogs : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<(int Id, string Text)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => (categoryName == "FlowOrchestrator.Webhook" || categoryName.EndsWith(nameof(WebhookSecurityPipeline), StringComparison.Ordinal)) ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Enqueue((eventId.Id, formatter(state, exception)));

        public void Dispose()
        {
        }
    }

    /// <summary>A verifier without a key, which gives the answer that the test wants.</summary>
    private sealed class KeylessVerifier(KeylessVerifier.Answer answer) : IWebhookSignatureVerifier
    {
        /// <summary>The answer.</summary>
        public sealed record Answer(bool Accepts);

        public WebhookSignatureResult Verify(WebhookSignatureContext context)
            => answer.Accepts ? WebhookSignatureResult.Success : WebhookSignatureResult.Failure(WebhookSignatureFailureReason.DigestMismatch);
    }
}
