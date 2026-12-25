using FlowOrchestrator.Core.Abstractions;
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
}
