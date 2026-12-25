namespace FlowOrchestrator.Core.Storage;

/// <summary>A failed step to run again on an operator's request. See <see cref="IFlowRunStore.TryRetryStepAsync"/>.</summary>
/// <param name="RunId">The run containing the step.</param>
/// <param name="StepKey">The step to run again.</param>
public sealed record StepRetry(Guid RunId, string StepKey)
{
    /// <summary>
    /// The steps that depend on it, directly or through others. Those that were skipped because of the failure
    /// (<see cref="StepSkipReasons.PrerequisitesUnmet"/>) lose their status row, so that they are decided anew.
    /// </summary>
    public IReadOnlyCollection<string> Dependents { get; init; } = [];

    /// <summary>
    /// The token to record the dispatch with, new for each retry; see <see cref="IFlowRunStore.TryRecordDispatchAsync(Guid, string, Guid, CancellationToken)"/>.
    /// <see cref="Guid.Empty"/> when the caller has none.
    /// </summary>
    public Guid DispatchToken { get; init; }
}

/// <summary>What <see cref="IFlowRunStore.TryRetryStepAsync"/> did.</summary>
public enum StepRetryReset
{
    /// <summary>The step has no row or is not <c>Failed</c>. Nothing was changed.</summary>
    NotFailed,

    /// <summary>The step was reset. It is only run again if the caller hands it to the runtime.</summary>
    Reset,

    /// <summary>
    /// The step was reset, and that it is to be sent was recorded in the same transaction: when the caller does not hand it to the
    /// runtime, <see cref="IFlowRunStore.LeaseUnsentDispatchesAsync(TimeSpan, int, CancellationToken)"/> finds it.
    /// </summary>
    ResetAndRecorded
}
