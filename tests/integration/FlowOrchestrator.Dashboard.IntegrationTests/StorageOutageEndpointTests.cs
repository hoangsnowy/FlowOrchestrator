using System.Data.Common;
using System.Net;
using System.Text;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;

namespace FlowOrchestrator.Dashboard.Tests;

/// <summary>
/// #304: a transient storage failure on the run-control endpoints is answered 503 with <c>Retry-After</c>, not
/// thrown out of the app as an unhandled exception; a non-transient database error still propagates.
/// </summary>
public sealed class StorageOutageEndpointTests : IDisposable
{
    private readonly DashboardTestServer _server = new();
    private readonly Guid _flowId = Guid.NewGuid();

    /// <summary>A provider exception shaped like Npgsql's (IsTransient) or SqlClient's (a fault without it).</summary>
    private sealed class FakeDbException(string message, bool isTransient) : DbException(message)
    {
        public override bool IsTransient { get; } = isTransient;
    }

    /// <summary>Registers one flow with a manual trigger, a webhook trigger and a WaitForSignal step.</summary>
    public StorageOutageEndpointTests()
    {
        var flow = Substitute.For<IFlowDefinition>();
        flow.Id.Returns(_flowId);
        flow.Manifest.Returns(new FlowManifest
        {
            Triggers = new FlowTriggerCollection
            {
                ["manual"] = new TriggerMetadata { Type = TriggerType.Manual },
                ["webhook"] = new TriggerMetadata
                {
                    Type = TriggerType.Webhook,
                    Inputs = new Dictionary<string, object?> { ["webhookSlug"] = "outage-sample" }
                }
            },
            Steps = new StepCollection
            {
                ["wait"] = new StepMetadata
                {
                    Type = "WaitForSignal",
                    Inputs = new Dictionary<string, object?> { ["signalName"] = "approval" },
                },
            },
        });
        _server.Flows = new FlowRegistry([flow]);
    }

    public void Dispose() => _server.Dispose();

    private static StringContent EmptyJson() => new("{}", Encoding.UTF8, "application/json");

    private static async Task AssertStorageUnavailableAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("5", response.Headers.RetryAfter?.Delta?.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Contains("temporarily unavailable", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Trigger_returns_503_when_the_engine_hits_a_transient_storage_failure()
    {
        // Arrange
        _server.FlowOrchestrator.TriggerAsync(Arg.Any<ITriggerContext>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<object?>>(_ => throw new FakeDbException("connection refused", isTransient: true));
        using var content = EmptyJson();

        // Act
        using var response = await _server.Client.PostAsync($"/flows/api/flows/{_flowId}/trigger", content);

        // Assert
        await AssertStorageUnavailableAsync(response);
    }

    [Fact]
    public async Task Trigger_returns_503_when_the_first_request_with_its_key_has_not_started_its_run()
    {
        // Arrange
        _server.FlowOrchestrator.TriggerAsync(Arg.Any<ITriggerContext>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<object?>>(_ => throw FlowOrchestrator.Core.Storage.StorageOutage.RetryLater(new InvalidOperationException("reserved")));
        using var content = EmptyJson();

        // Act
        using var response = await _server.Client.PostAsync($"/flows/api/flows/{_flowId}/trigger", content);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.NotNull(response.Headers.RetryAfter);
        Assert.Contains("has not started its run yet", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Signal_returns_503_when_the_run_store_hits_a_transient_storage_failure()
    {
        // Arrange
        var runId = Guid.NewGuid();
        _server.FlowRunStore.GetRunDetailAsync(runId)
            .Returns<Task<FlowOrchestrator.Core.Storage.FlowRunRecord?>>(_ => throw new FakeDbException("timeout", isTransient: true));
        using var content = EmptyJson();

        // Act
        using var response = await _server.Client.PostAsync($"/flows/api/runs/{runId}/signals/approval", content);

        // Assert
        await AssertStorageUnavailableAsync(response);
    }

    [Fact]
    public async Task Webhook_returns_503_when_the_engine_hits_a_transient_storage_failure()
    {
        // Arrange — 5xx tells a webhook provider to deliver again later.
        _server.FlowOrchestrator.TriggerAsync(Arg.Any<ITriggerContext>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<object?>>(_ => throw new FakeDbException("connection reset", isTransient: true));
        using var content = EmptyJson();

        // Act
        using var response = await _server.Client.PostAsync("/flows/api/webhook/outage-sample", content);

        // Assert
        await AssertStorageUnavailableAsync(response);
    }

    [Fact]
    public async Task A_non_transient_database_error_still_propagates()
    {
        // Arrange — a constraint violation is a bug, not an outage: it must not be hidden behind a 503.
        _server.FlowOrchestrator.TriggerAsync(Arg.Any<ITriggerContext>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<object?>>(_ => throw new FakeDbException("Violation of PRIMARY KEY constraint.", isTransient: false));
        using var content = EmptyJson();

        // Act — the fault reaches the host's own exception handling: TestServer rethrows it, or (Development
        // environment) the developer exception page turns it into a 500. Either way it is not a 503.
        HttpStatusCode? status = null;
        Exception? error = null;
        try
        {
            using var response = await _server.Client.PostAsync($"/flows/api/flows/{_flowId}/trigger", content);
            status = response.StatusCode;
        }
        catch (FakeDbException ex)
        {
            error = ex;
        }

        // Assert
        Assert.True(error is not null || status == HttpStatusCode.InternalServerError, $"expected the fault to propagate, got {status}");
    }
}
