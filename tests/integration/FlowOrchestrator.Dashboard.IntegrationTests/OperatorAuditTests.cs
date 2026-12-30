using System.Net;
using System.Text;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.Dashboard.Webhooks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Dashboard.Tests;

/// <summary>Who changed what through the dashboard, and which webhooks everybody may call.</summary>
public sealed class OperatorAuditTests
{
    private sealed class Log : ILoggerProvider, ILogger
    {
        private readonly List<(int Id, string Text)> _lines = [];

        public string[] Of(int id)
        {
            lock (_lines)
            {
                return [.. _lines.Where(l => l.Id == id).Select(l => l.Text)];
            }
        }

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lines)
            {
                _lines.Add((eventId.Id, formatter(state, exception)));
            }
        }

        public void Dispose()
        {
        }
    }

    private static DashboardTestServer Server(Log log, Action<FlowDashboardOptions>? configure = null, string environment = "Production", params IFlowDefinition[] flows)
        => DashboardTestServer.WithServices(
            s =>
            {
                s.AddLogging(b => b.AddProvider(log)).AddSingleton(new FlowRegistry(flows));
                s.AddFlowDashboard(configure ?? (o => (o.BasicAuth.Username, o.BasicAuth.Password) = ("ops", "a-long-password-1")));
            },
            environment);

    private static void SignIn(DashboardTestServer server) => server.Client.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String("ops:a-long-password-1"u8.ToArray()));

    [Fact]
    public async Task Changes_are_logged_with_user_target_and_outcome()
    {
        // Arrange
        var log = new Log();
        using var server = Server(log);
        SignIn(server);
        var flowId = Guid.NewGuid();
        server.FlowStore.SetEnabledAsync(flowId, false).Returns(new FlowDefinitionRecord { Id = flowId });

        // Act
        await server.Client.PostAsync($"/flows/api/flows/{flowId}/disable", null);
        await server.Client.PostAsync("/flows/api/schedules/no%0A%1B[31mjob/pause", null);
        await server.Client.GetAsync("/flows/api/flows");

        // Assert - a line break in the path cannot forge a line of the log. Reading is not logged.
        Assert.Equal([$"Dashboard change, 200, by 'ops' (basic): POST /flows/api/flows/{flowId}/disable", "Dashboard change, 400, by 'ops' (basic): POST /flows/api/schedules/no__[31mjob/pause"], log.Of(4111));
    }

    [Fact]
    public async Task Change_that_throws_is_logged_as_failed()
    {
        // Arrange
        var log = new Log();
        using var server = Server(log);
        SignIn(server);
        server.FlowStore.SetEnabledAsync(Arg.Any<Guid>(), Arg.Any<bool>()).Returns<FlowDefinitionRecord>(_ => throw new NotSupportedException("broken"));

        // Act
        await Record.ExceptionAsync(() => server.Client.PostAsync($"/flows/api/flows/{Guid.NewGuid()}/disable", null));

        // Assert
        Assert.StartsWith("Dashboard change, failed, by 'ops'", Assert.Single(log.Of(4111)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refused_call_is_not_logged_as_a_change()
    {
        // Arrange
        var log = new Log();
        using var server = Server(log);

        // Act
        var response = await server.Client.PostAsync($"/flows/api/flows/{Guid.NewGuid()}/disable", null);

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(log.Of(4111));
    }

    [Fact]
    public async Task Signal_has_the_cap_of_the_other_bodies()
    {
        // Arrange
        var log = new Log();
        var (runId, flowId) = (Guid.NewGuid(), Guid.NewGuid());
        var flow = Substitute.For<IFlowDefinition>();
        flow.Id.Returns(flowId);
        flow.Manifest.Returns(new FlowManifest());
        using var server = Server(log, o => { o.AllowAnonymousOperators = true; o.UseWebhookSecurity(w => w.UseMaxBodyBytes(100)); }, "Production", flow);
        server.FlowRunStore.GetRunDetailAsync(runId).Returns(new FlowRunRecord { Id = runId, FlowId = flowId, Status = "Running" });
        server.SignalDispatcher.DispatchAsync(runId, "approve", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new SignalDeliveryResult(SignalDeliveryStatus.Delivered, "approve", DateTimeOffset.UtcNow));

        async Task<HttpStatusCode> SendAsync(byte[] body)
        {
            using var content = new ByteArrayContent(body);
            using var response = await server.Client.PostAsync($"/flows/api/runs/{runId}/signals/approve", content);
            return response.StatusCode;
        }

        // What was accepted before there was a cap: an empty body and one of white space, null, an encoding that a byte order mark names, and bytes that are no UTF-8.
        (byte[] Body, string Payload)[] accepted =
        [
            ("{\"a\": 1.50}"u8.ToArray(), "{\"a\": 1.50}"),
            ([], "{}"),
            ("\r\n"u8.ToArray(), "{}"),
            ("null"u8.ToArray(), "null"),
            ([.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("[1]")], "[1]"),
            ([(byte)'"', 0xE9, (byte)'"'], "\"\uFFFD\""),
        ];

        // Act
        var statuses = new List<HttpStatusCode>();
        foreach (var (body, _) in accepted)
            statuses.Add(await SendAsync(body));
        var tooLarge = await SendAsync(Encoding.UTF8.GetBytes($"\"{new string('x', 200)}\""));
        var malformed = await SendAsync("{"u8.ToArray());

        // Assert - the payload is passed on as it was sent.
        Assert.All(statuses, status => Assert.Equal(HttpStatusCode.OK, status));
        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, HttpStatusCode.BadRequest), (tooLarge, malformed));
        var payloads = server.SignalDispatcher.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IFlowSignalDispatcher.DispatchAsync)).Select(call => (string)call.GetArguments()[2]!);
        Assert.Equal(accepted.Select(a => a.Payload), payloads);
    }

    public static TheoryData<string, string?, WebhookEnforcementMode, bool> Triggers() => new()
    {
        { "webhookSlug", "orders", WebhookEnforcementMode.Enforce, true },
        { "webhookSlug", "orders", WebhookEnforcementMode.Off, false },
        { "webhookSecret", "a-key", WebhookEnforcementMode.Enforce, false },
        { "webhookSignatureScheme", "None", WebhookEnforcementMode.Enforce, false },
        { "webhookIpAllowList", "203.0.113.0/24", WebhookEnforcementMode.Enforce, false },
        { "webhookIpAllowLists", "203.0.113.0/24", WebhookEnforcementMode.Enforce, true },
    };

    [Theory]
    [MemberData(nameof(Triggers))]
    public void Webhook_that_everybody_may_call_is_named_at_startup(string input, string? value, WebhookEnforcementMode mode, bool isNamed)
    {
        // Arrange
        var log = new Log();
        var flow = Substitute.For<IFlowDefinition>();
        flow.Id.Returns(Guid.NewGuid());
        flow.Manifest.Returns(new FlowManifest { Triggers = new FlowTriggerCollection { ["hook"] = new TriggerMetadata { Type = TriggerType.Webhook, Inputs = new Dictionary<string, object?> { [input] = value } } } });

        // Act
        using var server = Server(log, o => o.UseWebhookSecurity(w => w.UseEnforcementMode(mode)), "Production", flow);

        // Assert
        Assert.Equal(isNamed ? 1 : 0, log.Of(4018).Length);
    }
}
