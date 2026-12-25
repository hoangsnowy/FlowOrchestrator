using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// The in-memory runtime on a durable store: a restart loses the queue, and startup recovery has to find the steps that were in it.
/// </summary>
public sealed class InProcessQueueRecoveryTests
{
    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000e2");

    private static async Task<(InterleavingSim Sim, IFlowDefinition Flow, Guid RunId)> StartAsync(StepCollection steps)
    {
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9) { LosesQueue = true };
        var flow = Flow(FlowId, "1", steps);
        await sim.StartReplicaAsync(0, flow, recover: false);
        return (sim, flow, sim.Trigger(0));
    }

    [Theory]
    [InlineData(nameof(IFlowRunControlStore.GetRunControlAsync), false, false)]
    [InlineData(nameof(IFlowRunControlStore.GetRunControlAsync), false, true)]
    [InlineData(nameof(IFlowRunStore.TryRecordLeasedStepStartAsync), false, false)]
    [InlineData(nameof(IFlowRunStore.TryRecordLeasedStepStartAsync), false, true)]
    [InlineData(nameof(IFlowRunStore.TryRecordLeasedStepStartAsync), true, false)]
    [InlineData(nameof(IFlowRunStore.TryRecordLeasedStepStartAsync), true, true)]
    public async Task ACallThatFailsAsTheStepStarts_WhetherItTookEffectOrNot_DoesNotLoseTheStep(string call, bool afterEffect, bool dies)
    {
        // Arrange
        var (sim, flow, runId) = await StartAsync(new StepCollection { ["a"] = Work(), ["b"] = Work("a") });
        sim.ShouldFail = (name, after) => name == call && after == afterEffect;

        // Act
        sim.RunAlone(0, "a");
        sim.ShouldFail = null;
        if (dies)
        {
            sim.KillAll();
            sim.StopReplica(0);
            await sim.StartReplicaAsync(0, flow, recover: true);
        }

        for (var i = 0; i < 3; i++)
        {
            sim.RecoverWithoutRestart(0, workers: 1);
        }

        // Assert
        Assert.Equal(["a", "b"], sim.Executions.Select(e => e.Key));
        Assert.Equal("Succeeded", sim.RunStatus(runId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnIterationWhoseOnlyStepWasClaimed_WhenTheProcessDied_RunsAfterTheRestart_ThoughALaterOneHasBegun(bool deploysAnotherBody)
    {
        // Arrange - the claim is old enough to be released, and its ledger row goes with it. Two iterations before it have begun: the search for the first one that
        // has not begun looks at 0, 1 and 3, and does not see the gap.
        static StepCollection Steps(StepCollection body)
        {
            var loop = Loop(2, body);
            loop.ForEach = new List<object?> { 1L, 2L, 3L, 4L, 5L };
            return new StepCollection { ["each"] = loop, ["z"] = Work("each") };
        }

        var (sim, flow, runId) = await StartAsync(Steps(new StepCollection { ["x"] = Work() }));
        sim.RunAlone(0, "each");
        sim.RunAlone(0, "each.0.x");
        sim.RunAlone(0, "each.1.x");
        Assert.NotNull(await sim.Store.TryAcquireStepLeaseAsync(runId, "each.2.x", "dead", TimeSpan.FromMinutes(1)));
        sim.RunAlone(0, "each.3.x");
        var next = deploysAnotherBody ? Flow(FlowId, "2", Steps(new StepCollection { ["x"] = Work(), ["y"] = Work("x") })) : flow;

        // Act
        sim.KillAll();
        sim.StopReplica(0);
        sim.Advance(TimeSpan.FromMinutes(5));
        await sim.StartReplicaAsync(1, next, recover: true);
        for (var i = 0; i < 4; i++)
        {
            sim.RecoverWithoutRestart(1, workers: 1);
        }

        // Assert
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Equal(
            ["each.0.x", "each.1.x", "each.2.x", "each.3.x", "each.4.x", "z"],
            sim.Executions.Select(e => e.Key).Where(key => !key.EndsWith(".y", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ADeployThatRenamesTheStepOfALoop_DoesNotStartEveryFinishedIterationAtOnce()
    {
        // Arrange - no iteration has a row of the new body, the finished ones included
        static StepCollection Steps(string bodyStep)
        {
            var loop = Loop(1, new StepCollection { [bodyStep] = Work() });
            loop.ForEach = new List<object?> { 1L, 2L, 3L, 4L, 5L, 6L };
            return new StepCollection { ["each"] = loop };
        }

        var (sim, _, _) = await StartAsync(Steps("a"));
        foreach (var key in new[] { "each", "each.0.a", "each.1.a", "each.2.a", "each.3.a" })
        {
            sim.RunAlone(0, key);
        }

        // Act
        sim.KillAll();
        sim.StopReplica(0);
        await sim.StartReplicaAsync(1, Flow(FlowId, "2", Steps("b")), recover: true);

        // Assert - the limit is one iteration at a time
        Assert.Single(sim.QueuedKeys.Select(key => key[..key.LastIndexOf('.')]).Distinct());
    }

    [Fact]
    public async Task AWaitingStep_WhoseLedgerRowAWorkerRenewsDuringRecovery_IsNotSentTwice()
    {
        // Arrange
        var (sim, flow, runId) = await StartAsync(new StepCollection { ["a"] = Work() });
        sim.Outcome = static (_, _) => StepStatus.Pending;
        sim.RunAlone(0, "a");
        var isReleased = false;
        sim.OnCall = name =>
        {
            if (!isReleased && name == nameof(IFlowRunStore.GetDispatchedStepKeysAsync))
            {
                isReleased = true;
                sim.Store.ReleaseDispatchAsync(runId, "a").GetAwaiter().GetResult();
            }
            else if (isReleased && name == nameof(IFlowRunRuntimeStore.IsStepClaimedAsync))
            {
                sim.OnCall = null;
                Assert.True(sim.Store.TryRecordDispatchAsync(runId, "a").GetAwaiter().GetResult());
            }
        };

        // Act
        await sim.StartReplicaAsync(1, flow, recover: true);

        // Assert
        Assert.Null(sim.OnCall);
        Assert.Single(sim.QueuedKeys);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AProcessThatDiesWhileItStartsAnIterationWithTwoEntrySteps_GoesOnAfterTheRestart(int diesAtDispatch)
    {
        // Arrange
        var loop = Loop(1, new StepCollection { ["x"] = Work(), ["y"] = Work() });
        loop.ForEach = new List<object?> { 1L, 2L };
        var (sim, flow, runId) = await StartAsync(new StepCollection { ["each"] = loop, ["z"] = Work("each") });
        var dispatches = 0;
        sim.ShouldFail = (call, after) => call == nameof(IFlowRunStore.TryRecordDispatchAsync) && !after && ++dispatches == diesAtDispatch;
        sim.RunAlone(0, "each");
        sim.ShouldFail = null;

        // Act
        sim.KillAll();
        sim.StopReplica(0);
        await sim.StartReplicaAsync(1, flow, recover: true);
        for (var i = 0; i < 3; i++)
        {
            sim.RecoverWithoutRestart(1, workers: 1);
        }

        // Assert
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Equal(["each.0.x", "each.0.y", "each.1.x", "each.1.y", "z"], sim.Executions.Select(e => e.Key).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ARunWhoseLastStepIsAboutToStart_IsNotClosedByAHostThatStarts()
    {
        // Arrange - d runs after a failed a, and another host has it already when an operator's retry of a succeeds. So nothing satisfies d any more, and it runs all the same.
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9)
        {
            Outcome = static (key, attempt) => key == "a" && attempt == 1 ? StepStatus.Failed : StepStatus.Succeeded
        };
        var d = Work("a");
        d.RunAfter["a"] = new RunAfterCondition { Statuses = [StepStatus.Failed] };
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["d"] = d });
        await sim.StartReplicaAsync(0, flow, recover: false);
        var runId = sim.Trigger(0);
        sim.RunAlone(0, "a");
        sim.DropMessage("d");
        var lease = await sim.Store.TryAcquireStepLeaseAsync(runId, "d", "another host", TimeSpan.FromMinutes(5));
        sim.Retry(0, runId, "a");
        sim.RunAlone(0, "a");

        // Act
        await sim.StartReplicaAsync(1, flow, recover: true);
        var afterwards = sim.RunStatus(runId);
        var hasStarted = await sim.Store.TryRecordLeasedStepStartAsync(lease!, "Work", null, null, null);

        // Assert
        Assert.Equal(StepStatus.Succeeded, sim.Statuses(runId)["a"]);
        Assert.Equal("Running", afterwards);
        Assert.True(hasStarted);
    }
}
