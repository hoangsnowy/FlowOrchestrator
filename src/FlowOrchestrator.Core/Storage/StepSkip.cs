using FlowOrchestrator.Core.Abstractions;

namespace FlowOrchestrator.Core.Storage;

/// <summary>
/// A step to record as <see cref="StepStatus.Skipped"/>, with what must still hold when the store writes it. See
/// <see cref="IFlowRunRuntimeStore.TryRecordSkippedStepAsync"/>.
/// </summary>
/// <param name="RunId">The run owning the step.</param>
/// <param name="StepKey">Runtime key of the step, e.g. <c>"loop.3.child"</c>.</param>
/// <param name="StepType">Its handler type name, stored with the row.</param>
/// <param name="Reason">Why it is skipped, stored as the row's error message.</param>
public sealed record StepSkip(Guid RunId, string StepKey, string StepType, string? Reason)
{
    /// <summary>The evaluated <c>When</c> clause as JSON, or <see langword="null"/> when no clause was involved.</summary>
    public string? EvaluationTraceJson { get; init; }

    /// <summary>
    /// The prerequisite whose status rules the step out, or <see langword="null"/> when the skip does not depend on one. The step
    /// is only skipped while the prerequisite still has that status: an operator's retry may have reopened it since.
    /// </summary>
    public StepPrerequisite? RuledOutBy { get; init; }

    /// <summary>
    /// Whether the step is also skipped when it is claimed, provided the claim is left behind: the step has no status row, is not
    /// in the dispatch ledger, and nobody holds a live lease on it.
    /// </summary>
    /// <remarks>
    /// Before 2.1 the claim and the skip were two writes, and a worker that failed between them left such a claim, which kept the
    /// run open. Replicas of those versions, and stores without an atomic
    /// <see cref="IFlowRunRuntimeStore.TryRecordSkippedStepAsync"/>, still can.
    /// </remarks>
    public bool TakesOverAbandonedClaim { get; init; }
}

/// <summary>A step another one waits for, and the terminal status it was seen in.</summary>
/// <param name="StepKey">Runtime key of the prerequisite.</param>
/// <param name="Status">Its status when the decision was taken.</param>
public sealed record StepPrerequisite(string StepKey, StepStatus Status);
