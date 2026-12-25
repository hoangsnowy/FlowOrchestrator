using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// A worker is held up for longer than its lease lasts, between two of its store calls. Another worker takes the step over and finishes it. The first one goes on
/// where it was, and must not undo that.
/// </summary>
public sealed class StalledWorkerTests
{
    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000e1");

    [Fact]
    public async Task AWorkerHeldUpBeforeItsStart_DoesNotReopenTheStepThatAnotherOneFinished()
    {
        // Arrange
        var (sim, runId) = await StartAsync();
        HoldUpBefore(sim, runId, name => name is nameof(IFlowRunStore.TryRecordLeasedStepStartAsync) or nameof(IFlowRunStore.RecordStepStartAsync));

        // Act
        sim.RunIndexAlone(0, 0);
        var afterwards = sim.Statuses(runId)["a"];
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal(StepStatus.Succeeded, afterwards);
        Assert.Equal(["a", "b"], sim.Executions.Select(e => e.Key));
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        var step = (await sim.Store.GetRunDetailAsync(runId))!.Steps!.Single(s => s.StepKey == "a");
        Assert.Equal(("Succeeded", 1), (step.Status, step.AttemptCount));
    }

    [Fact]
    public async Task AWorkerHeldUpBeforeItLooksAtACancelledRun_DoesNotSkipTheStepThatAnotherOneFinished()
    {
        // Arrange
        var (sim, runId) = await StartAsync();
        HoldUpBefore(sim, runId, name => name == nameof(IFlowRunControlStore.GetRunControlAsync), () => sim.Store.RequestCancelAsync(runId, "test"));

        // Act
        sim.RunIndexAlone(0, 0);
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal(["a"], sim.Executions.Select(e => e.Key));
        Assert.Equal((StepStatus.Succeeded, StepStatus.Skipped), (sim.Statuses(runId)["a"], sim.Statuses(runId)["b"]));
        Assert.Equal("Cancelled", sim.RunStatus(runId));
    }

