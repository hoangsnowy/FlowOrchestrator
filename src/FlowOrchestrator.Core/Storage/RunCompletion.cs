using FlowOrchestrator.Core.Abstractions;

namespace FlowOrchestrator.Core.Storage;

/// <summary>
/// A request to complete a run, with what must still hold when the store writes it. See
/// <see cref="IFlowRunStore.TryCompleteRunAsync"/>.
/// </summary>
/// <param name="RunId">The run to complete.</param>
/// <param name="Status">The terminal status to set.</param>
public sealed record RunCompletion(Guid RunId, string Status)
{
    /// <summary>
    /// Every step of the run with its status, as read for the decision, or <see langword="null"/> when <see cref="Status"/> does not
    /// depend on them, as for a cancelled run. The run is only completed while its steps are still exactly these.
    /// </summary>
    public IReadOnlyDictionary<string, StepStatus>? DecidedOn { get; init; }

    /// <summary>
    /// Whether the run may be completed although a step is queued or claimed and has no status row. <see langword="true"/> for a
    /// caller that has established that nobody will run such a step any more, for example startup recovery.
    /// </summary>
    public bool IgnoresUnstartedSteps { get; init; }
}
