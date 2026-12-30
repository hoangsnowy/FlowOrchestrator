using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace FlowOrchestrator.Dashboard.Tests;

/// <summary>
/// The endpoints about pinned runs. Anonymous callers are operators in Development and viewers in Production, which is how these tests get either.
/// </summary>
public sealed class PinnedRunEndpointTests
{
    private const string Hash = "0123456789abcdef";

    private static readonly Guid FlowId = new("5a5a5a5a-0000-0000-0000-0000000000b1");
    private static readonly DateTimeOffset Since = new(2026, 12, 25, 8, 0, 0, TimeSpan.Zero);

    private readonly Guid _runId = Guid.NewGuid();
    private readonly IFlowManifestPinStore _pins = Substitute.For<IFlowManifestPinStore>();
    private readonly IRunManifestResolver _resolver = Substitute.For<IRunManifestResolver>();
    private readonly IFlowRunPinService _service = Substitute.For<IFlowRunPinService>();

    private sealed class TestFlow(string version, string stepKey) : IFlowDefinition
    {
        public Guid Id => FlowId;
        public string Version => version;
        public FlowManifest Manifest { get; set; } = new()
        {
            Steps = new StepCollection { [stepKey] = new StepMetadata { Type = "Work", Inputs = new Dictionary<string, object?> { ["apiKey"] = "s3cret", ["to"] = "ops" } } }
        };
    }

