using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace FlowOrchestrator.Core.Tests.Storage;

/// <summary>
/// What a store written before 2.1 gets from the default bodies of <see cref="IFlowRunRuntimeStore.TryRecordSkippedStepAsync"/>,
/// <see cref="IFlowRunStore.TryCompleteRunAsync"/> and <see cref="IFlowRunStore.TryRetryStepAsync"/>: the separate writes of 2.0.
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

        // Act
        var completed = await DefaultBody<RunCompletion, bool>(store, nameof(IFlowRunStore.TryCompleteRunAsync))(new RunCompletion(RunId, "Failed") { DecidedOn = new Dictionary<string, StepStatus> { ["a"] = StepStatus.Failed } });

        // Assert
        Assert.Equal(active, completed);
        await store.Received(1).CompleteRunIfActiveAsync(RunId, "Failed");
    }

    [Fact]
    public async Task Retry_ResetsTheStep_ThenTheSkips_ThenRecordsTheDispatch()
    {
        // Arrange
        var store = Substitute.For<IFlowRunStore>();
        store.RetryStepAsync(RunId, "a").Returns(true);
        string[] dependents = ["b", "c"];

        // Act
        var accepted = await DefaultBody<StepRetry, StepRetryReset>(store, nameof(IFlowRunStore.TryRetryStepAsync))(new StepRetry(RunId, "a") { Dependents = dependents });

        // Assert
        Assert.Equal(StepRetryReset.Reset, accepted);
        Received.InOrder(() =>
        {
            store.RetryStepAsync(RunId, "a");
            store.ResetCascadeSkippedDependentsAsync(RunId, dependents);
            store.TryRecordDispatchAsync(RunId, "a");
        });
    }

    [Theory]
    [InlineData(nameof(IFlowRunStore.ResetCascadeSkippedDependentsAsync))]
    [InlineData(nameof(IFlowRunStore.TryRecordDispatchAsync))]
    public async Task Retry_ThatFailsHalfWay_PutsTheStepBack(string failing)
    {
        // Arrange - a store of 2.0 has no sweep that finds a step like that.
        var store = Substitute.For<IFlowRunStore>();
        store.GetStepAsync(RunId, "a").Returns(new FlowStepRecord { RunId = RunId, StepKey = "a", Status = "Failed", OutputJson = "{}", ErrorMessage = "boom" });
        store.RetryStepAsync(RunId, "a").Returns(true);
        if (failing == nameof(IFlowRunStore.TryRecordDispatchAsync))
        {
            store.TryRecordDispatchAsync(RunId, "a").ThrowsAsync(new TimeoutException());
        }
        else
        {
            store.ResetCascadeSkippedDependentsAsync(RunId, Arg.Any<IReadOnlyCollection<string>>()).ThrowsAsync(new TimeoutException());
        }

        // Act
        await Assert.ThrowsAsync<TimeoutException>(
            () => DefaultBody<StepRetry, StepRetryReset>(store, nameof(IFlowRunStore.TryRetryStepAsync))(new StepRetry(RunId, "a") { Dependents = ["b"] }));

        // Assert
        await store.Received(1).TryCompleteRunningStepAsync(RunId, "a", "Failed", "{}", "boom");
    }

    [Fact]
    public async Task Retry_ThatIsRefused_TouchesNothingElse()
    {
        // Arrange
        var store = Substitute.For<IFlowRunStore>();
        store.RetryStepAsync(RunId, "a").Returns(false);

        // Act
        var accepted = await DefaultBody<StepRetry, StepRetryReset>(store, nameof(IFlowRunStore.TryRetryStepAsync))(new StepRetry(RunId, "a") { Dependents = ["b"] });

        // Assert
        Assert.Equal(StepRetryReset.NotFailed, accepted);
        await store.DidNotReceiveWithAnyArgs().ResetCascadeSkippedDependentsAsync(default, default!);
        await store.DidNotReceiveWithAnyArgs().TryRecordDispatchAsync(default, default!);
    }

    /// <summary>The interface's own body of a method, which a substitute replaces.</summary>
    private static Func<TRequest, Task<TResult>> DefaultBody<TRequest, TResult>(IFlowRunStore store, string method)
        => (Func<TRequest, Task<TResult>>)Activator.CreateInstance(
            typeof(Func<TRequest, Task<TResult>>), store, typeof(IFlowRunStore).GetMethod(method)!.MethodHandle.GetFunctionPointer())!;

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
