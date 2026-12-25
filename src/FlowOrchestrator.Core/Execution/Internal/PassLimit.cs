using FlowOrchestrator.Core.Abstractions;

namespace FlowOrchestrator.Core.Execution.Internal;

/// <summary>How often a graph is evaluated again because the last evaluation has written a status row.</summary>
internal static class PassLimit
{
    /// <summary>
    /// Returns <see langword="true"/> once <paramref name="pass"/> exceeds the number of passes that a cascade of skips and settled loops could need: one per step in the
    /// manifest, across every scope, plus slack.
    /// </summary>
    /// <param name="flow">The flow being executed.</param>
    /// <param name="pass">The 1-based number of the pass that just finished.</param>
    /// <returns>Whether to stop.</returns>
    /// <remarks>
    /// Every extra pass is caused by a status row the previous one wrote, so a converging cascade needs at most one pass per dependency level. The deep count walks
    /// nested scopes and is only taken once the cheap top-level bound is exceeded, so the common completion never pays for it.
    /// </remarks>
    public static bool IsReached(IFlowDefinition flow, int pass)
    {
        const int slack = 4;
        return pass > flow.Manifest.Steps.Count + slack && pass > CountStepsDeep(flow.Manifest.Steps) + slack;
    }

    private static int CountStepsDeep(StepCollection steps)
    {
        var count = 0;
        foreach (var metadata in steps.Values)
        {
            count++;
            if (metadata is IScopedStep scoped)
            {
                count += CountStepsDeep(scoped.Steps);
            }
        }

        return count;
    }
}
