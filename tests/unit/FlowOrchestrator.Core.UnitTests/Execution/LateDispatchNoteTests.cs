using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// The worker that hands a step to the queue notes in the dispatch ledger afterwards that it did, or takes its reservation back when the queue refused. The step can
/// have run, failed and been retried by then. The ledger row is that of the retry, and what is said about the earlier dispatch must not be written to it: the sweep
/// of unsent dispatches would no longer find a retry that the queue refused, and its step would stay <c>Running</c> with nobody to run it.
/// </summary>
public sealed class LateDispatchNoteTests
{
    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000ae");

    [Theory]
    [InlineData(nameof(IFlowRunStore.AnnotateDispatchAsync))]
    [InlineData(nameof(IFlowRunStore.ReleaseDispatchAsync))]
    public async Task ANoteAboutTheFirstDispatch_ThatComesAfterARetryTheQueueRefused_LeavesTheRetryToTheSweep(string lateCall)
    {
        // Arrange - the first dispatch reaches the queue either way; for the release, its answer is lost
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9);
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["b"] = Work("a") });
        sim.Outcome = static (key, attempt) => key == "a" && attempt == 1 ? StepStatus.Failed : StepStatus.Succeeded;
        await sim.StartReplicaAsync(0, flow, recover: false);
        var runId = Guid.NewGuid();
        var isRefused = false;
        sim.ShouldFail = (call, after) => call == "Enqueue" && (isRefused || (after && lateCall == nameof(IFlowRunStore.ReleaseDispatchAsync)));
        sim.OnCall = name =>
        {
            if (name == lateCall)
            {
                sim.OnCall = null;
                sim.RunAlone(0, "a");
                isRefused = true;
                sim.Retry(0, runId, "a");
                sim.ShouldFail = null;
            }
        };

        // Act
        await Record.ExceptionAsync(() => sim.TriggerDirectlyAsync(0, runId));
        var afterwards = (sim.Statuses(runId)["a"], sim.QueuedKeys.Count);
        sim.RecoverWithoutRestart(0, workers: 1);

        // Assert
        Assert.Null(sim.OnCall);
        Assert.Equal((StepStatus.Running, 0), afterwards);
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Equal(["a", "a", "b"], sim.Executions.Select(e => e.Key));
    }
}
