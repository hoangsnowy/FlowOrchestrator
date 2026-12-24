using FlowOrchestrator.Core.Abstractions;

namespace FlowOrchestrator.Core.Storage;

/// <summary>
/// How many steps of a run have each terminal status. The evidence behind a decision to complete the run: the store repeats the
/// count before it writes, and refuses when a step has changed since (<see cref="IFlowRunStore.TryCompleteRunAsync"/>).
/// </summary>
/// <param name="Succeeded">Steps that are <see cref="StepStatus.Succeeded"/>.</param>
/// <param name="Failed">Steps that are <see cref="StepStatus.Failed"/>.</param>
/// <param name="Skipped">Steps that are <see cref="StepStatus.Skipped"/>.</param>
/// <remarks>
/// Counts are enough to notice every change. A step only leaves a terminal status when an operator retries a failed one. Its new
/// attempt ends as it did before, or there is one more success, or a skip that followed from the failure is gone.
/// </remarks>
public readonly record struct RunStepTally(int Succeeded, int Failed, int Skipped)
{
    /// <summary>Counts the terminal statuses in <paramref name="statuses"/>; steps that are not over are left out.</summary>
    /// <param name="statuses">The status of every step of the run, as read for the decision.</param>
    /// <returns>The tally. O(steps in the run).</returns>
    public static RunStepTally Of(IEnumerable<StepStatus> statuses)
    {
        int succeeded = 0, failed = 0, skipped = 0;
        foreach (var status in statuses)
        {
            switch (status)
            {
                case StepStatus.Succeeded: succeeded++; break;
                case StepStatus.Failed: failed++; break;
                case StepStatus.Skipped: skipped++; break;
            }
        }

        return new RunStepTally(succeeded, failed, skipped);
    }
}
