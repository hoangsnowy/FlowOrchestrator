using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Storage;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>Starting a run of a pinned flow while the store fails: it has its pin or there is no run, and the caller can send the request again.</summary>
public sealed class PinnedRunTriggerTests
{
    private const string Key = "order-7";

    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000f4");

    private static async Task<InterleavingSim> StartAsync()
    {
        var sim = new InterleavingSim(seed: 1, yieldInStores: false) { Pinning = new ManifestPinningOptions { Enabled = true }.PinAll() };
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["a"] = Work() }), recover: false);
        return sim;
    }

    [Fact]
    public async Task AVersionThatCannotBeStored_FailsTheTrigger_BeforeAnythingHasHappened()
    {
        // Arrange
        var sim = await StartAsync();
        sim.ShouldFail = static (call, _) => call == nameof(IFlowManifestPinStore.SaveVersionAsync);
        var runId = Guid.NewGuid();

        // Act
        await Assert.ThrowsAsync<TimeoutException>(() => sim.TriggerDirectlyAsync(0, runId, Key));
        var runExists = (await sim.Store.GetRunPinAsync(runId)).RunExists;
        sim.ShouldFail = null;
        var second = await sim.TriggerDirectlyAsync(0, Guid.NewGuid(), Key);
        sim.Drain(workers: 1);

        // Assert
        Assert.False(runExists);
        Assert.False(second.Duplicate);
        Assert.Equal("Succeeded", sim.RunStatus(second.RunId!.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACreationThatFailsOnce_IsMadeAgain_AndTheRunIsPinned(bool afterEffect)
    {
        // Arrange
        var sim = await StartAsync();
        var failures = 0;
        sim.ShouldFail = (call, after) => call == nameof(IFlowManifestPinStore.StartPinnedRunAsync) && after == afterEffect && failures++ == 0;
        var runId = Guid.NewGuid();

        // Act
        var result = await sim.TriggerDirectlyAsync(0, runId, Key);
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal((runId, false), (result.RunId, result.Duplicate));
        Assert.NotNull((await sim.Store.GetRunPinAsync(runId)).ManifestHash);
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Single(sim.Executions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACreationThatFailsTwice_FailsTheTrigger_LeavesNoRunBehind_AndTheKeyIsFree(bool afterEffect)
    {
        // Arrange
        var sim = await StartAsync();
        sim.ShouldFail = (call, after) => call == nameof(IFlowManifestPinStore.StartPinnedRunAsync) && after == afterEffect;
        var runId = Guid.NewGuid();

        // Act
        await Assert.ThrowsAsync<TimeoutException>(() => sim.TriggerDirectlyAsync(0, runId, Key));
        sim.ShouldFail = null;
        var left = await sim.Store.GetRunAsync(runId);
        var second = await sim.TriggerDirectlyAsync(0, Guid.NewGuid(), Key);
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal(afterEffect ? "Failed" : null, left?.Status);
        Assert.False(second.Duplicate);
        Assert.Equal("Succeeded", sim.RunStatus(second.RunId!.Value));
        Assert.Single(sim.Executions);
    }

    [Fact]
    public async Task AnIdThatBelongsToAnotherRun_FailsTheTrigger_AndTheOtherRunIsLeftAlone()
    {
        // Arrange
        var sim = await StartAsync();
        var runId = Guid.NewGuid();
        await sim.Store.StartRunAsync(Guid.NewGuid(), "Other", runId, "manual", null, null);

        // Act
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => sim.TriggerDirectlyAsync(0, runId, Key));
        var other = await sim.Store.GetRunAsync(runId);
        var second = await sim.TriggerDirectlyAsync(0, Guid.NewGuid(), Key);

        // Assert
        Assert.Contains(runId.ToString(), ex.Message, StringComparison.Ordinal);
        Assert.Equal(("Running", "Other"), (other!.Status, other.FlowName));
        Assert.False(await sim.Store.IsStepDispatchedAsync(runId, "a"));
        Assert.False(second.Duplicate);
    }

    [Fact]
    public async Task TheVersionIsStoredOnceForManyRuns_AndTheRunCarriesItsNameAndHash()
    {
        // Arrange
        var sim = await StartAsync();
        var saves = 0;
        sim.OnCall = call => saves += call == nameof(IFlowManifestPinStore.SaveVersionAsync) ? 1 : 0;

        // Act
        var first = (await sim.TriggerDirectlyAsync(0, Guid.NewGuid())).RunId!.Value;
        await sim.TriggerDirectlyAsync(0, Guid.NewGuid());
        await sim.TriggerDirectlyAsync(0, Guid.NewGuid());

        // Assert
        Assert.Equal(1, saves);
        var usage = Assert.Single(await sim.Store.GetVersionUsageAsync(FlowId));
        Assert.Equal(("1", 3), (usage.FlowVersion, usage.ActiveRuns));
        Assert.Equal(new RunPin { RunExists = true, ManifestHash = usage.ManifestHash, FlowVersion = "1" }, await sim.Store.GetRunPinAsync(first));
    }
}
