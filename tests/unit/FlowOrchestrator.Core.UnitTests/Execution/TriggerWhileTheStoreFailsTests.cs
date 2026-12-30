using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Storage;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// Starting a run of a flow that is not pinned while the store fails: the run is recorded, or the caller hears that it was not started and can send the request again.
/// Before 2.3 the steps ran without a run, which nobody could see, recover, signal or cancel.
/// </summary>
public sealed class TriggerWhileTheStoreFailsTests
{
    private const string Key = "order-7";

    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000e1");

    private static async Task<InterleavingSim> StartAsync()
    {
        var sim = new InterleavingSim(seed: 1, yieldInStores: false);
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["a"] = Work() }), recover: false);
        return sim;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunThatCannotBeRecordedOnce_IsStartedAllTheSame(bool afterEffect)
    {
        // Arrange
        var sim = await StartAsync();
        var writes = 0;
        sim.ShouldFail = (call, after) => call == nameof(IFlowRunStore.StartRunAsync) && after == afterEffect && writes++ == 0;
        var runId = Guid.NewGuid();

        // Act
        var result = await sim.TriggerDirectlyAsync(0, runId, Key);
        sim.Drain(workers: 1);

        // Assert - when only the answer was lost, the run is not written a second time.
        Assert.Equal((runId, false), (result.RunId, result.Duplicate));
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Single(sim.Executions);
    }

    [Fact]
    public async Task ARunThatCannotBeRecorded_FailsTheTrigger_NoStepRuns_AndTheSameRequestCanBeSentAgain()
    {
        // Arrange
        var sim = await StartAsync();
        sim.ShouldFail = static (call, after) => call == nameof(IFlowRunStore.StartRunAsync) && !after;
        var runId = Guid.NewGuid();

        // Act
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, runId, Key));
        sim.ShouldFail = null;
        sim.Drain(workers: 1);
        var executedBefore = sim.Executions.Count;
        var again = await sim.TriggerDirectlyAsync(0, Guid.NewGuid(), Key);
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal(0, executedBefore);
        Assert.Null(await sim.Store.GetRunAsync(runId));
        Assert.False(again.Duplicate);
        Assert.Equal("Succeeded", sim.RunStatus(again.RunId!.Value));
    }

    [Fact]
    public async Task ARunWhoseWriteWasReportedAsFailedTwice_ButIsThere_GoesOn()
    {
        // Arrange - the write goes through each time, and so its second one finds the run; only the answers are lost.
        var sim = await StartAsync();
        var reads = 0;
        sim.ShouldFail = (call, after) => call == nameof(IFlowRunStore.StartRunAsync) ? after : call == nameof(IFlowRunStore.GetRunAsync) && !after && reads++ == 0;
        var runId = Guid.NewGuid();

        // Act
        var result = await sim.TriggerDirectlyAsync(0, runId);
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal(runId, result.RunId);
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Single(sim.Executions);
    }

    [Fact]
    public async Task ARunThatIsThereAlthoughTheTriggerFailed_IsClosed()
    {
        // Arrange - both writes go through and nobody hears of it. Startup recovery would start the run later, without its payload, beside that of the repeated request.
        var sim = await StartAsync();
        var reads = 0;
        sim.ShouldFail = (call, after) => call == nameof(IFlowRunStore.StartRunAsync) ? after : call == nameof(IFlowRunStore.GetRunAsync) && !after && reads++ < 2;
        var runId = Guid.NewGuid();

        // Act
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, runId, Key));

        // Assert
        Assert.Equal("Failed", sim.RunStatus(runId));
        Assert.Empty(sim.Executions);
    }

    [Fact]
    public async Task ATriggerWithAFixedId_WhoseRunWasClosed_DoesNotStartStepsInIt()
    {
        // Arrange - a job of Hangfire keeps the id it was made with. A database refuses the id the second time; the in-memory store does not, so the refusal is simulated.
        var sim = await StartAsync();
        var runId = Guid.NewGuid();
        await sim.Store.StartRunAsync(FlowId, "Flow", runId, "manual", null, null);
        await sim.Store.CompleteRunAsync(runId, "Failed");
        sim.ShouldFail = static (call, after) => call == nameof(IFlowRunStore.StartRunAsync) && !after;

        // Act
        await Assert.ThrowsAsync<InvalidOperationException>(() => sim.TriggerDirectlyAsync(0, runId));
        sim.Drain(workers: 1);

        // Assert
        Assert.Empty(sim.Executions);
        Assert.Equal("Failed", sim.RunStatus(runId));
    }

    [Theory]
    [InlineData(nameof(IFlowRunControlStore.RequestCancelAsync))]
    [InlineData(nameof(IFlowRunStore.CompleteRunIfActiveAsync))]
    public async Task ARunThatWasRecorded_AndCannotBeClosedAtTheFirstTry_StillFreesItsKey(string failing)
    {
        // Arrange
        var sim = await StartAsync();
        var tries = 0;
        sim.ShouldFail = (call, after) => !after && (call == nameof(IFlowRunControlStore.ConfigureRunAsync) || (call == failing && tries++ == 0));
        var runId = Guid.NewGuid();
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, runId, Key));
        sim.ShouldFail = null;

        // Act
        var again = await sim.TriggerDirectlyAsync(0, Guid.NewGuid(), Key);

        // Assert
        Assert.Equal("Failed", sim.RunStatus(runId));
        Assert.False(again.Duplicate);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunThatIsGivenUp_IsLoggedAsFailed_UnlessAWorkerHasEndedIt(bool isEndedByAWorker)
    {
        // Arrange - the first step was sent and the answer to that is lost. A fast worker can have run it, and logged the end of the run, by the time the trigger gives up.
        var log = new CapturingLogger<FlowOrchestratorEngine>();
        var sim = new InterleavingSim(seed: 1, yieldInStores: false) { EngineLogger = log };
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["a"] = Work() }), recover: false);
        var runId = Guid.NewGuid();
        sim.ShouldFail = (call, after) =>
        {
            if (call != nameof(IFlowRunStore.TryRecordDispatchAsync))
                return false;
            if (after && isEndedByAWorker)
                sim.Store.CompleteRunAsync(runId, "Succeeded").GetAwaiter().GetResult();
            return after;
        };

        // Act
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, runId, Key));

        // Assert
        Assert.Equal(isEndedByAWorker ? "Succeeded" : "Failed", sim.RunStatus(runId));
        Assert.Equal(isEndedByAWorker ? [1000] : [1000, 1001], log.Ids.Where(id => id is 1000 or 1001));
        sim.ShouldFail = null;
        Assert.Equal(isEndedByAWorker, (await sim.TriggerDirectlyAsync(0, Guid.NewGuid(), Key)).Duplicate);   // the work is done, or it is not
    }

    [Fact]
    public async Task AKeyThatCannotBeReleasedAtTheFirstTry_IsFreeAllTheSame()
    {
        // Arrange - otherwise the repeated request is answered with the run that never started
        var sim = await StartAsync();
        var releases = 0;
        sim.ShouldFail = (call, after) => !after && (call == nameof(IFlowRunStore.StartRunAsync) || (call == nameof(IFlowRunControlStore.ReleaseIdempotencyKeyAsync) && releases++ == 0));
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, Guid.NewGuid(), Key));
        sim.ShouldFail = null;

        // Act
        var again = await sim.TriggerDirectlyAsync(0, Guid.NewGuid(), Key);

        // Assert
        Assert.False(again.Duplicate);
    }

    [Theory]
    [InlineData(nameof(IFlowRunControlStore.TryRegisterIdempotencyKeyAsync))]
    [InlineData(nameof(IFlowRunControlStore.TryTakeOverStaleIdempotencyKeyAsync))]
    public async Task AKeyThatWasTakenAlthoughTheAnswerWasLost_IsFreeForTheRepeatedRequest(string lost)
    {
        // Arrange - otherwise the repeated request is a "duplicate" of a run that never started
        var sim = await StartAsync();
        if (lost == nameof(IFlowRunControlStore.TryTakeOverStaleIdempotencyKeyAsync))
        {
            // Reserved long ago by a trigger whose process has died.
            await sim.Store.TryRegisterIdempotencyKeyAsync(FlowId, "manual", Key, Guid.NewGuid());
            sim.Advance(TimeSpan.FromHours(1));
        }

        sim.ShouldFail = (call, after) => after && call == lost;
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, Guid.NewGuid(), Key));
        sim.ShouldFail = null;

        // Act
        var again = await sim.TriggerDirectlyAsync(0, Guid.NewGuid(), Key);

        // Assert
        Assert.False(again.Duplicate);
        Assert.NotNull(await sim.Store.GetRunAsync(again.RunId!.Value));
    }

    [Theory]
    [InlineData("Failed")]
    [InlineData("Cancelled")]
    public async Task ARequestWhoseFirstRunWasClosedBeforeItBegan_GetsANewRunAtOnce(string closedAs)
    {
        // Arrange - the first trigger failed and closed its run, but could not free the key any more
        var sim = await StartAsync();
        var closed = Guid.NewGuid();
        await sim.Store.StartRunAsync(FlowId, "Flow", closed, "manual", null, null);
        await sim.Store.TryRegisterIdempotencyKeyAsync(FlowId, "manual", Key, closed);
        await sim.Store.CompleteRunAsync(closed, closedAs);

        // Act
        var again = await sim.TriggerDirectlyAsync(0, Guid.NewGuid(), Key);
        sim.Drain(workers: 1);
        var third = await sim.TriggerDirectlyAsync(0, Guid.NewGuid(), Key);

        // Assert
        Assert.False(again.Duplicate);
        Assert.Equal("Succeeded", sim.RunStatus(again.RunId!.Value));
        Assert.Equal((again.RunId, true), (third.RunId, third.Duplicate));
        Assert.Single(sim.Executions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARequestWhoseFirstRunHasNotBegun_IsNoDuplicateYet(bool isRecorded)
    {
        // Arrange - the first trigger is at work, or its process has died: nobody can tell
        var sim = await StartAsync();
        var first = Guid.NewGuid();
        await sim.Store.TryRegisterIdempotencyKeyAsync(FlowId, "manual", Key, first);
        if (isRecorded)
        {
            await sim.Store.StartRunAsync(FlowId, "Flow", first, "manual", null, null);
        }

        // Act
        var early = await Assert.ThrowsAsync<InvalidOperationException>(() => sim.TriggerDirectlyAsync(0, Guid.NewGuid(), Key));
        await sim.Store.TryRecordDispatchAsync(first, "a");
        var late = await sim.TriggerDirectlyAsync(0, Guid.NewGuid(), Key);

        // Assert
        Assert.Contains(first.ToString(), early.Message, StringComparison.Ordinal);
        Assert.Equal((first, true), (late.RunId, late.Duplicate));
        Assert.Empty(sim.Executions);
    }

    [Fact]
    public async Task ARequestWhoseFirstTriggerFailedWhileItSentAStep_GetsANewRun()
    {
        // Arrange - the dispatch was recorded, but the answer was lost; the key could not be freed either. The row makes the first run look as if it had begun.
        var sim = await StartAsync();
        sim.ShouldFail = static (call, after) => call == nameof(IFlowRunStore.TryRecordDispatchAsync) ? after : call == nameof(IFlowRunControlStore.ReleaseIdempotencyKeyAsync) && !after;
        var first = Guid.NewGuid();
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, first, Key));
        sim.ShouldFail = null;
        var isRecorded = await sim.Store.IsStepDispatchedAsync(first, "a");

        // Act
        var again = await sim.TriggerDirectlyAsync(0, Guid.NewGuid(), Key);
        sim.Drain(workers: 1);

        // Assert
        Assert.True(isRecorded);
        Assert.False(again.Duplicate);
        Assert.Equal(("Failed", "Succeeded"), (sim.RunStatus(first), sim.RunStatus(again.RunId!.Value)));
        Assert.Single(sim.Executions);
    }

    [Theory]
    [InlineData(true, "Failed")]
    [InlineData(false, "Running")]
    public async Task ATriggerWithAFixedId_WhoseRunWasAbandonedWithAStepRecordedAsSent_IsRefused(bool canBeClosed, string left)
    {
        // Arrange - answered with the id of its run, the runtime would take the trigger as done
        var sim = await StartAsync();
        sim.ShouldFail = (call, after) => call == nameof(IFlowRunStore.TryRecordDispatchAsync) ? after : !canBeClosed && call == nameof(IFlowRunStore.CompleteRunIfActiveAsync) && !after;
        var runId = Guid.NewGuid();
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, runId, Key));

        // Act - a database refuses the id the second time; the in-memory store does not, so the refusal is simulated
        sim.ShouldFail = static (call, after) => call == nameof(IFlowRunStore.StartRunAsync) && !after;
        var failure = await Record.ExceptionAsync(() => sim.TriggerDirectlyAsync(0, runId, Key));

        // Assert
        Assert.IsType<InvalidOperationException>(failure);
        Assert.Equal(left, sim.RunStatus(runId));
        Assert.Empty(sim.Executions);
    }

    [Fact]
    public async Task ATriggerWithAFixedId_DeliveredAgain_LeavesItsRunAtWork()
    {
        // Arrange - the run has begun, and long ago; then the worker died before the runtime knew that the trigger was done
        var sim = await StartAsync();
        var runId = Guid.NewGuid();
        await sim.TriggerDirectlyAsync(0, runId, Key);
        sim.Advance(TimeSpan.FromHours(1));

        // Act
        var again = await sim.TriggerDirectlyAsync(0, runId, Key);
        var status = sim.RunStatus(runId);
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal(runId, again.RunId);
        Assert.Equal("Running", status);
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Single(sim.Executions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AKeyThatIsFreedWhileTheSecondRequestLooks_IsTheirs(bool isRecorded)
    {
        // Arrange - the first trigger fails just after the second one has read its key
        var sim = await StartAsync();
        var first = Guid.NewGuid();
        await sim.Store.TryRegisterIdempotencyKeyAsync(FlowId, "manual", Key, first);
        if (isRecorded)
        {
            await sim.Store.StartRunAsync(FlowId, "Flow", first, "manual", null, null);
        }

        sim.OnCall = call =>
        {
            if (call == nameof(IFlowRunStore.GetRunAsync))
            {
                sim.OnCall = null;
                sim.Store.CompleteRunIfActiveAsync(first, "Failed").GetAwaiter().GetResult();
                sim.Store.ReleaseIdempotencyKeyAsync(FlowId, "manual", Key, first).GetAwaiter().GetResult();
            }
        };

        // Act
        var second = await sim.TriggerDirectlyAsync(0, Guid.NewGuid(), Key);
        sim.Drain(workers: 1);

        // Assert
        Assert.False(second.Duplicate);
        Assert.Equal("Succeeded", sim.RunStatus(second.RunId!.Value));
    }

    [Fact]
    public async Task AStoreThatFailsAltogether_ReportsWhatTheWriteSaid()
    {
        // Arrange
        var sim = await StartAsync();
        sim.ShouldFail = static (call, _) => call is nameof(IFlowRunStore.StartRunAsync) or nameof(IFlowRunStore.GetRunAsync);

        // Act
        var failure = await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, Guid.NewGuid()));

        // Assert
        Assert.Contains(nameof(IFlowRunStore.StartRunAsync), failure.Message, StringComparison.Ordinal);
        Assert.Empty(sim.Executions);
    }

    [Fact]
    public async Task AnIdThatBelongsToARunOfAnotherFlow_FailsTheTrigger_AndThatRunIsLeftAlone()
    {
        // Arrange - a database refuses the id; the in-memory store does not, so the refusal is simulated.
        var sim = await StartAsync();
        var runId = Guid.NewGuid();
        await sim.Store.StartRunAsync(Guid.NewGuid(), "Other", runId, "manual", null, null);
        sim.ShouldFail = static (call, after) => call == nameof(IFlowRunStore.StartRunAsync) && !after;

        // Act
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => sim.TriggerDirectlyAsync(0, runId));
        sim.Drain(workers: 1);

        // Assert
        Assert.Contains(runId.ToString(), failure.Message, StringComparison.Ordinal);
        Assert.Equal(("Running", "Other"), ((await sim.Store.GetRunAsync(runId))!.Status, (await sim.Store.GetRunAsync(runId))!.FlowName));
        Assert.Empty(sim.Executions);
    }

    private static TriggerContext Context(IFlowDefinition flow, Guid runId = default, string? key = null)
        => new() { RunId = runId, Flow = flow, Trigger = new Trigger("manual", "Manual", new { order = 1 }, key is null ? null : new Dictionary<string, string> { ["Idempotency-Key"] = key }) };

    [Theory]
    [InlineData(nameof(IFlowRunControlStore.ConfigureRunAsync))]
    [InlineData(nameof(IOutputsRepository.SaveTriggerDataAsync))]
    [InlineData(nameof(IOutputsRepository.SaveTriggerHeadersAsync))]
    [InlineData("Enqueue")]
    public async Task ARunThatFailsBeforeItsFirstStep_IsClosed_AlsoWithoutAnIdempotencyKey(string failing)
    {
        // Arrange - the caller hears that the trigger failed, and sends the request again or not. It must not start later by itself.
        var sim = new InterleavingSim(seed: 1, yieldInStores: false) { OutputsAreRemote = true };
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Work() });
        await sim.StartReplicaAsync(0, flow, recover: false);
        sim.ShouldFail = (call, after) => call == failing && !after;

        // Act
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, Context(flow)));
        sim.ShouldFail = null;
        var statuses = (await sim.Store.GetRunsAsync()).Select(r => r.Status).ToList();
        await sim.StartReplicaAsync(1, flow, recover: true);
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal(["Failed"], statuses);
        Assert.Empty(sim.Executions);
    }

    [Fact]
    public async Task AContextWhoseTriggerFailed_CanBeSentAgain()
    {
        // Arrange - a caller that repeats the call, such as a retry policy, uses the same context.
        var sim = new InterleavingSim(seed: 1, yieldInStores: false);
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Work() });
        await sim.StartReplicaAsync(0, flow, recover: false);
        var context = Context(flow);
        sim.ShouldFail = static (call, after) => call == nameof(IFlowRunControlStore.ConfigureRunAsync) && !after;
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, context));
        sim.ShouldFail = null;
        var first = Assert.Single(await sim.Store.GetRunsAsync());

        // Act
        var again = await sim.TriggerDirectlyAsync(0, context);
        sim.Drain(workers: 1);

        // Assert - a run of its own: a database refuses the id of the first.
        Assert.NotEqual(first.Id, again.RunId);
        Assert.Equal(("Succeeded", context.RunId), (sim.RunStatus(again.RunId!.Value), again.RunId.Value));
        Assert.Equal("Failed", sim.RunStatus(first.Id));
        Assert.Single(sim.Executions);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(Key, false)]
    [InlineData(null, true)]
    [InlineData(Key, true)]
    public async Task AContextWhoseRunCouldNotBeClosed_GoesOnWithThatRun(string? key, bool isAnswerOfTheFirstWriteLost)
    {
        // Arrange - the store is away until after the last try. The run is still open then: a second one beside it would do the work twice.
        var sim = new InterleavingSim(seed: 1, yieldInStores: false);
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Work() });
        await sim.StartReplicaAsync(0, flow, recover: false);
        var context = Context(flow, key: key);
        var isAway = false;
        sim.ShouldFail = (call, after) =>
        {
            isAway |= isAnswerOfTheFirstWriteLost ? call == nameof(IFlowRunStore.StartRunAsync) && after : call == nameof(IFlowRunControlStore.ConfigureRunAsync);
            return isAway;
        };
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, context));
        var open = Assert.Single(await sim.Store.GetRunsAsync());
        sim.ShouldFail = static (call, after) => call == nameof(IFlowRunStore.StartRunAsync) && !after;   // a database refuses the id the second time

        // Act
        var again = await sim.TriggerDirectlyAsync(0, context);
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal((open.Id, false), (again.RunId, again.Duplicate));
        Assert.Equal("Succeeded", sim.RunStatus(open.Id));
        Assert.Single(await sim.Store.GetRunsAsync());
        Assert.Single(sim.Executions);
    }

    [Fact]
    public async Task ARunThatWasRecordedAlthoughEveryAnswerWasLost_IsClosed_WhenTheStoreIsBackInTime()
    {
        // Arrange - the write went through, and the connection was cut. A failover takes a moment.
        var sim = await StartAsync();
        var calls = 0;
        sim.ShouldFail = (call, after) => call == nameof(IFlowRunStore.StartRunAsync) ? after || calls > 0 : call == nameof(IFlowRunStore.GetRunAsync) && !after && calls++ < 4;

        // Act
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, Guid.Empty));

        // Assert
        Assert.Equal("Failed", Assert.Single(await sim.Store.GetRunsAsync()).Status);
        Assert.NotEmpty(sim.Waited);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Key)]
    public async Task ARunThatIsClosed_IsCancelledToo_AlsoWhenItHadNoControlRecord(string? key)
    {
        // Arrange - without that record a cancel has nothing to write to. Another host that started meanwhile can have sent the first step already.
        var sim = await StartAsync();
        var isFirst = true;
        sim.ShouldFail = (call, after) =>
        {
            var fails = call == nameof(IFlowRunControlStore.ConfigureRunAsync) && !after && isFirst;
            isFirst &= !fails;
            return fails;
        };
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, Guid.Empty, key));
        var closed = Assert.Single(await sim.Store.GetRunsAsync());

        // Act - the step arrives
        await sim.Dispatcher.EnqueueStepAsync(Context(sim.Flow(0), closed.Id), sim.Flow(0), new StepInstance("a", "Work") { RunId = closed.Id });
        sim.Drain(workers: 1);

        // Assert
        Assert.True((await sim.Store.GetRunControlAsync(closed.Id))?.CancelRequested);
        Assert.Empty(sim.Executions);
        Assert.Equal("Failed", sim.RunStatus(closed.Id));
    }

    [Fact]
    public async Task ARunWhoseFirstEntryStepIsSkipped_AndWhoseSecondCannotBeSent_IsClosed()
    {
        // Arrange - a skipped step is no work. The webhook endpoint releases the replay key of a delivery as long as EntryStepsStarted is false.
        var sim = new InterleavingSim(seed: 1, yieldInStores: false);
        var never = Work();
        never.RunAfter = new RunAfterCollection { [""] = new RunAfterCondition { When = "1 == 2" } };
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = never, ["b"] = Work() });
        await sim.StartReplicaAsync(0, flow, recover: false);
        sim.ShouldFail = static (call, after) => call == "Enqueue" && !after;
        var context = Context(flow);

        // Act
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, context));

        // Assert
        Assert.Equal("Failed", Assert.Single(await sim.Store.GetRunsAsync()).Status);
        Assert.Equal((false, Guid.Empty), (context.EntryStepsStarted, context.RunId));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(Key, false)]
    [InlineData(null, true)]
    [InlineData(Key, true)]
    public async Task AnyTwoCallsOfATriggerFail_NoRunIsLeftOpen_AndTheSameRequestRunsOnce(string? key, bool isPinned)
    {
        // Arrange - a connection that is cut again and again. The stress harness found a run that stayed Running without a step: its write had gone through, its row was read, and the read after that failed.
        var problems = new List<string>();
        var pairs = 0;

        // Act - every two places at which a call can fail, before or after its effect, until there is no such place any more.
        var reached = 2;
        for (var first = 0; reached > 0; first++)
        {
            reached = 2;
            for (var second = first + 1; reached == 2; second++)
            {
                (reached, var problem) = await TriggerWithFailuresAsync(key, isPinned, first, second);
                pairs++;
                if (problem is not null)
                {
                    problems.Add(problem);
                }
            }
        }

        // Assert
        Assert.True(problems.Count == 0, $"{problems.Count} of {pairs}:{Environment.NewLine}{string.Join(Environment.NewLine, problems.Take(20))}");
        Assert.InRange(pairs, 50, int.MaxValue);
    }

    /// <summary>Triggers a run while the calls at some places fail, and sends the request again if it was refused.</summary>
    /// <returns>How many of the places the trigger came to, and what is wrong at the end.</returns>
    private static async Task<(int Reached, string? Problem)> TriggerWithFailuresAsync(string? key, bool isPinned, params int[] places)
    {
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Work() });
        var sim = new InterleavingSim(seed: 1, yieldInStores: false) { Pinning = isPinned ? new ManifestPinningOptions { Enabled = true }.PinAll() : new() };
        await sim.StartReplicaAsync(0, flow, recover: false);
        var failed = new List<string>();
        var place = -1;
        var isWritten = false;
        sim.ShouldFail = (call, after) =>
        {
            if (call == nameof(IFlowRunStore.StartRunAsync))
            {
                if (!after && isWritten)
                {
                    return true;   // a database refuses the id the second time
                }

                isWritten |= after;
            }

            if (!places.Contains(++place))
            {
                return false;
            }

            failed.Add($"{call} {(after ? "after" : "before")}");
            return true;
        };
        var error = await Record.ExceptionAsync(() => sim.TriggerDirectlyAsync(0, Context(flow, key: key)));
        sim.ShouldFail = null;
        sim.Drain(workers: 1);
        var open = (await sim.Store.GetRunsAsync()).Count(r => r.Status == "Running");
        if (error is not null)
        {
            await sim.TriggerDirectlyAsync(0, Context(flow, key: key));
            sim.Drain(workers: 1);
        }

        var succeeded = (await sim.Store.GetRunsAsync()).Count(r => r.Status == "Succeeded");
        return (failed.Count, (open, succeeded) == (0, 1) ? null : $"{string.Join(", ", failed)}: {open} open, {succeeded} succeeded");
    }

    [Fact]
    public async Task ATriggerOfADisabledFlow_LeavesNoIdBehind()
    {
        // Arrange - with an id, the next call with this context would count as one with an id of the caller.
        var sim = await StartAsync();
        await sim.FlowStore.SetEnabledAsync(FlowId, false);
        var context = Context(sim.Flow(0));

        // Act
        var result = await sim.TriggerDirectlyAsync(0, context);

        // Assert
        Assert.True(result.Disabled);
        Assert.Null(result.RunId);
        Assert.Equal(Guid.Empty, context.RunId);
    }

    [Fact]
    public async Task ThePayloadOnTheRecordOfARun_IsTheOneThatItsStepsRead()
    {
        // Arrange - recovery and a re-run take the payload from the record. A typed payload has names of its own.
        var sim = await StartAsync();
        var context = Context(sim.Flow(0));
        context.Trigger = new Trigger("manual", "Manual", new { OrderId = 7, Lines = new[] { new { Sku = "A" } } });

        // Act
        var runId = (await sim.TriggerDirectlyAsync(0, context)).RunId!.Value;

        // Assert
        var read = Assert.IsType<JsonElement>(await sim.Outputs.GetTriggerDataAsync(runId));
        Assert.Equal(read.GetRawText(), (await sim.Store.GetRunAsync(runId))!.TriggerDataJson);
    }

    [Fact]
    public async Task ARunWithAnIdOfTheCaller_IsLeftOpen_AndGoesOnWhenTheTriggerIsDeliveredAgain()
    {
        // Arrange - a job keeps the id it was made with, and its runtime delivers it again. A closed run would refuse that.
        var sim = await StartAsync();
        var runId = Guid.NewGuid();
        sim.ShouldFail = static (call, after) => call == nameof(IFlowRunControlStore.ConfigureRunAsync) && !after;
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, runId));
        sim.ShouldFail = static (call, after) => call == nameof(IFlowRunStore.StartRunAsync) && !after;   // a database refuses the id the second time

        // Act
        var again = await sim.TriggerDirectlyAsync(0, runId);
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal((runId, "Succeeded"), (again.RunId, sim.RunStatus(runId)));
        Assert.Single(sim.Executions);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task AnOutageOfAnyLengthDuringATriggerWithAKey_TheWorkIsDoneOnce(bool isPinned, bool startsAHostFirst)
    {
        // Arrange - longer than the engine tries, so that a run can stay open. The key has to stay with it then: otherwise the repeated request starts a second run, and the next host that starts runs the first one, too.
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Work() });
        var problems = new List<string>();
        var isReached = true;

        // Act - the store is away from every place on, for every number of calls.
        for (var from = 0; isReached; from++)
        {
            for (var length = 1; length <= 16 && isReached; length++)
            {
                var sim = new InterleavingSim(seed: 1, yieldInStores: false) { Pinning = isPinned ? new ManifestPinningOptions { Enabled = true }.PinAll() : new() };
                await sim.StartReplicaAsync(0, flow, recover: false);
                var failed = new List<string>();
                var place = -1;
                var isWritten = false;
                sim.ShouldFail = (call, after) =>
                {
                    if (call == nameof(IFlowRunStore.StartRunAsync))
                    {
                        if (!after && isWritten)
                        {
                            return true;   // a database refuses the id the second time
                        }

                        isWritten |= after;
                    }

                    if (++place < from || place >= from + length)
                    {
                        return false;
                    }

                    failed.Add($"{call} {(after ? "after" : "before")}");
                    return true;
                };
                await Record.ExceptionAsync(() => sim.TriggerDirectlyAsync(0, Context(flow, key: Key)));
                isReached = failed.Count > 0;
                sim.ShouldFail = null;
                sim.Drain(workers: 1);
                await Record.ExceptionAsync(() => sim.TriggerDirectlyAsync(0, Context(flow, key: Key)));   // may hear that it has to come again
                sim.Drain(workers: 1);
                if (startsAHostFirst)
                {
                    await sim.StartReplicaAsync(1, flow, recover: true);
                    sim.Drain(workers: 1);
                }

                sim.Advance(TimeSpan.FromMinutes(1));   // a reservation is taken over after 30 seconds
                var last = await Record.ExceptionAsync(() => sim.TriggerDirectlyAsync(0, Context(flow, key: Key)));
                sim.Drain(workers: 1);
                await sim.StartReplicaAsync(2, flow, recover: true);
                sim.Drain(workers: 1);
                await sim.SweepUnsentAsync(0);   // a step that is in the ledger and never reached the queue
                sim.Drain(workers: 1);
                var open = (await sim.Store.GetRunsAsync()).Count(r => r.Status == "Running");
                if ((sim.Executions.Count, open) != (1, 0) || last is not null)
                {
                    problems.Add($"{length} from {from} ({string.Join(", ", failed)}): done {sim.Executions.Count} times, {open} open, {last?.Message}");
                }
            }
        }

        // Assert
        Assert.True(problems.Count == 0, $"{problems.Count}:{Environment.NewLine}{string.Join(Environment.NewLine, problems.Take(20))}");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(Key, false)]
    [InlineData(null, true)]
    [InlineData(Key, true)]
    public async Task ARunThatIsClosed_IsCancelledToo_WhenNobodyHeardThatItWasRecorded(string? key, bool isPinned)
    {
        // Arrange - a host that has just started can have read the run while it was open, and sends its first step after it was closed.
        var sim = new InterleavingSim(seed: 1, yieldInStores: false) { Pinning = isPinned ? new ManifestPinningOptions { Enabled = true }.PinAll() : new() };
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["a"] = Work() }), recover: false);
        var reads = 0;
        sim.ShouldFail = (call, after) => call is nameof(IFlowRunStore.StartRunAsync) or nameof(IFlowManifestPinStore.StartPinnedRunAsync) ? after : call == nameof(IFlowRunStore.GetRunAsync) && !after && reads++ < 2;
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, Guid.Empty, key));
        sim.ShouldFail = null;
        var closed = Assert.Single(await sim.Store.GetRunsAsync());

        // Act - the step arrives
        await sim.Dispatcher.EnqueueStepAsync(Context(sim.Flow(0), closed.Id), sim.Flow(0), new StepInstance("a", "Work") { RunId = closed.Id });
        sim.Drain(workers: 1);

        // Assert
        Assert.True((await sim.Store.GetRunControlAsync(closed.Id))?.CancelRequested);
        Assert.Empty(sim.Executions);
        Assert.Equal("Failed", sim.RunStatus(closed.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunThatAStartingHostHasBegunMeanwhile_GoesOn_AndTheRepeatedRequestIsItsDuplicate(bool isPinned)
    {
        // Arrange - the write of the run went through, and only its answer was lost. A host that starts just now finds the run open and sends its first step.
        var sim = new InterleavingSim(seed: 1, yieldInStores: false) { Pinning = isPinned ? new ManifestPinningOptions { Enabled = true }.PinAll() : new() };
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["a"] = Work() }), recover: false);
        var isWritten = false;
        var reads = 0;
        var begin = Task.CompletedTask;
        sim.ShouldFail = (call, after) =>
        {
            if (call is nameof(IFlowRunStore.StartRunAsync) or nameof(IFlowManifestPinStore.StartPinnedRunAsync))
            {
                isWritten |= after;
                return isWritten;
            }

            if (call != nameof(IFlowRunStore.GetRunAsync) || after || ++reads > 2)
            {
                return false;
            }

            begin = reads == 2 ? BeginAsync() : begin;
            return true;
        };
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, Guid.Empty, Key));
        await begin;
        var run = Assert.Single(await sim.Store.GetRunsAsync());

        // Act
        var again = await sim.TriggerDirectlyAsync(0, Guid.Empty, Key);
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal((run.Id, true), (again.RunId, again.Duplicate));
        Assert.Equal("Succeeded", sim.RunStatus(run.Id));
        Assert.Single(sim.Executions);

        async Task BeginAsync()
        {
            var id = (await sim.Store.GetRunsAsync())[0].Id;
            await sim.Store.TryRecordDispatchAsync(id, "a");
            await sim.Dispatcher.EnqueueStepAsync(Context(sim.Flow(0), id), sim.Flow(0), new StepInstance("a", "Work") { RunId = id });
        }
    }

    [Fact]
    public async Task ACallerHearsOfTheOutage_NotOfTheIdThatTheSecondWriteFindsTaken()
    {
        // Arrange - the endpoints answer an outage with 503 and Retry-After, and anything else with 500.
        var sim = await StartAsync();
        var writes = 0;
        var reads = 0;
        sim.FailureOf = call => call == nameof(IFlowRunStore.StartRunAsync) && writes == 2 ? new InvalidOperationException("duplicate key") : new SimulatedOutage(call);
        sim.ShouldFail = (call, after) => call switch
        {
            nameof(IFlowRunStore.StartRunAsync) => after || ++writes == 2,
            nameof(IFlowRunStore.GetRunAsync) => !after && reads++ < 2,
            _ => false
        };

        // Act
        var error = await Record.ExceptionAsync(() => sim.TriggerDirectlyAsync(0, Guid.Empty));

        // Assert
        Assert.Equal(2, writes);
        Assert.IsType<SimulatedOutage>(error);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ARunWithAnIdOfTheCaller_IsLeftOpen_AlsoWhenNobodyHeardThatItWasRecorded(bool isPinned, bool secondWriteFindsTheRun)
    {
        // Arrange - the write went through, and neither its answer nor a read came back.
        var sim = new InterleavingSim(seed: 1, yieldInStores: false) { Pinning = isPinned ? new ManifestPinningOptions { Enabled = true }.PinAll() : new() };
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["a"] = Work() }), recover: false);
        var runId = Guid.NewGuid();
        var writes = 0;
        var reads = 0;
        sim.ShouldFail = (call, after) => call switch
        {
            nameof(IFlowRunStore.StartRunAsync) or nameof(IFlowManifestPinStore.StartPinnedRunAsync) => after ? writes == 1 : ++writes > 1 && !secondWriteFindsTheRun,
            nameof(IFlowRunStore.GetRunAsync) => !after && reads++ < 2,
            _ => false
        };
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, runId));
        var left = sim.RunStatus(runId);
        sim.ShouldFail = static (call, after) => call == nameof(IFlowRunStore.StartRunAsync) && !after;   // a database refuses the id the second time

        // Act - the job is delivered again.
        var again = await sim.TriggerDirectlyAsync(0, runId);
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal(("Running", runId, "Succeeded"), (left, again.RunId, sim.RunStatus(runId)));
        Assert.Single(sim.Executions);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Key)]
    public async Task ARunThatFailsBeforeItsFirstStep_IsClosed_AlsoWhenTheStoreIsAwayForAMoment(string? key)
    {
        // Arrange - the outage that failed the trigger is still there when its run is to be closed.
        var sim = await StartAsync();
        var refused = 0;
        sim.ShouldFail = (call, after) => !after && (call == nameof(IFlowRunControlStore.ConfigureRunAsync)
            || (call is nameof(IFlowRunControlStore.RequestCancelAsync) or nameof(IFlowRunStore.CompleteRunIfActiveAsync) && refused++ < 3));

        // Act
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, Guid.Empty, key));

        // Assert
        Assert.Equal("Failed", Assert.Single(await sim.Store.GetRunsAsync()).Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Key)]
    public async Task ARunThatCannotBeCancelled_IsClosedAllTheSame(string? key)
    {
        // Arrange - cancelling writes to another table than closing does, and it is that table which fails the trigger too.
        var sim = await StartAsync();
        sim.ShouldFail = static (call, after) => !after && call is nameof(IFlowRunControlStore.ConfigureRunAsync) or nameof(IFlowRunControlStore.RequestCancelAsync);

        // Act
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, Guid.Empty, key));
        var closed = Assert.Single(await sim.Store.GetRunsAsync());
        sim.ShouldFail = null;
        var again = await sim.TriggerDirectlyAsync(0, Guid.Empty, key);
        sim.Drain(workers: 1);

        // Assert - and the same request gets a run of its own.
        Assert.Equal("Failed", closed.Status);
        Assert.NotEqual(closed.Id, again.RunId);
        Assert.Equal("Succeeded", sim.RunStatus(again.RunId!.Value));
        Assert.Single(sim.Executions);
    }

    [Fact]
    public async Task ARunIsClosed_AlsoWhenTheFailureDoesNotLookPassing()
    {
        // Arrange - a table that is being replaced is reported as missing, and is there again a moment later.
        var sim = await StartAsync();
        var refused = 0;
        sim.FailureOf = static call => new InvalidOperationException($"{call}: the table does not exist.");
        sim.ShouldFail = (call, after) => !after && (call == nameof(IFlowRunControlStore.ConfigureRunAsync)
            || (call is nameof(IFlowRunControlStore.RequestCancelAsync) or nameof(IFlowRunStore.CompleteRunIfActiveAsync) && refused++ < 3));

        // Act
        await Assert.ThrowsAsync<InvalidOperationException>(() => sim.TriggerDirectlyAsync(0, Guid.Empty));

        // Assert
        Assert.Equal("Failed", Assert.Single(await sim.Store.GetRunsAsync()).Status);
    }

    [Theory]
    [InlineData("""{"order":7}""", 7)]
    [InlineData(null, null)]
    [InlineData("kept in a form of its own by a store of the host", null)]
    public async Task ARunWhoseTriggerDiedBeforeThePayloadWasSaved_StartsWithThePayloadOfItsRecord(string? recorded, int? order)
    {
        // Arrange - the process ended between the two writes. Startup recovery starts the run, and each step reads the payload from the store.
        var sim = new InterleavingSim(seed: 1, yieldInStores: false);
        var seen = new List<object?>();
        sim.OnExecute = step => seen.Add(step.TriggerData);
        var runId = Guid.NewGuid();
        await sim.Store.StartRunAsync(FlowId, "Flow", runId, "manual", recorded, null);

        // Act
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["b"] = Work("a") }), recover: true);
        sim.Drain(workers: 1);

        // Assert
        int?[] orders = [.. seen.Select(data => data is JsonElement json ? json.GetProperty("order").GetInt32() : (int?)null)];
        Assert.Equal([order, order], orders);
        Assert.Equal("Succeeded", sim.RunStatus(runId));
    }

    [Theory]
    [InlineData(nameof(IOutputsRepository.GetTriggerDataAsync))]
    [InlineData(nameof(IOutputsRepository.GetTriggerHeadersAsync))]
    public async Task ARecoveryThatCannotReadThePayloadAtOnce_ReadsItAgain(string failing)
    {
        // Arrange - with an empty payload the clause is false, and the step would be skipped for good.
        var sim = new InterleavingSim(seed: 1, yieldInStores: false) { OutputsAreRemote = true };
        var step = Work("a");
        step.RunAfter["a"].When = "@triggerBody().order == 7";
        var runId = Guid.NewGuid();
        await sim.Store.StartRunAsync(FlowId, "Flow", runId, "manual", """{"order":7}""", null);
        await sim.Store.RecordStepStartAsync(runId, "a", "Work", null, null);
        await sim.Store.RecordStepCompleteAsync(runId, "a", "Succeeded", null, null);
        var refused = 0;
        sim.ShouldFail = (call, after) => call == failing && !after && refused++ < 2;

        // Act
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["b"] = step }), recover: true);
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal((StepStatus.Succeeded, "Succeeded"), (sim.Statuses(runId)["b"], sim.RunStatus(runId)));
    }

    [Theory]
    [InlineData(nameof(IOutputsRepository.GetTriggerDataAsync))]
    [InlineData(nameof(IOutputsRepository.GetTriggerHeadersAsync))]
    [InlineData(nameof(IOutputsRepository.SaveTriggerDataAsync))]
    public async Task ARunWhosePayloadCannotBeRestored_IsNotStartedWithoutIt(string failing)
    {
        // Arrange
        var sim = new InterleavingSim(seed: 1, yieldInStores: false) { OutputsAreRemote = true };
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Work() });
        var runId = Guid.NewGuid();
        await sim.Store.StartRunAsync(FlowId, "Flow", runId, "manual", """{"order":7}""", null);
        sim.ShouldFail = (call, after) => call == failing && !after;

        // Act
        await sim.StartReplicaAsync(0, flow, recover: true);
        sim.Drain(workers: 1);
        var executedMeanwhile = sim.Executions.Count;
        sim.ShouldFail = null;
        await sim.StartReplicaAsync(1, flow, recover: true);
        sim.Drain(workers: 1);

        // Assert - the next host to start tries again.
        Assert.Equal((0, 1), (executedMeanwhile, sim.Executions.Count));
        Assert.Equal("Succeeded", sim.RunStatus(runId));
    }

    [Theory]
    [InlineData(nameof(IFlowRunControlStore.ConfigureRunAsync), Key, true)]
    [InlineData(nameof(IFlowRunControlStore.ConfigureRunAsync), Key, false)]
    [InlineData(nameof(IFlowRunControlStore.ConfigureRunAsync), null, false)]
    [InlineData(nameof(IOutputsRepository.SaveTriggerDataAsync), Key, true)]
    [InlineData(nameof(IOutputsRepository.SaveTriggerDataAsync), Key, false)]
    [InlineData(nameof(IOutputsRepository.SaveTriggerDataAsync), null, false)]
    public async Task ARunThatAStartingHostHasBegun_WhileItsTriggerHung_GoesOn_AndKeepsItsKey(string failing, string? key, bool isFinished)
    {
        // Arrange - the run is recorded, and the next call hangs until it fails. Meanwhile another host starts, finds the run open and runs it, in full or its first step.
        var sim = new InterleavingSim(seed: 1, yieldInStores: false) { OutputsAreRemote = true };
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["b"] = Work("a") });
        await sim.StartReplicaAsync(0, flow, recover: false);
        var start = Task.CompletedTask;
        var hasHung = false;
        sim.ShouldFail = (call, after) =>
        {
            if (call != failing || after || hasHung)
            {
                return false;
            }

            hasHung = true;
            start = sim.StartReplicaAsync(1, flow, recover: true);
            if (isFinished)
            {
                sim.Drain(workers: 1);
            }
            else
            {
                sim.Step(workers: 1);
            }

            return true;
        };

        // Act
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, Guid.Empty, key));
        await start;
        var run = Assert.Single(await sim.Store.GetRunsAsync());
        var again = key is null ? null : await sim.TriggerDirectlyAsync(0, Guid.Empty, key);
        sim.Drain(workers: 1);

        // Assert - cut off after its first step, the work would be done halfway, and once more by the repeated request.
        Assert.Equal("Succeeded", sim.RunStatus(run.Id));
        Assert.Equal(2, sim.Executions.Count);
        Assert.True(again is null || (again.RunId, again.Duplicate) == (run.Id, true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AContextWhoseKeyMayStillBeReserved_CanBeSentAgainAtOnce(bool isAnswerOfTheReservationLost)
    {
        // Arrange - the key was taken, or could not be freed, and nobody heard of it. With a new id the next call would wait until the reservation has expired.
        var sim = new InterleavingSim(seed: 1, yieldInStores: false);
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Work() });
        await sim.StartReplicaAsync(0, flow, recover: false);
        var context = Context(flow, key: Key);
        var isAway = false;
        sim.ShouldFail = (call, after) => isAnswerOfTheReservationLost
            ? isAway |= call == nameof(IFlowRunControlStore.TryRegisterIdempotencyKeyAsync) && after
            : !after && call is nameof(IFlowRunStore.StartRunAsync) or nameof(IFlowRunControlStore.ReleaseIdempotencyKeyAsync);
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, context));
        sim.ShouldFail = null;
        sim.Waited.Clear();

        // Act
        var again = await sim.TriggerDirectlyAsync(0, context);
        sim.Drain(workers: 1);

        // Assert
        Assert.False(again.Duplicate);
        Assert.Empty(sim.Waited);
        Assert.Equal("Succeeded", sim.RunStatus(again.RunId!.Value));
        Assert.Single(sim.Executions);
    }

    [Fact]
    public async Task ACancellationOfTheDriver_WhileTheKeyIsFreed_DoesNotHideTheOutage()
    {
        // Arrange - an endpoint answers the outage with 503. No token was passed, so the cancellation is a failure like any other.
        var sim = await StartAsync();
        sim.FailureOf = static call => call == nameof(IFlowRunControlStore.ReleaseIdempotencyKeyAsync) ? new TaskCanceledException() : new SimulatedOutage(call);
        sim.ShouldFail = static (call, after) => !after && call is nameof(IFlowRunStore.StartRunAsync) or nameof(IFlowRunControlStore.ReleaseIdempotencyKeyAsync);

        // Act
        var error = await Record.ExceptionAsync(() => sim.TriggerDirectlyAsync(0, Guid.Empty, Key));

        // Assert
        Assert.IsType<SimulatedOutage>(error);
    }

    [Theory]
    [InlineData(int.MaxValue, 10, 0)]   // the runs are left for the next host
    [InlineData(3, 4, 19)]
    public async Task AStartWithManyRuns_WhosePayloadsCannotBeRead_WaitsTenSecondsAtTheMost(int secondsAway, int waited, int recovered)
    {
        // Arrange - the runs can be read and their payloads cannot, as when these are in another store. Two seconds for each run would hold up the start of the host.
        var sim = new InterleavingSim(seed: 1, yieldInStores: false) { OutputsAreRemote = true };
        for (var i = 0; i < 20; i++)
        {
            await sim.Store.StartRunAsync(FlowId, "Flow", Guid.NewGuid(), "manual", """{"order":7}""", null);
        }

        double Waited() => sim.WaitedInRecovery.Sum(wait => wait.TotalSeconds);
        sim.ShouldFail = (call, after) => call == nameof(IOutputsRepository.GetTriggerDataAsync) && !after && Waited() < secondsAway;

        // Act
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["a"] = Work() }), recover: true);
        sim.Drain(workers: 1);

        // Assert
        Assert.InRange(Waited(), 0, waited);
        Assert.Equal(recovered, sim.Executions.Count);
    }

    [Theory]
    [InlineData(Key, false)]
    [InlineData(Key, true)]
    [InlineData(null, false)]
    [InlineData(null, true)]
    public async Task AContextThatIsSentAgainAndAgain_StartsInTheEnd_AndItsWorkIsDoneOnce(string? key, bool flowStoreFailsToo)
    {
        // Arrange - a retry policy around the call. The id of a run that could not be closed stays with the context, and must not make it a trigger that nobody closes, or that is refused for ever.
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Work() });
        var problems = new List<string>();

        // Act
        for (var seed = 0; seed < 1_000; seed++)
        {
            var random = new Random(seed);
            var sim = new InterleavingSim(seed: 1, yieldInStores: false) { FlowStoreIsRemote = flowStoreFailsToo };
            await sim.StartReplicaAsync(0, flow, recover: false);
            var places = 0;
            var context = Context(flow, key: key);
            sim.ShouldFail = (call, after) => (places++ < 60 && random.Next(10) < 3)
                || (call == nameof(IFlowRunStore.StartRunAsync) && !after && sim.RunStatus(context.RunId) is not null);   // a database refuses the id the second time
            Exception? last = null;
            for (var calls = 0; calls < 30; calls++)
            {
                last = await Record.ExceptionAsync(() => sim.TriggerDirectlyAsync(0, context));
                if (last is null)
                {
                    break;
                }

                sim.Advance(TimeSpan.FromMinutes(1));
            }

            sim.ShouldFail = null;
            sim.Drain(workers: 1);
            await sim.StartReplicaAsync(1, flow, recover: true);
            sim.Drain(workers: 1);
            await sim.SweepUnsentAsync(0);
            sim.Drain(workers: 1);
            var open = (await sim.Store.GetRunsAsync()).Count(run => run.Status == "Running");
            if (last is not null || (sim.Executions.Count, open) != (1, 0))
            {
                problems.Add($"{seed}: done {sim.Executions.Count} times, {open} open, {last?.Message}");
            }
        }

        // Assert
        Assert.True(problems.Count == 0, $"{problems.Count}:{Environment.NewLine}{string.Join(Environment.NewLine, problems.Take(10))}");
    }

    [Theory]
    [InlineData(Key)]
    [InlineData(null)]
    public async Task AnOutageOfAnyLength_WithTheSameContextSentAgain_TheWorkIsDoneOnce(string? key)
    {
        // Arrange - the outage can last into the next call, and end that one before it has asked for the run that the first one has left open.
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["b"] = Work("a") });
        var problems = new List<string>();
        var isReached = true;

        // Act - the store is away from every place on, for every number of calls.
        for (var from = 0; isReached; from++)
        {
            for (var length = 1; length <= 24 && isReached; length++)
            {
                var sim = new InterleavingSim(seed: 1, yieldInStores: false) { FlowStoreIsRemote = true };
                await sim.StartReplicaAsync(0, flow, recover: false);
                var context = Context(flow, key: key);
                var place = -1;
                sim.ShouldFail = (call, after) => (++place >= from && place < from + length) || (call == nameof(IFlowRunStore.StartRunAsync) && !after && sim.RunStatus(context.RunId) is not null);
                Exception? last = null;
                for (var calls = 0; calls < 30 && (calls == 0 || last is not null); calls++)
                {
                    last = await Record.ExceptionAsync(() => sim.TriggerDirectlyAsync(0, context));
                }

                isReached = place >= from;
                sim.ShouldFail = null;
                sim.Drain(workers: 1);
                await sim.StartReplicaAsync(1, flow, recover: true);
                sim.Drain(workers: 1);
                await sim.SweepUnsentAsync(0);
                sim.Drain(workers: 1);
                var open = (await sim.Store.GetRunsAsync()).Count(run => run.Status == "Running");
                if (last is not null || (sim.Executions.Count, open) != (2, 0))
                {
                    problems.Add($"{length} from {from}: done {sim.Executions.Count / 2.0} times, {open} open, {last?.Message}");
                }
            }
        }

        // Assert
        Assert.True(problems.Count == 0, $"{problems.Count}:{Environment.NewLine}{string.Join(Environment.NewLine, problems.Take(10))}");
    }

    [Theory]
    [InlineData(Key, "Succeeded")]
    [InlineData(Key, "Failed")]
    [InlineData(null, "Succeeded")]
    public async Task AStepThatAWorkerGot_AlthoughItsQueueReportedAFailure_IsNotDoneAgain(string? key, string endsAs)
    {
        // Arrange - a host has started meanwhile and sent the same step, or the queue took the message and its answer was lost. The worker is fast.
        var sim = new InterleavingSim(seed: 1, yieldInStores: false);
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["b"] = Work("a") });
        await sim.StartReplicaAsync(0, flow, recover: false);
        if (endsAs == "Failed")
        {
            sim.OnExecute = static _ => throw new InvalidOperationException("declined");
        }

        var isFirst = true;
        sim.ShouldFail = (call, after) =>
        {
            if (call != "Enqueue" || !after || !isFirst)
            {
                return false;
            }

            isFirst = false;
            sim.Step(workers: 1);
            return true;
        };

        // Act
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, Guid.Empty, key));
        sim.Drain(workers: 1);
        var run = Assert.Single(await sim.Store.GetRunsAsync());
        var again = key is null ? null : await sim.TriggerDirectlyAsync(0, Guid.Empty, key);
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal(endsAs, sim.RunStatus(run.Id));
        Assert.Equal(endsAs == "Failed" ? 1 : 2, sim.Executions.Count);
        Assert.True(again is null || (again.RunId, again.Duplicate) == (run.Id, true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Key)]
    public async Task ARunWhoseEntryStepsAreAllSkipped_IsClosed_WhenTheNextStepCannotBeSent(string? key)
    {
        // Arrange - the step after a skipped one is sent by the trigger itself. Left open, the run would wait for the next host that starts, and the repeated request be its duplicate.
        var sim = new InterleavingSim(seed: 1, yieldInStores: false);
        var never = Work();
        never.RunAfter = new RunAfterCollection { [""] = new RunAfterCondition { When = "1 == 2" } };
        var next = Work();
        next.RunAfter = new RunAfterCollection { ["a"] = new RunAfterCondition { Statuses = [StepStatus.Skipped] } };
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = never, ["b"] = next });
        await sim.StartReplicaAsync(0, flow, recover: false);
        sim.ShouldFail = static (call, after) => call == "Enqueue" && !after;
        var context = Context(flow, key: key);

        // Act
        await Assert.ThrowsAsync<SimulatedOutage>(() => sim.TriggerDirectlyAsync(0, context));
        var state = (context.EntryStepsStarted, context.RunId, Assert.Single(await sim.Store.GetRunsAsync()).Status);
        sim.ShouldFail = null;
        var again = await sim.TriggerDirectlyAsync(0, context);
        await sim.StartReplicaAsync(1, flow, recover: true);
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal((false, Guid.Empty, "Failed"), state);
        Assert.False(again.Duplicate);
        Assert.Single(sim.Executions);
    }
}
