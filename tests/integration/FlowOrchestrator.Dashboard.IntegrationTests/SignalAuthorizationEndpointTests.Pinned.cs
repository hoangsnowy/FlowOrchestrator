using System.Net;
using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace FlowOrchestrator.Dashboard.Tests;

/// <summary>
/// Who may deliver a signal to a run that is pinned to an older version of its flow: a restriction can be tightened for runs in flight, and never loosened; and
/// what this host cannot check is answered 503, because a sender drops an approval that is refused.
/// </summary>
public sealed partial class SignalAuthorizationEndpointTests
{
    private const string Cfo = "cfo";
    private const string Clerk = "clerk";

    /// <summary>A server that registers <paramref name="registered"/>, and whose runs are executed from <paramref name="pinned"/>, or from a version it does not have.</summary>
    private static DashboardTestServer PinnedServer(IFlowDefinition registered, IFlowDefinition? pinned, bool withPolicy = false)
    {
        var resolver = Substitute.For<IRunManifestResolver>();
        resolver.ResolveAsync(Arg.Any<Guid>(), FlowId, Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(pinned is null
            ? new RunManifest { Status = RunManifestStatus.VersionMissing, ManifestHash = "abc123", Detail = "Version abc123 is not in the store." }
            : new RunManifest { Status = RunManifestStatus.Resolved, ManifestHash = "abc123", Flow = pinned }));
        return Server(registered, services: s =>
        {
            s.AddSingleton(resolver);
            if (withPolicy)
                s.AddAuthorization(a => a.AddPolicy("FinanceLead", p => p.RequireClaim("finance_lead", "true")));
        });
    }

    public static TheoryData<string, string, string, bool> PinnedRestrictions() => new()
    {
        // change since the run started, caller's role, signal, allowed
        { "role renamed", Clerk, "approve", true },
        { "role renamed", Cfo, "approve", false },
        { "restriction added", Clerk, "approve", true },
        { "restriction added", "flow-operator", "approve", false },
        { "restriction removed", Cfo, "approve", true },
        { "restriction removed", "flow-operator", "approve", false },
        { "step renamed", Cfo, "approve", true },
        { "step renamed", Clerk, "approve", false },
        { "step removed, name reused", Cfo, "approve", true },
        { "step removed, name reused", Clerk, "approve", false },
        { "signal renamed", Cfo, "approve", true },
        { "signal renamed", Clerk, "approve", false },
        { "signal renamed", "flow-operator", "approve-2", true },
        { "in a loop, role renamed", Clerk, "approve", true },
        { "in a loop, role renamed", Cfo, "approve", false },
        { "in a loop, loop removed", Cfo, "approve", true },
        { "in a loop, loop removed", "flow-operator", "approve", false }
    };

    [Theory]
    [MemberData(nameof(PinnedRestrictions))]
    public async Task A_pinned_run_keeps_its_restriction_unless_the_same_step_has_a_new_one(string change, string role, string signalName, bool allowed)
    {
        // Arrange
        static StepMetadata InLoop(StepMetadata step) => new LoopStepMetadata { Type = "ForEach", ForEach = new[] { 1 }, Steps = new StepCollection { ["wait"] = step } };
        var (pinned, registered) = change switch
        {
            "role renamed" => (Flow(("wait", WaitFor("approve", [Cfo]))), Flow(("wait", WaitFor("approve", [Clerk])))),
            "restriction added" => (Flow(("wait", WaitFor("approve"))), Flow(("wait", WaitFor("approve", [Clerk])))),
            "restriction removed" => (Flow(("wait", WaitFor("approve", [Cfo]))), Flow(("wait", WaitFor("approve")))),
            "step renamed" => (Flow(("wait", WaitFor("approve", [Cfo]))), Flow(("waitNew", WaitFor("approve", [Clerk])))),
            "step removed, name reused" => (Flow(("wait", WaitFor("approve", [Cfo]))), Flow(("wait", WaitFor("other", [Clerk])), ("clerks", WaitFor("approve", [Clerk])))),
            "signal renamed" => (Flow(("wait", WaitFor("approve", [Cfo]))), Flow(("wait", WaitFor("approve-2", [Clerk])))),
            "in a loop, role renamed" => (Flow(("each", InLoop(WaitFor("approve", [Cfo])))), Flow(("each", InLoop(WaitFor("approve", [Clerk]))))),
            _ => (Flow(("each", InLoop(WaitFor("approve", [Cfo])))), Flow(("wait", WaitFor("approve"))))
        };
        using var server = PinnedServer(registered, pinned);
        var steps = new List<FlowStepRecord> { new() { StepKey = change.StartsWith("in a loop", StringComparison.Ordinal) ? "each.0.wait" : "wait", StepType = "WaitForSignal", Status = "Pending", InputJson = $$"""{"signalName":"{{signalName}}"}""" } };
        var runId = ArrangeRunningRun(server, signalName, "wait", steps);

        // Act
        using var response = await server.Client.SendAsync(Signal(runId, signalName, user: "someone", roles: role + ",flow-viewer"));
        using var detail = await server.Client.SendAsync(Get($"/flows/api/runs/{runId}", user: "someone", roles: role + ",flow-viewer"));
        using var body = JsonDocument.Parse(await detail.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden, response.StatusCode);
        if (body.RootElement.TryGetProperty("signalAuthorization", out var hint))
        {
            var step = Assert.Single(hint.EnumerateObject()).Value;
            Assert.Equal((allowed, false), (step.GetProperty("canSignal").GetBoolean(), step.GetProperty("unavailable").GetBoolean()));
        }
        else
        {
            Assert.Equal("approve-2", signalName);
        }
    }

