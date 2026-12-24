using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using NSubstitute;

namespace FlowOrchestrator.Core.Tests.Storage;

/// <summary>
/// What a store written before 2.1 gets from the default bodies of <see cref="IFlowRunRuntimeStore.TryRecordSkippedStepAsync"/> and
/// <see cref="IFlowRunStore.TryCompleteRunAsync"/>: the two writes of 2.0, with the claim given back when the second fails.
/// </summary>
public sealed class RunTransitionDefaultImplementationTests
{
    private static readonly Guid RunId = Guid.NewGuid();
    private static readonly StepSkip Skip = new(RunId, "b", "Work", "unmet") { EvaluationTraceJson = "{}" };

    [Fact]
    public async Task Skip_ClaimsTheStepAndRecordsIt()
    {
        // Arrange
        var inner = new InMemoryFlowRunStore();
        var store = OldStore.Over(inner);

        // Act
        var first = await store.TryRecordSkippedStepAsync(Skip);
        var second = await store.TryRecordSkippedStepAsync(Skip);

        // Assert
        Assert.True(first);
        Assert.False(second);
        Assert.Equal(StepStatus.Skipped, (await inner.GetStepStatusesAsync(RunId))["b"]);
        Assert.Equal("{}", (await inner.GetStepAsync(RunId, "b"))!.EvaluationTraceJson);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Skip_OfAClaimedStepWithoutARow_IsRecordedOnlyWhenTheClaimMayBeTakenOver(bool takeOver, bool expected)
    {
        // Arrange
        var inner = new InMemoryFlowRunStore();
        await inner.TryClaimStepAsync(RunId, "b");

        // Act
        var recorded = await OldStore.Over(inner).TryRecordSkippedStepAsync(Skip with { TakesOverAbandonedClaim = takeOver });

        // Assert
        Assert.Equal(expected, recorded);
        Assert.Equal(expected, (await inner.GetStepStatusesAsync(RunId)).ContainsKey("b"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Skip_ThatFails_GivesTheClaimBack_UnlessOnlyTheAnswerWasLost(bool answerLost)
    {
        // Arrange
        var inner = new InMemoryFlowRunStore();
        var store = OldStore.Over(inner, failSkips: true, afterEffect: answerLost);

        // Act
        await Assert.ThrowsAsync<TimeoutException>(() => store.TryRecordSkippedStepAsync(Skip));

        // Assert
        Assert.Equal(answerLost, await inner.IsStepClaimedAsync(RunId, "b"));
        Assert.Equal(answerLost, (await inner.GetStepStatusesAsync(RunId)).ContainsKey("b"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Complete_IsTheUncheckedCompletionOf20(bool active)
    {
        // Arrange
        var store = Substitute.For<IFlowRunStore>();
        store.CompleteRunIfActiveAsync(RunId, "Failed").Returns(active);
        store.TryCompleteRunAsync(default!).ReturnsForAnyArgs(call => DefaultCompleteAsync(store, call.Arg<RunCompletion>()));

        // Act
        var completed = await store.TryCompleteRunAsync(new RunCompletion(RunId, "Failed") { DecidedOn = new RunStepTally(0, 1, 0) });

        // Assert
        Assert.Equal(active, completed);
        await store.Received(1).CompleteRunIfActiveAsync(RunId, "Failed");
    }

    /// <summary>Calls the interface's own body, which a substitute replaces.</summary>
    private static Task<bool> DefaultCompleteAsync(IFlowRunStore store, RunCompletion completion)
    {
        var method = typeof(IFlowRunStore).GetMethod(nameof(IFlowRunStore.TryCompleteRunAsync))!;
        var body = (Func<RunCompletion, Task<bool>>)Activator.CreateInstance(typeof(Func<RunCompletion, Task<bool>>), store, method.MethodHandle.GetFunctionPointer())!;
        return body(completion);
    }

    /// <summary>An in-memory store without the operations of 2.1.</summary>
    private sealed class OldStore(InMemoryFlowRunStore inner, bool failSkips, bool afterEffect) : IFlowRunRuntimeStore
    {
        public static IFlowRunRuntimeStore Over(InMemoryFlowRunStore inner, bool failSkips = false, bool afterEffect = false) => new OldStore(inner, failSkips, afterEffect);

        public Task RecordSkippedStepAsync(Guid runId, string stepKey, string stepType, string? reason) => RecordSkippedStepAsync(runId, stepKey, stepType, reason, null);

        public async Task RecordSkippedStepAsync(Guid runId, string stepKey, string stepType, string? reason, string? evaluationTraceJson)
        {
            if (failSkips && !afterEffect)
            {
                throw new TimeoutException();
            }

            await inner.RecordSkippedStepAsync(runId, stepKey, stepType, reason, evaluationTraceJson);
            if (failSkips)
            {
                throw new TimeoutException();
            }
        }

        public Task<bool> TryClaimStepAsync(Guid runId, string stepKey) => inner.TryClaimStepAsync(runId, stepKey);
        public Task ReleaseStepClaimAsync(Guid runId, string stepKey) => inner.ReleaseStepClaimAsync(runId, stepKey);
        public Task<IReadOnlyDictionary<string, StepStatus>> GetStepStatusesAsync(Guid runId, IReadOnlyCollection<string> stepKeys) => inner.GetStepStatusesAsync(runId, stepKeys);
        public Task<IReadOnlyDictionary<string, StepStatus>> GetStepStatusesAsync(Guid runId) => throw new NotSupportedException();
        public Task<bool> HasRunningOrPendingStepAsync(Guid runId) => throw new NotSupportedException();
        public Task<int> CountSettledIterationsAsync(Guid runId, string loopStepKey, int iterations, IReadOnlyCollection<string> bodyStepKeys) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<string>> GetClaimedStepKeysAsync(Guid runId) => throw new NotSupportedException();
        public Task<StepLease?> TryAcquireStepLeaseAsync(Guid runId, string stepKey, string ownerId, TimeSpan duration) => throw new NotSupportedException();
        public Task<IReadOnlyList<StepLease>> RenewStepLeasesAsync(IReadOnlyList<StepLease> leases, TimeSpan duration) => throw new NotSupportedException();
        public Task<bool> ReleaseStepLeaseAsync(StepLease lease) => throw new NotSupportedException();
        public Task<bool> PinStepLeaseAsync(StepLease lease) => throw new NotSupportedException();
        public Task<bool> TryRecordLeasedStepCompleteAsync(StepLease lease, string status, string? outputJson, string? errorMessage) => throw new NotSupportedException();
        public Task<IReadOnlyList<ExpiredStepLease>> LeaseExpiredStepLeasesAsync(TimeSpan redeliveryBackoff, int maxCount) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ReleaseOrphanedClaimsAsync(Guid runId, TimeSpan minimumAge) => throw new NotSupportedException();
        public Task<string?> GetRunStatusAsync(Guid runId) => throw new NotSupportedException();
    }
}
