using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace FlowOrchestrator.Dashboard.Tests;

/// <summary>
/// <c>GET /runs/{id}/signals</c>, which the "Send signal" button asks for the name to send to. It used to read the name from the inputs of the step, where it can be an
/// expression or left out, and sent the signal to a name that nobody waits for.
/// </summary>
public sealed class WaitingSignalsEndpointTests
{
    private static readonly Guid RunId = Guid.NewGuid();

    private static FlowStepRecord Step(string key, string status, string type = "WaitForSignal")
        => new() { RunId = RunId, StepKey = key, StepType = type, Status = status, InputJson = """{"signalName":"@triggerBody()?.approval"}""" };

    private static DashboardTestServer Server()
    {
        var signals = Substitute.For<IFlowSignalStore>();
        signals.GetWaiterAsync(RunId, "approve", Arg.Any<CancellationToken>()).Returns(new FlowSignalWaiter { RunId = RunId, StepKey = "approve", SignalName = "order-7" });
        signals.GetWaiterAsync(RunId, "review", Arg.Any<CancellationToken>()).Returns(new FlowSignalWaiter { RunId = RunId, StepKey = "review", SignalName = "default" });
        var server = DashboardTestServer.WithServices(s => { s.AddSingleton(signals); s.AddFlowDashboard(); });
        server.FlowRunStore.GetRunDetailAsync(RunId).Returns(new FlowRunRecord
        {
            Id = RunId, Status = "Running", StartedAt = DateTimeOffset.UtcNow,
            Steps = [Step("approve", "Pending"), Step("review", "Pending"), Step("earlier", "Succeeded"), Step("poll", "Pending", "Http")],
        });
        return server;
    }

    [Fact]
    public async Task Lists_the_names_that_the_steps_really_wait_for()
    {
        // Arrange
        using var server = Server();

        // Act
        var all = await server.Client.GetFromJsonAsync<JsonElement>($"/flows/api/runs/{RunId}/signals");
        var one = await server.Client.GetFromJsonAsync<JsonElement>($"/flows/api/runs/{RunId}/signals?stepKey=review");

        // Assert
        Assert.Equal(["approve=order-7", "review=default"], all.EnumerateArray().Select(w => $"{w.GetProperty("stepKey")}={w.GetProperty("signalName")}"));
        Assert.Equal("default", Assert.Single(one.EnumerateArray()).GetProperty("signalName").GetString());
    }

    [Fact]
    public async Task Unknown_run_is_404()
    {
        // Arrange
        using var server = Server();

        // Act
        var response = await server.Client.GetAsync($"/flows/api/runs/{Guid.NewGuid()}/signals");

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task The_page_asks_for_the_name()
    {
        // Arrange
        using var server = Server();

        // Act
        var page = await server.Client.GetStringAsync("/flows");

        // Assert
        Assert.Contains("'/signals?stepKey='+encodeURIComponent(stepKey)", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Trigger_and_rerun_carry_the_name_of_the_caller()
    {
        // Arrange - step handlers read it as PrincipalId.
        using var server = new DashboardTestServer(o => { o.BasicAuth.Username = "ops"; o.BasicAuth.Password = "a-long-password-1"; });
        var flowId = Guid.NewGuid();
        var flow = Substitute.For<IFlowDefinition>();
        flow.Id.Returns(flowId);
        server.Flows = new FlowRegistry([flow]);
        server.FlowRunStore.GetRunAsync(RunId).Returns(new FlowRunRecord { Id = RunId, FlowId = flowId, Status = "Failed" });
        server.Client.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String("ops:a-long-password-1"u8.ToArray()));

        // Act
        await server.Client.PostAsync($"/flows/api/flows/{flowId}/trigger", null);
        await server.Client.PostAsync($"/flows/api/runs/{RunId}/rerun", null);

        // Assert
        await server.FlowOrchestrator.Received(2).TriggerAsync(Arg.Is<ITriggerContext>(c => c.PrincipalId == "ops" && c.RunId == Guid.Empty), Arg.Any<CancellationToken>());
    }
}
