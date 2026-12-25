namespace FlowOrchestrator.Core.Storage;

/// <summary>
/// A dispatch-ledger row whose hand-off to the runtime never completed, leased to the caller by
/// <see cref="IFlowRunStore.LeaseUnsentDispatchesAsync(TimeSpan, int, CancellationToken)"/> so it can be re-delivered.
/// </summary>
/// <param name="RunId">The run the step belongs to.</param>
/// <param name="FlowId">The flow the run executes; used to resolve the definition from the registry.</param>
/// <param name="StepKey">The runtime step key holding the ledger row, e.g. <c>"loop.3.child"</c>.</param>
public sealed record UnsentDispatch(Guid RunId, Guid FlowId, string StepKey)
{
    /// <summary>
    /// The token of the row, by which the caller says that it has sent the step
    /// (<see cref="IFlowRunStore.AnnotateDispatchAsync(Guid, string, Guid, string, CancellationToken)"/>). It is the one the row was recorded with: the first sender may only be
    /// slow, and what it says still counts. A row without one is given one by the lease. <see cref="Guid.Empty"/> from a store that has no tokens.
    /// </summary>
    public Guid DispatchToken { get; init; }
}
