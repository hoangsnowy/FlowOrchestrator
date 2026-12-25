using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// A step that polls fails, and the worker fails too, half way through what follows from that. Its message, one of a scheduled check, is delivered again. When an
/// operator has retried the step meanwhile, that message may be the one that runs it, and has to finish what the attempt before left undone, as the retry's own would.
/// </summary>
public sealed class RetryRunByAPollMessageTests
{
    private const string B = "each.0.b";

    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000af");

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task TheMessageOfACheck_ThatRunsARetriedStep_FinishesWhatTheAttemptBeforeLeft(bool waitsAgain, bool hasLeases)
    {
        // Arrange - b waits once and fails. c is skipped by its clause, whatever b does, so the retry leaves it alone; e runs after the skip, and is not sent.
        // In a loop, because nobody looks at the whole graph again before the loop has ended.
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: hasLeases ? 1e-9 : 0);
        var c = Work("b");
        c.RunAfter["b"] = new RunAfterCondition { Statuses = [StepStatus.Succeeded, StepStatus.Failed], When = "1 == 2" };
        var e = Work("c");
        e.RunAfter["c"] = new RunAfterCondition { Statuses = [StepStatus.Skipped] };
        var loop = Loop(1, new StepCollection { ["b"] = Work(), ["c"] = c, ["e"] = e });
        loop.ForEach = new List<object?> { 1 };
        var flow = Flow(FlowId, "1", new StepCollection { ["each"] = loop });
        sim.Outcome = (key, attempt) => (key, attempt) switch
        {
            (B, 1) => StepStatus.Pending,
            (B, 2) => StepStatus.Failed,
            (B, 3) when waitsAgain => StepStatus.Pending,
            _ => StepStatus.Succeeded,
        };
        await sim.StartReplicaAsync(0, flow, recover: false);
        var runId = sim.Trigger(0);
        sim.RunAlone(0, "each");
        sim.RunAlone(0, B);
        var isSkipped = false;
        sim.OnCall = name => isSkipped |= name == nameof(IFlowRunRuntimeStore.TryRecordSkippedStepAsync);
        sim.ShouldFail = (call, after) => isSkipped && !after && call == nameof(IFlowRunStore.TryRecordDispatchAsync);
        sim.RunAlone(0, B);
        if (!hasLeases)
        {
            // Without a fault rate, the simulation does not deliver a failed message again by itself.
            sim.Redeliver(runId, B, sameMessage: true);
        }

        sim.ShouldFail = static (call, _) => call == "Enqueue";
        sim.Retry(0, runId, B);
        sim.ShouldFail = null;
        var before = (sim.Statuses(runId)[B], sim.Statuses(runId)["each.0.c"], string.Join(",", sim.QueuedKeys));

        // Act - the only message is that of the check
        sim.RunAlone(0, B);
        var queued = sim.QueuedKeys.ToList();
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal((StepStatus.Running, StepStatus.Skipped, B), before);
        Assert.Contains("each.0.e", queued);
        Assert.Single(sim.Executions, x => x.Key == "each.0.e");
        Assert.Equal("Succeeded", sim.RunStatus(runId));
    }

    [Fact]
    public async Task ACheckThatFindsItsStepRunning_DoesNotStartTheWaitForASignalAnew()
    {
        // Arrange - a waits, but the worker could not write that down
        var wait = Work();
        wait.Type = WaitForSignalHandler.StepTypeName;
        var (sim, runId) = await StartWaitThatIsNotWrittenDownAsync(new StepCollection { ["a"] = wait });
        var before = sim.Statuses(runId)["a"];
        sim.SignalClock.Now += TimeSpan.FromSeconds(10);

        // Act
        sim.RunAlone(0, "a");

        // Assert
        Assert.Equal(StepStatus.Running, before);
        Assert.Equal((StepStatus.Failed, "Failed"), (sim.Statuses(runId)["a"], sim.RunStatus(runId)));
        Assert.Empty(sim.QueuedKeys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACheckThatFindsItsStepRunning_GivesTheRunNoMoreTime(bool isDeclaredTimedOut)
    {
        // Arrange - the same with a poll, in a run whose time is up; b may have been skipped for that already
        var (sim, runId) = await StartWaitThatIsNotWrittenDownAsync(new StepCollection { ["a"] = Work(), ["b"] = Work(), ["c"] = Work("a") });
        await sim.Store.ExtendDeadlineAsync(runId, DateTimeOffset.UtcNow.AddMinutes(-5));
        if (isDeclaredTimedOut)
        {
            sim.RunAlone(0, "b");
        }

        // Act
        sim.RunAlone(0, "a");
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal("TimedOut", sim.RunStatus(runId));
        Assert.Equal(["a"], sim.Executions.Select(x => x.Key));
    }

    /// <summary>Starts a run whose step a waits after its first execution, which could not be recorded.</summary>
    private static async Task<(InterleavingSim Sim, Guid RunId)> StartWaitThatIsNotWrittenDownAsync(StepCollection steps)
    {
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9)
        {
            Outcome = static (key, attempt) => key == "a" && attempt == 1 ? StepStatus.Pending : StepStatus.Succeeded
        };
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", steps), recover: false);
        var runId = sim.Trigger(0);
        sim.ShouldFail = static (call, after) => call == nameof(IFlowRunRuntimeStore.TryRecordLeasedStepCompleteAsync) && !after;
        sim.RunAlone(0, "a");
        sim.ShouldFail = null;
        return (sim, runId);
    }
}