    private DashboardTestServer Server(bool isOperator = true, bool honoursPins = true, bool withPins = true)
    {
        _pins.GetBlockedRunsAsync(Arg.Any<bool>(), Arg.Any<int>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>()).Returns(new BlockedRunPage { TotalCount = 0, Items = [] });
        _resolver.ResolveAsync(_runId, FlowId, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new RunManifest { Status = RunManifestStatus.Resolved, ManifestHash = Hash, Flow = new TestFlow("1", "old") }));
        var server = DashboardTestServer.WithServices(services =>
        {
            services.AddFlowDashboard();
            if (withPins)
            {
                services.AddSingleton(_pins).AddSingleton(_resolver).AddSingleton(_service);
                var options = new ManifestPinningOptions();
                if (honoursPins)
                    new FlowOrchestratorBuilder(services).UseManifestPinning(pin => options = pin);
                services.AddSingleton(options);
            }
        }, isOperator ? Environments.Development : Environments.Production);
        server.Flows = new FlowRegistry([new TestFlow("2", "new")]);
        server.FlowRunStore.GetRunDetailAsync(_runId).Returns(new FlowRunRecord { Id = _runId, FlowId = FlowId, FlowName = "F", Status = "Running" });
        return server;
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return document.RootElement.Clone();
    }

    private static StringContent Json(string text) => new(text, Encoding.UTF8, "application/json");

    private void IsPinned(bool hasParks = false)
        => _pins.GetRunPinAsync(_runId, Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(new RunPin { RunExists = true, ManifestHash = Hash, FlowVersion = "1", HasParks = hasParks }));

    private static BlockedStep Blocked(Guid runId, RunBlockedReason reason, string detail)
        => new() { RunId = runId, FlowId = FlowId, StepKey = "old", Reason = reason, Detail = detail, FirstParkedAt = Since, IsReported = true };

    // ── Run detail ──────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Run_detail_of_a_pinned_run_names_its_version_and_only_an_operator_gets_the_hash(bool isOperator)
    {
        // Arrange
        using var server = Server(isOperator);
        IsPinned();

        // Act
        var body = await ReadAsync(await server.Client.GetAsync($"/flows/api/runs/{_runId}", TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal((true, "1"), (body.GetProperty("pinned").GetBoolean(), body.GetProperty("flowVersion").GetString()));
        Assert.Equal(isOperator, body.TryGetProperty("manifestHash", out var hash) && hash.GetString() == Hash);
        Assert.False(body.TryGetProperty("blocked", out _));
        Assert.DoesNotContain(_pins.ReceivedCalls(), call => call.GetMethodInfo().Name == nameof(IFlowManifestPinStore.GetBlockedRunsAsync));
    }

    [Theory]
    [InlineData(true, RunBlockedReason.MissingHandler, "SendMail", "SendMail")]
    [InlineData(false, RunBlockedReason.MissingHandler, "SendMail", "SendMail")]
    [InlineData(true, RunBlockedReason.VersionMissing, Hash, Hash)]
    [InlineData(false, RunBlockedReason.VersionMissing, Hash, null)]
    public async Task Run_detail_lists_the_steps_that_cannot_run_and_what_is_missing(bool isOperator, RunBlockedReason reason, string detail, string? shown)
    {
        // Arrange
        using var server = Server(isOperator);
        IsPinned(hasParks: true);
        _pins.GetBlockedRunsAsync(true, Arg.Any<int>(), _runId, Arg.Any<CancellationToken>()).Returns(new BlockedRunPage { TotalCount = 1, Items = [Blocked(_runId, reason, detail)] });

        // Act
        var body = await ReadAsync(await server.Client.GetAsync($"/flows/api/runs/{_runId}", TestContext.Current.CancellationToken));

        // Assert
        var blocked = Assert.Single(body.GetProperty("blocked").EnumerateArray());
        Assert.True(blocked.GetProperty("reported").GetBoolean());
        Assert.Equal(("old", reason.ToString(), shown, Since), (blocked.GetProperty("stepKey").GetString(), blocked.GetProperty("reason").GetString(), blocked.GetProperty("detail").GetString(), blocked.GetProperty("since").GetDateTimeOffset()));
    }

    [Theory]
    [InlineData("not pinned")]
    [InlineData("pins not honoured")]
    [InlineData("no pin store")]
    public async Task Run_detail_is_as_before_when_there_is_no_pin_to_tell_of(string kind)
    {
        // Arrange
        using var server = Server(honoursPins: kind != "pins not honoured", withPins: kind != "no pin store");
        _pins.GetRunPinAsync(_runId, Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(new RunPin { RunExists = true }));

        // Act
        var body = await ReadAsync(await server.Client.GetAsync($"/flows/api/runs/{_runId}", TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal(_runId, body.GetProperty("id").GetGuid());
        Assert.False(body.TryGetProperty("pinned", out _));
        Assert.Equal(kind == "not pinned" ? 1 : 0, _pins.ReceivedCalls().Count());
    }

    // ── Manifest of a run ───────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Manifest_of_a_pinned_run_is_its_own_version_with_secrets_masked_for_a_viewer(bool isOperator)
    {
        // Arrange
        using var server = Server(isOperator);

        // Act
        using var response = await server.Client.GetAsync($"/flows/api/runs/{_runId}/manifest", TestContext.Current.CancellationToken);
        var body = await ReadAsync(response);

        // Assert
        Assert.Equal((true, "1", isOperator ? Hash : null), (body.GetProperty("pinned").GetBoolean(), body.GetProperty("flowVersion").GetString(), body.GetProperty("manifestHash").GetString()));
        using var manifest = JsonDocument.Parse(body.GetProperty("manifestJson").GetString()!);
        var step = Assert.Single(manifest.RootElement.GetProperty("steps").EnumerateObject());
        Assert.Equal("old", step.Name);
        Assert.Equal("ops", step.Value.GetProperty("inputs").GetProperty("to").GetString());
        Assert.Equal(isOperator, step.Value.GetProperty("inputs").GetProperty("apiKey").GetString() == "s3cret");
        Assert.Contains("Accept-Encoding", response.Headers.Vary);
    }

    [Fact]
    public async Task Manifest_of_a_run_on_a_host_without_pins_is_the_registered_one()
    {
        // Arrange
        using var server = Server(withPins: false);

        // Act
        var body = await ReadAsync(await server.Client.GetAsync($"/flows/api/runs/{_runId}/manifest", TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal((false, "2"), (body.GetProperty("pinned").GetBoolean(), body.GetProperty("flowVersion").GetString()));
        Assert.Contains("\"new\"", body.GetProperty("manifestJson").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(RunManifestStatus.VersionMissing, HttpStatusCode.ServiceUnavailable)]
    [InlineData(RunManifestStatus.IntegrityMismatch, HttpStatusCode.ServiceUnavailable)]
    [InlineData(RunManifestStatus.FlowNotRegistered, HttpStatusCode.NotFound)]
    public async Task Manifest_that_is_not_there_is_told_apart_from_a_flow_that_is_not_registered(RunManifestStatus status, HttpStatusCode expected)
    {
        // Arrange
        using var server = Server();
        _resolver.ResolveAsync(_runId, FlowId, Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(new RunManifest { Status = status, ManifestHash = Hash, Detail = Hash }));

        // Act
        using var response = await server.Client.GetAsync($"/flows/api/runs/{_runId}/manifest", TestContext.Current.CancellationToken);
        using var unknown = await server.Client.GetAsync($"/flows/api/runs/{Guid.NewGuid()}/manifest", TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(expected == HttpStatusCode.ServiceUnavailable, response.Headers.RetryAfter is not null);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    // ── Versions and blocked runs ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Versions_of_a_flow_tell_how_many_runs_are_still_on_them(bool isOperator)
    {
        // Arrange
        using var server = Server(isOperator);
        _pins.GetVersionUsageAsync(FlowId, Arg.Any<CancellationToken>()).Returns([new FlowVersionUsage { FlowVersion = "1", ManifestHash = Hash, CreatedAt = Since, ActiveRuns = 3 }]);

        // Act
        var body = await ReadAsync(await server.Client.GetAsync($"/flows/api/flows/{FlowId}/versions", TestContext.Current.CancellationToken));

        // Assert
        var version = Assert.Single(body.EnumerateArray());
        Assert.Equal(("1", 3, Since, isOperator ? Hash : null), (version.GetProperty("flowVersion").GetString(), version.GetProperty("activeRuns").GetInt32(), version.GetProperty("createdAt").GetDateTimeOffset(), version.GetProperty("manifestHash").GetString()));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("?all=true", true)]
    [InlineData("?all=nonsense", false)]
    public async Task Blocked_runs_are_the_reported_ones_unless_all_are_asked_for(string query, bool all)
    {
        // Arrange
        using var server = Server();
        _pins.GetBlockedRunsAsync(all, Arg.Any<int>(), null, Arg.Any<CancellationToken>()).Returns(new BlockedRunPage { TotalCount = 7, Items = [Blocked(_runId, RunBlockedReason.MissingHandler, "SendMail")] });

        // Act
        var body = await ReadAsync(await server.Client.GetAsync("/flows/api/runs/blocked" + query, TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal(7, body.GetProperty("totalCount").GetInt32());
        var item = Assert.Single(body.GetProperty("items").EnumerateArray());
        Assert.Equal((_runId, FlowId, "old", "MissingHandler", true), (item.GetProperty("runId").GetGuid(), item.GetProperty("flowId").GetGuid(), item.GetProperty("stepKey").GetString(), item.GetProperty("reason").GetString(), item.GetProperty("reported").GetBoolean()));
    }

    [Fact]
    public async Task On_a_host_whose_store_does_not_pin_the_lists_are_empty_and_unpin_is_501()
    {
        // Arrange
        using var server = Server(withPins: false);

        // Act
        var versions = await ReadAsync(await server.Client.GetAsync($"/flows/api/flows/{FlowId}/versions", TestContext.Current.CancellationToken));
        var blocked = await ReadAsync(await server.Client.GetAsync("/flows/api/runs/blocked", TestContext.Current.CancellationToken));
        using var unpin = await server.Client.PostAsync($"/flows/api/runs/{_runId}/unpin", Json($$"""{"expectedManifestHash":"{{Hash}}"}"""), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal((0, 0, HttpStatusCode.NotImplemented), (versions.GetArrayLength(), blocked.GetProperty("totalCount").GetInt32(), unpin.StatusCode));
    }

    [Theory]
    [InlineData("manifest")]
    [InlineData("versions")]
    [InlineData("blocked")]
    public async Task What_the_page_reads_is_compressed_and_decompresses_to_the_same_bytes(string endpoint)
    {
        // Arrange
        using var server = Server();
        _pins.GetVersionUsageAsync(FlowId, Arg.Any<CancellationToken>()).Returns([.. Enumerable.Range(0, 50).Select(i => new FlowVersionUsage { FlowVersion = $"1.{i}", ManifestHash = Hash, CreatedAt = Since, ActiveRuns = i })]);
        _pins.GetBlockedRunsAsync(false, Arg.Any<int>(), null, Arg.Any<CancellationToken>())
            .Returns(new BlockedRunPage { TotalCount = 50, Items = [.. Enumerable.Repeat(Blocked(_runId, RunBlockedReason.MissingHandler, "SendMail"), 50)] });
        var path = endpoint switch
        {
            "manifest" => $"/flows/api/runs/{_runId}/manifest",
            "versions" => $"/flows/api/flows/{FlowId}/versions",
            _ => "/flows/api/runs/blocked"
        };
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.AcceptEncoding.ParseAdd("br");

        // Act
        using var plain = await server.Client.GetAsync(path, TestContext.Current.CancellationToken);
        using var compressed = await server.Client.SendAsync(request, TestContext.Current.CancellationToken);
        using var output = new MemoryStream();
        await using (var brotli = new BrotliStream(await compressed.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken), CompressionMode.Decompress))
        {
            await brotli.CopyToAsync(output, TestContext.Current.CancellationToken);
        }

        // Assert
        Assert.Equal(["br"], compressed.Content.Headers.ContentEncoding);
        Assert.Equal(await plain.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken), output.ToArray());
    }

    // ── Unpin, retry, cancel ────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(UnpinRunResult.Unpinned, HttpStatusCode.OK)]
    [InlineData(UnpinRunResult.AlreadyUnpinned, HttpStatusCode.OK)]
    [InlineData(UnpinRunResult.Conflict, HttpStatusCode.Conflict)]
    [InlineData(UnpinRunResult.NotRunning, HttpStatusCode.Conflict)]
    [InlineData(UnpinRunResult.NotFound, HttpStatusCode.NotFound)]
    public async Task Unpin_answers_with_what_became_of_the_run(UnpinRunResult result, HttpStatusCode expected)
    {
        // Arrange
        using var server = Server();
        _service.UnpinAsync(_runId, Hash, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(result);

        // Act
        using var response = await server.Client.PostAsync($"/flows/api/runs/{_runId}/unpin", Json($$"""{"expectedManifestHash":"{{Hash}}"}"""), TestContext.Current.CancellationToken);
        var body = await ReadAsync(response);

        // Assert
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(expected == HttpStatusCode.OK, body.TryGetProperty("success", out _));
        Assert.Equal(expected != HttpStatusCode.OK, body.TryGetProperty("error", out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{"expectedManifestHash":""}""")]
    [InlineData("""{"expectedManifestHash":5}""")]
    [InlineData("""{"expectedManifestHash":"\ud83d"}""")]
    [InlineData("[1]")]
    [InlineData("{not json")]
    public async Task Unpin_without_the_version_the_operator_has_seen_is_400_and_does_nothing(string text)
    {
        // Arrange
        using var server = Server();

        // Act
        using var response = await server.Client.PostAsync($"/flows/api/runs/{_runId}/unpin", Json(text), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_service.ReceivedCalls());
    }

    [Fact]
    public async Task Unpin_is_refused_to_a_viewer()
    {
        // Arrange
        using var server = Server(isOperator: false);

        // Act
        using var response = await server.Client.PostAsync($"/flows/api/runs/{_runId}/unpin", Json($$"""{"expectedManifestHash":"{{Hash}}"}"""), TestContext.Current.CancellationToken);

        // Assert
        Assert.Contains(response.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized });
        Assert.Empty(_service.ReceivedCalls());
    }

    [Fact]
    public async Task Retry_of_a_step_whose_version_is_not_available_is_503_with_retry_after()
    {
        // Arrange
        using var server = Server();
        server.FlowRunStore.GetRunDetailAsync(_runId).Returns(new FlowRunRecord { Id = _runId, FlowId = FlowId, Status = "Failed", Steps = [new() { StepKey = "old", StepType = "Work", Status = "Failed" }] });
        server.FlowOrchestrator.RetryStepAsync(FlowId, _runId, "old", Arg.Any<CancellationToken>())
            .Returns(new ValueTask<object?>(new StepRetryResult(_runId, "old", StepRetryOutcome.ManifestUnavailable)));

        // Act
        using var response = await server.Client.PostAsync($"/flows/api/runs/{_runId}/steps/old/retry", null, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.NotNull(response.Headers.RetryAfter);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_wakes_the_parked_steps_and_succeeds_also_when_that_fails(bool fails)
    {
        // Arrange - a step waits, so the run is not closed at once
        using var server = Server();
        server.RunControlStore.RequestCancelAsync(_runId, Arg.Any<string?>()).Returns(true);
        server.RuntimeStore.GetStepStatusesAsync(_runId).Returns(new Dictionary<string, StepStatus> { ["old"] = StepStatus.Pending });
        _pins.WakeParksAsync(_runId, Arg.Any<CancellationToken>()).Returns(fails ? Task.FromException(new TimeoutException()) : Task.CompletedTask);

        // Act
        using var response = await server.Client.PostAsync($"/flows/api/runs/{_runId}/cancel", null, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await _pins.Received(1).WakeParksAsync(_runId, CancellationToken.None);
    }
}
