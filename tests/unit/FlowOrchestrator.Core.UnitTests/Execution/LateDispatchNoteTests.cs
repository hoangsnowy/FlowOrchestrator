using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Hosting.Internal;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.Logging.Abstractions;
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHostThatPutsAMessageBack_AndIsHeldUp_LeavesARetryTheQueueRefusedToTheSweep(bool isReportedAsRefused)
    {
        // Arrange - host 0 does not know a. The queue takes the message back, and may say that it did not; host 1 runs the step from it before host 0 goes on.
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9);
        sim.Outcome = static (key, attempt) => key == "a" && attempt == 1 ? StepStatus.Failed : StepStatus.Succeeded;
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["s"] = Work() }), recover: false);
        await sim.StartReplicaAsync(1, Flow(FlowId, "2", new StepCollection { ["s"] = Work(), ["a"] = Work("s") }), recover: false);
        var runId = sim.Trigger(1);
        sim.RunAlone(1, "s");
        sim.ShouldFail = (call, after) =>
        {
            if (call != "Enqueue" || !after)
            {
                return false;
            }

            FailAndRefuseTheRetry(sim, replica: 1, runId);
            return isReportedAsRefused;
        };

        // Act - nobody delivers the first message again
        sim.RunAlone(0, "a");
        sim.DropMessage("a");
        var afterwards = sim.Statuses(runId)["a"];
        sim.StopReplica(0);
        sim.RecoverWithoutRestart(1, workers: 1);

        // Assert
        Assert.Equal(StepStatus.Running, afterwards);
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Equal(["s", "a", "a"], sim.Executions.Select(e => e.Key));
    }

    [Fact]
    public async Task AWorkerWhoseStartFailed_AndThatIsHeldUp_LeavesARetryTheQueueRefusedToTheSweep()
    {
        // Arrange - two copies of the message; the start of the first fails in the store, and the second runs the step as soon as the first has let go of it
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9);
        sim.Outcome = static (key, attempt) => key == "a" && attempt == 1 ? StepStatus.Failed : StepStatus.Succeeded;
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["a"] = Work() }), recover: false);
        var runId = sim.Trigger(0);
        sim.Redeliver(runId, "a", sameMessage: true);
        sim.ShouldFail = (call, after) =>
        {
            if (call == nameof(IFlowRunRuntimeStore.ReleaseStepLeaseAsync) && after)
            {
                FailAndRefuseTheRetry(sim, replica: 0, runId);
            }

            return call == nameof(IFlowRunStore.TryRecordLeasedStepStartAsync) && !after;
        };

        // Act - nobody delivers the first message again
        sim.RunAlone(0, "a");
        sim.DropMessage("a");
        var afterwards = sim.Statuses(runId)["a"];
        sim.RecoverWithoutRestart(0, workers: 1);

        // Assert
        Assert.Equal(StepStatus.Running, afterwards);
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Equal(["a", "a"], sim.Executions.Select(e => e.Key));
    }

    [Fact]
    public async Task ARetryWhoseAnswerWasLost_StillHappens_WhenAMessageOfTheFirstAttemptCannotStart()
    {
        // Arrange - before the retry looks at what became of it, the message starts the step, does not hear that it could, and gives it back
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9);
        sim.Outcome = static (key, attempt) => key == "a" && attempt == 1 ? StepStatus.Failed : StepStatus.Succeeded;
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["b"] = Work("a") }), recover: false);
        var runId = sim.Trigger(0);
        sim.Redeliver(runId, "a", sameMessage: true);
        sim.RunAlone(0, "a");
        sim.OnCall = name =>
        {
            if (name == nameof(IFlowRunStore.IsStepDispatchedAsync))
            {
                sim.OnCall = null;
                sim.RunAlone(0, "a");
            }
        };
        sim.ShouldFail = static (call, after) => after && call is nameof(IFlowRunStore.TryRetryStepAsync) or nameof(IFlowRunStore.TryRecordLeasedStepStartAsync);

        // Act - nobody delivers the message again
        sim.Retry(0, runId, "a");
        sim.ShouldFail = null;
        sim.DropMessage("a");
        var afterwards = sim.Statuses(runId)["a"];
        sim.RecoverWithoutRestart(0, workers: 1);

        // Assert
        Assert.Null(sim.OnCall);
        Assert.Equal(StepStatus.Running, afterwards);
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Equal(["a", "a", "b"], sim.Executions.Select(e => e.Key));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ACheckTheQueueTakesMinutesOver_IsNotSentOnceMore_WhenTheFirstSenderHasSpoken(bool isSentByTheSweep, bool isRefusedAfterAll)
    {
        // Arrange - a waits, and the queue hangs on its next check until the sweep has taken the row
        var (sim, flow, _) = await StartWaitingStepAsync();
        sim.OnCall = name =>
        {
            if (name == "Enqueue")
            {
                sim.OnCall = null;
                sim.Advance(TimeSpan.FromMinutes(2));
                sim.ShouldFail = (call, after) => call == "Enqueue" && !after && !isSentByTheSweep;
                Assert.Equal(isSentByTheSweep ? 1 : 0, SweepAsync(sim, flow).GetAwaiter().GetResult());
                sim.ShouldFail = (call, after) => call == "Enqueue" && !after && isRefusedAfterAll;
            }
        };

        // Act
        sim.RunAlone(0, "a");
        sim.ShouldFail = null;
        var queued = sim.QueuedKeys.Count;
        sim.Advance(TimeSpan.FromMinutes(2));
        var sentOnceMore = await SweepAsync(sim, flow);

        // Assert - both messages when both hand-offs got through; that of the sweep and the one that is delivered again when the first was refused
        Assert.Null(sim.OnCall);
        Assert.Equal(isSentByTheSweep ? 2 : 1, queued);
        Assert.Equal(0, sentOnceMore);
    }

    [Fact]
    public async Task ACheckTheQueueRefuses_WhileTheSweepIsSendingIt_IsNotSentAThirdTime()
    {
        // Arrange - the queue hangs on the next check of a. The sweep has taken the row and is waiting for the queue as well when the first sender is refused.
        var (sim, flow, _) = await StartWaitingStepAsync();
        var queueAnswers = new TaskCompletionSource();
        var sweep = Task.FromResult(0);
        sim.OnCall = name =>
        {
            if (name == "Enqueue")
            {
                sim.OnCall = null;
                sim.Advance(TimeSpan.FromMinutes(2));
                sweep = SweepAsync(sim, flow, new SlowQueue(sim.Dispatcher, queueAnswers.Task));
                sim.ShouldFail = static (call, after) => call == "Enqueue" && !after;
            }
        };

        // Act
        sim.RunAlone(0, "a");
        sim.ShouldFail = null;
        queueAnswers.SetResult();
        var sent = await sweep;
        sim.Advance(TimeSpan.FromMinutes(2));
        var sentOnceMore = await SweepAsync(sim, flow);

        // Assert - the message of the sweep, and the one that is delivered again
        Assert.Equal((1, 0), (sent, sentOnceMore));
        Assert.Equal(["a", "a"], sim.QueuedKeys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMessageThatIsPutBack_IsNotedAsSent_WhenItsSenderCouldNot(bool waits)
    {
        // Arrange - the note about a is lost, for its first dispatch or for its next check, and the message comes to a host that does not know a
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9) { Outcome = static (key, _) => key == "a" ? StepStatus.Pending : StepStatus.Succeeded };
        var latest = Flow(FlowId, "2", new StepCollection { ["s"] = Work(), ["a"] = Work("s") });
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["s"] = Work() }), recover: false);
        await sim.StartReplicaAsync(1, latest, recover: false);
        _ = sim.Trigger(1);
        if (waits)
        {
            sim.RunAlone(1, "s");
        }

        sim.ShouldFail = static (call, after) => call == nameof(IFlowRunStore.AnnotateDispatchAsync) && !after;
        sim.RunAlone(1, waits ? "a" : "s");
        sim.ShouldFail = null;

        // Act
        sim.RunAlone(0, "a");
        sim.Advance(TimeSpan.FromMinutes(2));
        var sentOnceMore = await SweepAsync(sim, latest);

        // Assert
        Assert.Equal(0, sentOnceMore);
        Assert.Equal(["a"], sim.QueuedKeys);
    }

    /// <summary>Another worker runs a from the message that is queued, and it fails. An operator retries it, and the queue refuses.</summary>
    private static void FailAndRefuseTheRetry(InterleavingSim sim, int replica, Guid runId)
    {
        sim.ShouldFail = null;
        sim.RunAlone(replica, "a");
        Assert.Equal(StepStatus.Failed, sim.Statuses(runId)["a"]);
        sim.ShouldFail = static (call, after) => call == "Enqueue" && !after;
        sim.Retry(replica, runId, "a");
        sim.ShouldFail = null;
    }

    private static async Task<(InterleavingSim Sim, IFlowDefinition Flow, Guid RunId)> StartWaitingStepAsync()
    {
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9) { Outcome = static (_, _) => StepStatus.Pending };
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Work() });
        await sim.StartReplicaAsync(0, flow, recover: false);
        return (sim, flow, sim.Trigger(0));
    }

    /// <summary>One pass of the sweep of unsent dispatches.</summary>
    /// <returns>How many it sent.</returns>
    private static Task<int> SweepAsync(InterleavingSim sim, IFlowDefinition flow, IStepDispatcher? queue = null)
        => new UnsentDispatchRecoverer(sim.Store, new FlowRegistry([flow]), queue ?? sim.Dispatcher, sim.Outputs, NullLogger.Instance)
            .RecoverAsync(TimeSpan.FromMinutes(1), CancellationToken.None);

    /// <summary>A queue that takes nothing before <paramref name="answers"/> has ended.</summary>
    private sealed class SlowQueue(IStepDispatcher inner, Task answers) : IStepDispatcher
    {
        public async ValueTask<string?> EnqueueStepAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step, CancellationToken ct = default)
        {
            await answers;
            return await inner.EnqueueStepAsync(context, flow, step, ct);
        }

        public ValueTask<string?> ScheduleStepAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step, TimeSpan delay, CancellationToken ct = default)
            => throw new NotSupportedException();
    }
}