    [Theory]
    [InlineData("flow-viewer")]
    [InlineData("flow-operator")]
    [InlineData(Clerk)]
    public async Task A_version_that_is_not_available_is_503_with_retry_after_for_a_caller_who_may_know_of_the_run(string role)
    {
        // Arrange - the registered version lets the clerk deliver, who may not read runs
        using var server = PinnedServer(Flow(("wait", WaitFor("approve", [Clerk]))), pinned: null);
        var runId = ArrangeRunningRun(server, "approve", "wait");

        // Act
        using var response = await server.Client.SendAsync(Signal(runId, "approve", user: "someone", roles: role));

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(30), response.Headers.RetryAfter?.Delta);
        Assert.DoesNotContain("abc123", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        await ReceivedNoDelivery(server);
    }

    [Fact]
    public async Task A_version_that_is_not_available_is_403_like_a_missing_run_for_a_caller_who_may_not_know_of_it()
    {
        // Arrange
        using var server = PinnedServer(Flow(("wait", WaitFor("approve", [Clerk]))), pinned: null);
        var runId = ArrangeRunningRun(server, "approve", "wait");
        var missing = Guid.NewGuid();
        server.FlowRunStore.GetRunDetailAsync(missing).Returns(default(FlowRunRecord?));

        // Act
        using var response = await server.Client.SendAsync(Signal(runId, "approve", user: "someone", roles: "billing"));
        using var ofMissing = await server.Client.SendAsync(Signal(missing, "approve", user: "someone", roles: "billing"));

        // Assert
        Assert.Equal((HttpStatusCode.Forbidden, HttpStatusCode.Forbidden), (response.StatusCode, ofMissing.StatusCode));
        Assert.Equal(await ofMissing.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Null(response.Headers.RetryAfter);
        await ReceivedNoDelivery(server);
    }

    [Theory]
    [InlineData("cfo", HttpStatusCode.ServiceUnavailable)]
    [InlineData("billing", HttpStatusCode.Forbidden)]
    public async Task An_approver_without_a_dashboard_role_is_told_503_too_when_the_policy_is_unknown(string role, HttpStatusCode expected)
    {
        // Arrange
        using var server = PinnedServer(Flow(("other", WaitFor("other"))), Flow(("wait", WaitFor("approve", [Cfo], "FinanceLead"))));
        var runId = ArrangeRunningRun(server, "approve", "wait");

        // Act
        using var response = await server.Client.SendAsync(Signal(runId, "approve", user: "lena", roles: role, financeLead: true));

        // Assert
        Assert.Equal(expected, response.StatusCode);
        await ReceivedNoDelivery(server);
    }

    [Fact]
    public async Task A_run_that_is_over_is_400_although_its_version_is_not_available()
    {
        // Arrange - a 503 would have the sender try for ever
        using var server = PinnedServer(Flow(("wait", WaitFor("approve"))), pinned: null);
        var runId = Guid.NewGuid();
        server.FlowRunStore.GetRunDetailAsync(runId).Returns(new FlowRunRecord { Id = runId, FlowId = FlowId, Status = "Succeeded" });

        // Act
        using var response = await server.Client.SendAsync(Signal(runId, "approve", user: "otto", roles: "flow-operator"));

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_restriction_the_caller_fails_for_certain_counts_before_one_that_cannot_be_checked()
    {
        // Arrange - two steps wait on one name; the first needs a policy this host does not know, the second a role the caller does not have
        using var server = PinnedServer(
            Flow(("other", WaitFor("other"))),
            Flow(("first", WaitFor("approve", policy: "FinanceLead")), ("second", WaitFor("approve", [Cfo]))));
        var runId = ArrangeRunningRun(server, "approve", "first");

        // Act
        using var without = await server.Client.SendAsync(Signal(runId, "approve", user: "lena", roles: "flow-viewer", financeLead: true));
        using var with = await server.Client.SendAsync(Signal(runId, "approve", user: "lena", roles: "flow-viewer,cfo", financeLead: true));

        // Assert
        Assert.Equal((HttpStatusCode.Forbidden, HttpStatusCode.ServiceUnavailable), (without.StatusCode, with.StatusCode));
    }

    [Theory]
    [InlineData(true, false, HttpStatusCode.ServiceUnavailable)]
    [InlineData(false, false, HttpStatusCode.Forbidden)]
    [InlineData(true, true, HttpStatusCode.OK)]
    public async Task A_policy_that_this_host_does_not_register_is_503_unless_the_caller_fails_the_rest(bool hasRole, bool isRegistered, HttpStatusCode expected)
    {
        // Arrange - the step is gone from the registered version, so nothing checked its policy at startup
        using var server = PinnedServer(Flow(("other", WaitFor("other"))), Flow(("wait", WaitFor("approve", [Cfo], "FinanceLead"))), withPolicy: isRegistered);
        var runId = ArrangeRunningRun(server, "approve", "wait", [new() { StepKey = "wait", StepType = "WaitForSignal", Status = "Pending", InputJson = """{"signalName":"approve"}""" }]);
        var roles = hasRole ? "cfo,flow-viewer" : "flow-viewer";

        // Act
        using var response = await server.Client.SendAsync(Signal(runId, "approve", user: "lena", roles: roles, financeLead: true));
        var request = Get($"/flows/api/runs/{runId}", user: "lena", roles: roles);
        request.Headers.Add("X-Test-Finance-Lead", "true");
        using var detail = await server.Client.SendAsync(request);
        using var body = JsonDocument.Parse(await detail.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal(expected, response.StatusCode);
        var hint = body.RootElement.GetProperty("signalAuthorization").GetProperty("wait");
        Assert.Equal((expected == HttpStatusCode.OK, expected == HttpStatusCode.ServiceUnavailable), (hint.GetProperty("canSignal").GetBoolean(), hint.GetProperty("unavailable").GetBoolean()));
    }

    [Theory]
    [InlineData("cfo,flow-viewer", "approve", "approve")]
    [InlineData("flow-viewer", "approve", "approve")]
    [InlineData("flow-viewer", "@triggerBody()?.token", "***redacted***")]
    [InlineData("cfo,flow-viewer", null, "approve")]
    [InlineData("flow-viewer", null, "***redacted***")]
    public async Task Name_of_the_signal_comes_from_the_manifest_of_the_run_and_who_may_send_it_gets_it(string roles, string? pinnedName, string expected)
    {
        // Arrange - the key of the step has changed since the run began, whether the run is pinned or not. The page needs the name to send the signal.
        var resolver = Substitute.For<IRunManifestResolver>();
        resolver.ResolveAsync(Arg.Any<Guid>(), FlowId, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(pinnedName is null
                ? new RunManifest { Status = RunManifestStatus.Resolved, Flow = Flow(("renamed", WaitFor("approve", [Cfo]))) }
                : new RunManifest { Status = RunManifestStatus.Resolved, ManifestHash = "abc123", Flow = Flow(("wait", WaitFor(pinnedName, [Cfo]))) }));
        var signals = Substitute.For<IFlowSignalStore>();
        signals.GetWaiterAsync(Arg.Any<Guid>(), "wait", Arg.Any<CancellationToken>()).Returns(call => new FlowSignalWaiter { RunId = call.Arg<Guid>(), StepKey = "wait", SignalName = "approve" });
        using var server = Server(Flow(("renamed", WaitFor("approve", [Cfo]))), services: s => { s.AddSingleton(resolver); s.AddSingleton(signals); });
        var runId = ArrangeRunningRun(server, "approve", "wait", [new() { StepKey = "wait", StepType = "WaitForSignal", Status = "Pending", InputJson = """{"signalName":"approve"}""" }]);

        // Act
        using var response = await server.Client.SendAsync(Get($"/flows/api/runs/{runId}/signals?stepKey=wait", user: "someone", roles: roles));

        // Assert
        using var waiting = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(expected, Assert.Single(waiting.RootElement.EnumerateArray()).GetProperty("signalName").GetString());
    }
}
