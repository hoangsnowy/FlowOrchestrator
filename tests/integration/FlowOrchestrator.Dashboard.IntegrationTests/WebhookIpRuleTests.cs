using System.Net;
using System.Text;
using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.Dashboard.Webhooks;
using Microsoft.Extensions.DependencyInjection;

namespace FlowOrchestrator.Dashboard.Tests;

/// <summary>
/// The IP allow and deny lists of a webhook trigger must hold for every way an address can arrive, and a list that cannot be
/// read, for example because of a misspelled preset, must not mean "no list".
/// </summary>
/// <remarks>The client address is given in <c>X-Forwarded-For</c> behind one trusted proxy: the test server has no socket address.</remarks>
public sealed class WebhookIpRuleTests
{
    private const string Allowed = "203.0.113.7";
    private const string Other = "198.51.100.9";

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
    private static DashboardTestServer ServerWith(IFlowDefinition flow, WebhookEnforcementMode mode = WebhookEnforcementMode.Enforce)
    {
        var server = DashboardTestServer.WithServices(s => s.AddFlowDashboard(o => o.UseWebhookSecurity(w => w.UseEnforcementMode(mode).UseForwardedHeaders(depth: 1))));
        var id = flow.Id;
        server.FlowRepository.GetAllFlowsAsync().Returns(new[] { flow });
        server.FlowStore.GetByIdAsync(id).Returns(new FlowDefinitionRecord { Id = id, IsEnabled = true });
        return server;
    }

    private static async Task<HttpStatusCode> DeliverFromAsync(DashboardTestServer server, string client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/flows/api/webhook/orders")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", client);
        using var response = await server.Client.SendAsync(request);
        return response.StatusCode;
    }

    [Theory]
    [InlineData("::ffff:203.0.113.7")]
    [InlineData("203.0.113.7:51234")]
    [InlineData("[::ffff:203.0.113.7]:51234")]
    public async Task Address_InAnotherNotation_MeetsTheSameRules(string client)
    {
        // Arrange - a dual-stack listener reports IPv4 callers as ::ffff:a.b.c.d, and some gateways append the port.
        using var allow = ServerWith(WebhookFlow(("webhookIpAllowList", "203.0.113.0/24")));
        using var deny = ServerWith(WebhookFlow(("webhookIpDenyList", "203.0.113.0/24")));

        // Act
        var statuses = (await DeliverFromAsync(allow, client), await DeliverFromAsync(deny, client));

        // Assert
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Forbidden), statuses);
    }

    public static TheoryData<string, object?> UnreadableRules() => new()
    {
        { "webhookIpAllowListPreset", "githb" },
        { "webhookIpAllowListPreset", null },
        { "webhookIpAllowListPresets", new[] { "githb", "strpe" } },
        { "webhookIpAllowListPresets", "github,strpe" },
        { "webhookIpAllowList", "203.0.113.0/240" },
        { "webhookIpAllowList", new[] { "203.0.113.0/24", "not-an-address" } },
        { "webhookIpAllowList", Array.Empty<string>() },
        { "webhookIpAllowList", null },
        { "webhookIpAllowList", new object[] { 42 } },
        { "webhookIpAllowList", new string?[] { null } },
        { "webhookIpDenyList", "203.0.113/24" },
        { "webhookIpDenyList", "203.0.113.0/24, 10.0.0" + ".x" },
    };

    [Theory]
    [MemberData(nameof(UnreadableRules))]
    public async Task RuleThatCannotBeRead_RefusesTheDelivery(string name, object? value)
    {
        // Arrange
        var flow = WebhookFlow((name, value));
        using var server = ServerWith(flow);

        // Act
        var status = await DeliverFromAsync(server, Other);

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, status);
        await server.FlowOrchestrator.DidNotReceive().TriggerAsync(Arg.Any<ITriggerContext>(), Arg.Any<CancellationToken>());
        var row = Assert.Single((await server.Services.GetRequiredService<IWebhookRejectionStore>()
            .QueryAsync(new WebhookRejectionQuery(flow.Id, null, null, IncludeAccepted: true, IncludeRejected: true, Skip: 0, Take: 50))).Items);
        Assert.Equal("ip_rules_invalid", row.Reason);
    }

    [Theory]
    [MemberData(nameof(UnreadableRules))]
    public void RuleThatCannotBeRead_StopsTheHostFromStarting(string name, object? value)
    {
        // Arrange
        var flow = WebhookFlow((name, value));

        // Act
        var ex = Record.Exception(() =>
        {
            using var server = DashboardTestServer.WithServices(s =>
            {
                s.AddSingleton(Repository(flow));
                s.AddFlowDashboard(o => o.UseWebhookSecurity(w => w.UseEnforcementMode(WebhookEnforcementMode.Enforce)));
            });
        });

        // Assert
        var invalid = Assert.IsType<InvalidOperationException>(ex);
        Assert.Contains("webhookIp", invalid.Message, StringComparison.Ordinal);
        Assert.Contains(flow.Id.ToString(), invalid.Message, StringComparison.Ordinal);
    }

    public static TheoryData<string, object?> ReadableAllowLists() => new()
    {
        { "webhookIpAllowList", "203.0.113.0/24" },
        { "webhookIpAllowList", new[] { "10.0.0.0/8", Allowed } },
        { "webhookIpAllowList", JsonSerializer.SerializeToElement(new[] { "203.0.113.*" }) },
        { "webhookIpAllowList", new List<object?> { "203.0.113.1-203.0.113.9" } },
        { "webhookIpAllowList", new[] { "203.0.113.0/24", null, " " } },
        { "WebhookIpAllowList", "203.0.113.0/24" },
    };

    [Theory]
    [MemberData(nameof(ReadableAllowLists))]
    public async Task AllowList_InEveryShape_AdmitsOnlyItsAddresses(string name, object? value)
    {
        // Arrange
        using var server = ServerWith(WebhookFlow((name, value)));

        // Act
        var statuses = (await DeliverFromAsync(server, Allowed), await DeliverFromAsync(server, Other));

        // Assert
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Forbidden), statuses);
    }

    [Fact]
    public async Task UnreadableRule_InAuditMode_IsAccepted_AndAnEmptyDenyListBlocksNobody()
    {
        // Arrange
        using var audit = ServerWith(WebhookFlow(("webhookIpAllowListPreset", "githb")), WebhookEnforcementMode.Audit);
        using var emptyDeny = ServerWith(WebhookFlow(("webhookIpDenyList", Array.Empty<string>())));

        // Act
        var statuses = (await DeliverFromAsync(audit, Other), await DeliverFromAsync(emptyDeny, Other));

        // Assert
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), statuses);
    }

    [Fact]
    public async Task Ipv6Rules_StillApply_ToAnIpv4CallerOfADualStackListener()
    {
        // Arrange - ::/0 and the mapped range matched such callers before IPv4 rules did, and go on matching.
        using var everybody = ServerWith(WebhookFlow(("webhookIpAllowList", new[] { "::/0" })));
        using var mapped = ServerWith(WebhookFlow(("webhookIpDenyList", new[] { "::ffff:203.0.113.0/120" })));

        // Act
        var statuses = (await DeliverFromAsync(everybody, "::ffff:203.0.113.7"), await DeliverFromAsync(mapped, "::ffff:203.0.113.7"));

        // Assert
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Forbidden), statuses);
    }
}
