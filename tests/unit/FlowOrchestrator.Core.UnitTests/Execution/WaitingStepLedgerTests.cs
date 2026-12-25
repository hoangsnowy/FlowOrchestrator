using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// A step that goes on waiting has a record in the dispatch ledger at every moment. A worker that finds none sends the step as well, a loop that is still starting its
/// iterations for example, and from then on two messages check the step in turn.
/// </summary>
public sealed class WaitingStepLedgerTests
{
    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000b0");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStepThatGoesOnWaiting_IsNeverWithoutARecord(bool cannotStart)
    {
        // Arrange - before every call of its worker to the store, somebody else tries to record the step
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9) { Outcome = static (_, _) => StepStatus.Pending };
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["a"] = Work() }), recover: false);
        var runId = sim.Trigger(0);
        sim.RunAlone(0, "a");
        var gaps = new List<string>();
        sim.OnCall = name =>
        {
            if (sim.Store.TryRecordDispatchAsync(runId, "a").GetAwaiter().GetResult())
            {
                gaps.Add(name);
            }
        };
        sim.ShouldFail = (call, after) => !after && cannotStart && call == nameof(IFlowRunStore.TryRecordLeasedStepStartAsync);

        // Act
        sim.RunAlone(0, "a");
        sim.OnCall = null;
        sim.ShouldFail = null;

        // Assert
        Assert.Empty(gaps);
        Assert.Equal(["a"], sim.QueuedKeys);
        Assert.True(await sim.Store.IsStepDispatchedAsync(runId, "a"));
    }
}
