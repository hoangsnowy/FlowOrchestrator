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

        // Assert - from the endpoint, not from a route that is missing.
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("Run not found", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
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

    public static TheoryData<object?, string, bool> Names() => new()
    {
        { "@triggerBody()?.approvalToken", "tok-7", false },
        { " @steps('a').output", "tok-7", false },
        { "tok-7", "tok-7", true },
        { null, "default", true },
        // An expression when the step began to wait, and a text since the last deploy.
        { "approve", "tok-7", false },
    };

    [Theory]
    [MemberData(nameof(Names))]
    public async Task Viewer_gets_a_name_that_the_manifest_has_and_not_the_value_of_an_expression(object? name, string waitsFor, bool isShown)
    {
        // Arrange - a step that has looked for its signal once has the name as a plain text in its recorded inputs, whatever the manifest says.
        var signals = Substitute.For<IFlowSignalStore>();
        signals.GetWaiterAsync(RunId, "approve", Arg.Any<CancellationToken>()).Returns(new FlowSignalWaiter { RunId = RunId, StepKey = "approve", SignalName = waitsFor });
        var flowId = Guid.NewGuid();
        var flow = Substitute.For<IFlowDefinition>();
        flow.Id.Returns(flowId);
        flow.Manifest.Returns(new FlowManifest { Steps = new StepCollection { ["approve"] = new StepMetadata { Type = "WaitForSignal", Inputs = new Dictionary<string, object?> { ["signalName"] = name } } } });
        using var server = DashboardTestServer.WithServices(s => { s.AddSingleton(signals); s.AddFlowDashboard(); }, environmentName: "Production");
        server.Flows = new FlowRegistry([flow]);
        var step = Step("approve", "Pending");
        step.InputJson = """{"signalName":"tok-7","timeoutSeconds":30}""";
        step.ErrorMessage = "Signal 'tok-7' not received within 30s.";
        server.FlowRunStore.GetRunDetailAsync(RunId).Returns(new FlowRunRecord { Id = RunId, FlowId = flowId, Status = "Running", StartedAt = DateTimeOffset.UtcNow, Steps = [step] });

        // Act
        var waiting = await server.Client.GetFromJsonAsync<JsonElement>($"/flows/api/runs/{RunId}/signals");
        var pages = await Task.WhenAll(new[] { "", "/steps", "/events" }.Select(path => server.Client.GetStringAsync($"/flows/api/runs/{RunId}{path}")));

        // Assert
        Assert.Equal(isShown ? waitsFor : "***redacted***", Assert.Single(waiting.EnumerateArray()).GetProperty("signalName").GetString());
        Assert.All(pages, page => Assert.DoesNotContain("tok-7", page, StringComparison.Ordinal));
        Assert.Contains("timeoutSeconds", pages[0], StringComparison.Ordinal);
    }
}
