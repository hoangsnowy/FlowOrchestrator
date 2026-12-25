using System.Collections.Concurrent;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace FlowOrchestrator.Testing.Tests;

/// <summary>
/// A flow is deployed while a run waits for a signal (<see cref="FlowTestHost{TFlow}.DeployAsync{TNext}"/>): what a user can test about their own deploys, and the
/// in-memory runtime with pinned runs from end to end.
/// </summary>
public sealed class DeployTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private readonly Journal _journal = new();

    /// <summary>The steps that were executed, with the version in their inputs.</summary>
    private sealed class Journal
    {
        public ConcurrentQueue<string> Lines { get; } = new();
    }

    private sealed class NoteInput
    {
        public string? Version { get; set; }
        public string? Order { get; set; }
    }

    private sealed class Note(Journal journal) : IStepHandler<NoteInput>
    {
        public ValueTask<object?> ExecuteAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance<NoteInput> step)
        {
            journal.Lines.Enqueue($"{step.Key} v{step.Inputs.Version} {step.Inputs.Order}");
            return ValueTask.FromResult<object?>(new { step.Inputs.Version });
        }
    }

    private abstract class OrderFlow(string version, params (string Key, string Type, string? After)[] steps) : IFlowDefinition
    {
        public Guid Id { get; } = new("5f0e0000-0000-4000-8099-0000000000f8");
        public string Version { get; } = version;
        public FlowManifest Manifest { get; set; } = new()
        {
            Triggers = new FlowTriggerCollection { ["manual"] = new TriggerMetadata { Type = TriggerType.Manual } },
            Steps = Build(version, steps)
        };

        private static StepCollection Build(string version, (string Key, string Type, string? After)[] steps)
        {
            var built = new StepCollection();
            foreach (var (key, type, after) in steps)
            {
                built[key] = new StepMetadata
                {
                    Type = type,
                    Inputs = type == "WaitForSignal"
                        ? new Dictionary<string, object?> { ["signalName"] = "go" }
                        : new Dictionary<string, object?> { ["version"] = version, ["order"] = "@triggerBody()?.order" },
                    RunAfter = after is null ? [] : new RunAfterCollection { [after] = [StepStatus.Succeeded] }
                };
            }

            return built;
        }
    }

    private sealed class V1() : OrderFlow("1", ("reserve", "Note", null), ("wait", "WaitForSignal", "reserve"), ("charge", "Note", "wait"), ("mail", "Mail", "charge"));

    private sealed class V2() : OrderFlow("2", ("reserve", "Note", null), ("wait", "WaitForSignal", "reserve"), ("check", "Note", "wait"), ("bill", "Note", "check"));

    private sealed class Other : IFlowDefinition
    {
        public Guid Id { get; } = Guid.NewGuid();
        public string Version => "1";
        public FlowManifest Manifest { get; set; } = new();
    }

    private FlowTestHostBuilder<TFlow> Configure<TFlow>(FlowTestHostBuilder<TFlow> host, bool pins, bool withMail = true) where TFlow : class, IFlowDefinition, new()
    {
        host.WithService(_journal).WithHandler<Note>("Note").WithFastPolling();
        if (pins)
        {
            host.WithCustomConfiguration(options => options.UseManifestPinning(pin =>
            {
                pin.PinAll();
                pin.RequireStepHandlers = false;
            }));
        }

        return withMail ? host.WithHandler<Note>("Mail") : host;
    }

    private async Task<(FlowTestHost<V1> Host, Guid RunId)> StartWaitingAsync(bool pins)
    {
        var host = await Configure(FlowTestHost.For<V1>(), pins).BuildAsync();
        var runId = await host.StartRunAsync(body: new { order = "A7" });
        await host.WaitForStepAsync(runId, "wait", StepStatus.Pending, Budget);
        return (host, runId);
    }

    [Theory]
    [InlineData(true, "reserve v1 A7, charge v1 A7, mail v1 A7")]
    [InlineData(false, "reserve v1 A7, check v2 A7, bill v2 A7")]
    public async Task ARunInFlight_FinishesOnItsOwnSteps_OnlyWhenItIsPinned(bool pins, string expected)
    {
        // Arrange
        var (before, runId) = await StartWaitingAsync(pins);
        await using var _ = before;

        // Act
        await using var after = await before.DeployAsync<V2>(host => Configure(host, pins));
        var delivered = await after.SignalAsync(runId, "go", new { by = "ann" });
        var result = await after.WaitForRunAsync(runId, Budget);

        // Assert
        Assert.Equal(SignalDeliveryStatus.Delivered, delivered.Status);
        Assert.Equal((RunStatus.Succeeded, false), (result.Status, result.TimedOut));
        Assert.Equal(expected, string.Join(", ", _journal.Lines));
    }

    [Fact]
    public async Task ANewRunAfterTheDeploy_HasTheNewSteps()
    {
        // Arrange
        var (before, _) = await StartWaitingAsync(pins: true);
        await using var _ = before;
        await using var after = await before.DeployAsync<V2>(host => Configure(host, pins: true));

        // Act
        var runId = await after.StartRunAsync(body: new { order = "B8" });
        await after.WaitForStepAsync(runId, "wait", StepStatus.Pending, Budget);
        await after.SignalAsync(runId, "go");
        var result = await after.WaitForRunAsync(runId, Budget);

        // Assert
        Assert.Equal(RunStatus.Succeeded, result.Status);
        Assert.Equal(["bill v2 B8", "check v2 B8", "reserve v1 A7", "reserve v2 B8"], _journal.Lines.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AHandlerThatTheDeployRemoved_BlocksThePinnedRun_UntilItIsBack()
    {
        // Arrange
        var (before, runId) = await StartWaitingAsync(pins: true);
        await using var _ = before;
        await using var without = await before.DeployAsync<V2>(host => Configure(host, pins: true, withMail: false));
        var pins = without.Services.GetRequiredService<IFlowManifestPinStore>();

        // Act
        await without.SignalAsync(runId, "go");
        await without.WaitForStepAsync(runId, "charge", StepStatus.Succeeded, Budget);
        var blocked = await WaitForBlockedAsync(pins, runId);
        await using var with = await without.DeployAsync<V2>(host => Configure(host, pins: true));
        var result = await with.WaitForRunAsync(runId, Budget);

        // Assert
        Assert.Equal(("mail", RunBlockedReason.MissingHandler, "Mail"), (blocked.StepKey, blocked.Reason, blocked.Detail));
        Assert.Equal(RunStatus.Succeeded, result.Status);
        Assert.Equal(["reserve v1 A7", "charge v1 A7", "mail v1 A7"], _journal.Lines);
    }

    [Fact]
    public async Task ABlockedRunThatIsUnpinned_FollowsTheLatestVersion()
    {
        // Arrange
        var (before, runId) = await StartWaitingAsync(pins: true);
        await using var _ = before;
        await using var after = await before.DeployAsync<V2>(host => Configure(host, pins: true, withMail: false));
        var pins = after.Services.GetRequiredService<IFlowManifestPinStore>();
        await after.SignalAsync(runId, "go");
        await WaitForBlockedAsync(pins, runId);

        // Act
        var hash = (await pins.GetRunPinAsync(runId)).ManifestHash!;
        var unpinned = await after.Services.GetRequiredService<IFlowRunPinService>().UnpinAsync(runId, hash);
        var result = await after.WaitForRunAsync(runId, Budget);

        // Assert - "mail" is not in the latest version, whose own steps run instead
        Assert.Equal(UnpinRunResult.Unpinned, unpinned);
        Assert.False(result.TimedOut);
        Assert.Equal(StepStatus.Skipped, result.Steps["mail"].Status);
        Assert.Equal(["reserve v1 A7", "charge v1 A7", "check v2 A7", "bill v2 A7"], _journal.Lines);
    }

    [Theory]
    [InlineData(true, SignalDeliveryStatus.Expired)]
    [InlineData(false, SignalDeliveryStatus.Delivered)]
    public async Task ADeployOnALaterDay_MovesTheClockOfTheStoresToo(bool isLater, SignalDeliveryStatus expected)
    {
        // Arrange - the wait times out after an hour
        var start = new DateTimeOffset(2026, 12, 25, 9, 0, 0, TimeSpan.Zero);
        await using var before = await Configure(FlowTestHost.For<Timed>(), pins: false).WithSystemClock(start).BuildAsync();
        var runId = await before.StartRunAsync();
        await before.WaitForStepAsync(runId, "wait", StepStatus.Pending, Budget);

        // Act
        await using var after = await before.DeployAsync<Timed>(host =>
        {
            Configure(host, pins: false);
            if (isLater)
            {
                host.WithSystemClock(start.AddDays(1));
            }
        });
        var delivered = await after.SignalAsync(runId, "go");

        // Assert
        Assert.Equal(expected, delivered.Status);
    }

    [Fact]
    public async Task AFrozenClockOnTheSecondHostOnly_IsRefused()
    {
        // Arrange
        await using var before = await Configure(FlowTestHost.For<V1>(), pins: false).BuildAsync();

        // Act
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => before.DeployAsync<V2>(host => Configure(host, pins: false).WithSystemClock(DateTimeOffset.UnixEpoch)));

        // Assert
        Assert.Contains("WithSystemClock", ex.Message, StringComparison.Ordinal);
    }

    private sealed class Timed : IFlowDefinition
    {
        public Guid Id { get; } = new("5f0e0000-0000-4000-8099-0000000000f9");
        public string Version => "1";
        public FlowManifest Manifest { get; set; } = new()
        {
            Triggers = new FlowTriggerCollection { ["manual"] = new TriggerMetadata { Type = TriggerType.Manual } },
            Steps = new StepCollection { ["wait"] = new StepMetadata { Type = "WaitForSignal", Inputs = new Dictionary<string, object?> { ["signalName"] = "go", ["timeoutSeconds"] = 3600 } } }
        };
    }

    [Fact]
    public async Task AFlowWithAnotherId_IsNotADeployOfThisOne()
    {
        // Arrange
        await using var before = await Configure(FlowTestHost.For<V1>(), pins: false).BuildAsync();

        // Act
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => before.DeployAsync<Other>());
        var result = await before.StartRunAsync(body: new { order = "A7" });

        // Assert - and the host still runs
        Assert.Contains(nameof(Other), ex.Message, StringComparison.Ordinal);
        await before.WaitForStepAsync(result, "wait", StepStatus.Pending, Budget);
    }

    [Fact]
    public async Task AStepThatDoesNotGetThere_TimesOut_AndTheMessageListsTheSteps()
    {
        // Arrange
        var (host, runId) = await StartWaitingAsync(pins: false);
        await using var _ = host;

        // Act
        var ex = await Assert.ThrowsAsync<TimeoutException>(() => host.WaitForStepAsync(runId, "mail", StepStatus.Succeeded, TimeSpan.FromMilliseconds(50)));

        // Assert
        Assert.Contains("wait=Pending", ex.Message, StringComparison.Ordinal);
    }

    private static async Task<BlockedStep> WaitForBlockedAsync(IFlowManifestPinStore pins, Guid runId)
    {
        using var budget = new CancellationTokenSource(Budget);
        while (true)
        {
            if ((await pins.GetBlockedRunsAsync(includeUnreported: true, take: 10, runId, budget.Token)).Items is [var blocked, ..])
            {
                return blocked;
            }

            await Task.Delay(25, budget.Token);
        }
    }
}