    [Theory]
    [InlineData(nameof(IFlowRunRuntimeStore.GetStepStatusesAsync))]
    [InlineData(nameof(IFlowRunControlStore.GetRunControlAsync))]
    public async Task AMessageOfAStepWhoseRetryWasTakenBack_EndsTheRun_WhenTheRetryCouldNot(string failingCall)
    {
        // Arrange - the answer to the retry is lost, and with it the ledger row, as in a store that resets a step in several calls. Before the retry looks at what
        // became of it, a message of the first attempt starts the step, cannot, and gives it back to come again later. So the retry records the step as failed
        // again, and then it cannot go on from there either
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9);
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["b"] = Work("a"), ["c"] = Work("b") });
        sim.Outcome = static (_, _) => StepStatus.Failed;
        await sim.StartReplicaAsync(0, flow, recover: false);
        var runId = sim.Trigger(0);
        sim.Redeliver(runId, "a", sameMessage: true);
        sim.RunAlone(0, "a");
        var isTakenBack = false;
        var hasStarted = false;
        sim.OnCall = name =>
        {
            isTakenBack |= name == nameof(IFlowRunStore.TryCompleteRunningStepAsync);
            if (name == nameof(IFlowRunStore.IsStepDispatchedAsync) && !hasStarted)
            {
                hasStarted = true;
                sim.RunAlone(0, "a");
                sim.Store.ReleaseDispatchAsync(runId, "a").GetAwaiter().GetResult();
            }
        };
        sim.ShouldFail = (call, after) => (after && call is nameof(IFlowRunStore.TryRetryStepAsync) or nameof(IFlowRunStore.TryRecordLeasedStepStartAsync))
            || (isTakenBack && call == failingCall);
        sim.Retry(0, runId, "a");
        sim.OnCall = null;
        sim.ShouldFail = null;
        Assert.True(isTakenBack);
        Assert.Equal(("Running", StepStatus.Failed), (sim.RunStatus(runId), sim.Statuses(runId)["a"]));

        // Act
        sim.RunAlone(0, "a");

        // Assert
        Assert.Equal("Failed", sim.RunStatus(runId));
        Assert.Equal((StepStatus.Failed, StepStatus.Skipped, StepStatus.Skipped), (sim.Statuses(runId)["a"], sim.Statuses(runId)["b"], sim.Statuses(runId)["c"]));
        Assert.Single(sim.Executions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALeftOverMessageOfAStepWhoseRetryWasTakenBack_EndsTheRun_AlsoWhenItIsAReCheck(bool isRecheck)
    {
        // Arrange - as above, but the step was executed by another message, and the start of this one fails before it takes effect
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9);
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["b"] = Work("a") });
        sim.Outcome = static (_, _) => StepStatus.Failed;
        await sim.StartReplicaAsync(0, flow, recover: false);
        var runId = sim.Trigger(0);
        sim.Drain(workers: 1);
        var message = new StepInstance("a", "Work") { RunId = runId };
        if (isRecheck)
        {
            message.Inputs[FlowOrchestratorEngine.RecheckInput] = true;
        }

        RetryAndFaultFuzzTests.Field<List<(IStepInstance Step, string MessageId)>>(sim, "_queue").Add((message, "left over"));
        var isTakenBack = false;
        var hasStarted = false;
        sim.OnCall = name =>
        {
            isTakenBack |= name == nameof(IFlowRunStore.TryCompleteRunningStepAsync);
            if (name == nameof(IFlowRunStore.IsStepDispatchedAsync) && !hasStarted)
            {
                hasStarted = true;
                sim.RunAlone(0, "a");
                sim.Store.ReleaseDispatchAsync(runId, "a").GetAwaiter().GetResult();
            }
        };
        sim.ShouldFail = (call, after) => call switch
        {
            nameof(IFlowRunStore.TryRetryStepAsync) => after,
            nameof(IFlowRunStore.TryRecordLeasedStepStartAsync) => !after,
            nameof(IFlowRunRuntimeStore.GetStepStatusesAsync) => isTakenBack,
            _ => false,
        };
        sim.Retry(0, runId, "a");
        sim.OnCall = null;
        sim.ShouldFail = null;
        Assert.True(isTakenBack);
        Assert.Equal(("Running", StepStatus.Failed), (sim.RunStatus(runId), sim.Statuses(runId)["a"]));

        // Act
        sim.RunAlone(0, "a");

        // Assert
        Assert.Equal(("Failed", StepStatus.Skipped), (sim.RunStatus(runId), sim.Statuses(runId)["b"]));
        Assert.Single(sim.Executions);
    }

    [Fact]
    public async Task AWorkerThatSawARunOutOfTime_DoesNotEndTheLoopOfARunThatWasGivenANewDeadline()
    {
        // Arrange - an operator retries another step while the worker stands still, and somebody else executes the step
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9);
        var flow = Flow(FlowId, "1", new StepCollection { ["f"] = Work(), ["each"] = Loop(2, new StepCollection { ["x"] = Work() }), ["z"] = Work("each") });
        sim.Outcome = static (key, attempt) => key == "f" && attempt == 1 ? StepStatus.Failed : StepStatus.Succeeded;
        await sim.StartReplicaAsync(0, flow, recover: false);
        await sim.StartReplicaAsync(1, flow, recover: false);
        var runId = sim.Trigger(0);
        sim.RunAlone(0, "f");
        sim.RunAlone(0, "each");
        sim.Redeliver(runId, "each.0.x", sameMessage: true);
        await sim.Store.MarkTimedOutAsync(runId, "deadline");
        sim.OnCall = name =>
        {
            if (name == nameof(IFlowRunStore.TryRecordLeasedStepStartAsync))
            {
                sim.OnCall = null;
                sim.Advance(TimeSpan.FromMinutes(5));
                sim.Retry(1, runId, "f");
                sim.RunAlone(1, "each.0.x");
            }
        };

        // Act
        sim.RunAlone(0, "each.0.x");
        var loopAfterwards = sim.Statuses(runId)["each"];
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal(StepStatus.Running, loopAfterwards);
        Assert.Equal(("Succeeded", StepStatus.Succeeded, StepStatus.Succeeded), (sim.RunStatus(runId), sim.Statuses(runId)["each"], sim.Statuses(runId)["z"]));
    }

    [Theory]
    [InlineData(nameof(IFlowRunControlStore.GetRunControlAsync))]
    [InlineData(nameof(IFlowRunStore.TryRecordLeasedStepStartAsync))]
    public async Task ARetriedLoop_ThatALateMessageSettlesJustBeforeItStarts_IsNotStartedAgain(string before)
    {
        // Arrange - the loop was failed by hand while its child was at work; the child has succeeded since, and the loop is retried
        var loop = Loop(1, new StepCollection { ["x"] = Work() });
        loop.ForEach = new List<object?> { 1L };
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9);
        var flow = Flow(FlowId, "1", new StepCollection { ["each"] = loop });
        await sim.StartReplicaAsync(0, flow, recover: false);
        await sim.StartReplicaAsync(1, flow, recover: false);
        var runId = sim.Trigger(0);
        sim.RunAlone(0, "each");
        Assert.True(await sim.Store.TryCompleteRunningStepAsync(runId, "each", "Failed", null, "planned"));
        sim.RunAlone(0, "each.0.x");
        sim.Retry(0, runId, "each");
        sim.Redeliver(runId, "each.0.x", sameMessage: true);
        sim.OnCall = name =>
        {
            if (name == before)
            {
                sim.OnCall = null;
                sim.RunAlone(1, "each.0.x");
                Assert.Equal((StepStatus.Succeeded, "Succeeded"), (sim.Statuses(runId)["each"], sim.RunStatus(runId)));
            }
        };

        // Act
        sim.RunAlone(0, "each");
        var afterwards = (sim.Statuses(runId)["each"], sim.RunStatus(runId));
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal((StepStatus.Succeeded, "Succeeded"), afterwards);
        Assert.Equal(1, (await sim.Store.GetRunDetailAsync(runId))!.Steps!.Single(s => s.StepKey == "each").AttemptCount);
        Assert.Single(sim.Executions);
    }

    private static async Task<(InterleavingSim Sim, Guid RunId)> StartAsync()
    {
        // A fault rate turns the leases on; at this one no call ever fails.
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9);
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["b"] = Work("a") });
        await sim.StartReplicaAsync(0, flow, recover: false);
        await sim.StartReplicaAsync(1, flow, recover: false);
        return (sim, sim.Trigger(0));
    }

    /// <summary>Lets the lease expire just before a call, and the other replica run the step from a second copy of its message.</summary>
    private static void HoldUpBefore(InterleavingSim sim, Guid runId, Func<string, bool> isCall, Func<Task>? afterwards = null)
    {
        sim.Redeliver(runId, "a", sameMessage: true);
        sim.OnCall = name =>
        {
            if (isCall(name))
            {
                sim.OnCall = null;
                sim.Advance(TimeSpan.FromMinutes(5));
                sim.RunIndexAlone(1, 0);
                Assert.Equal(StepStatus.Succeeded, sim.Statuses(runId)["a"]);
                afterwards?.Invoke().GetAwaiter().GetResult();
            }
        };
    }
}
