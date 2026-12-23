using System.Runtime.CompilerServices;
using FlowOrchestrator.Core.Abstractions;

namespace FlowOrchestrator.Core.Execution.Internal;

/// <summary>
/// Identifies the shape of a loop body — its steps and what each runs after — so a worker can tell that a run entered
/// the loop under a different body than the one in its own manifest.
/// </summary>
/// <remarks>
/// <para>
/// A <c>ForEach</c> records this value in its output next to the iteration count when it fans out. While it matches, no
/// iteration can miss a step of the body, and the engine relies on the dependents of each completed step alone. When it
/// differs, a deploy changed the body while the run was inside the loop, and iterations handled by the other version may
/// miss steps that no later completion names (<c>FlowOrchestratorEngine.CatchUpLoopAsync</c>).
/// </para>
/// <para>
/// Only what decides whether an iteration can miss a step is covered: the direct child keys, their <c>RunAfter</c> keys and
/// the statuses those accept. A changed handler type, input or <c>When</c> clause does not make a difference, and a nested
/// loop records the version of its own body.
/// </para>
/// </remarks>
internal static class LoopBodyVersion
{
    /// <summary>
    /// Recorded once two versions of the body have worked on the same loop. It matches no body, so every worker keeps
    /// checking the loop, including one that a rollback returned to the version that started it.
    /// </summary>
    public const string Mixed = "mixed";

    private static readonly ConditionalWeakTable<StepCollection, string> Cache = new();

    /// <summary>Returns the version of <paramref name="body"/>. O(1) after the first call for a manifest.</summary>
    /// <param name="body">The loop's direct child steps.</param>
    /// <returns>Sixteen lower-case hexadecimal digits.</returns>
    public static string Of(StepCollection body) => Cache.GetValue(body, static steps => Compute(steps));

    private static string Compute(StepCollection body)
    {
        // FNV-1a, 64 bit: stable across processes, unlike string.GetHashCode().
        var hash = 14695981039346656037UL;
        foreach (var (key, step) in body.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            Add(key, '\n');
            foreach (var (dependency, condition) in step.RunAfter.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                Add(dependency, '\t');
                foreach (var status in (condition.Statuses ?? []).Order())
                {
                    Add(status.ToString(), ' ');
                }
            }
        }

        return hash.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);

        // The separators occur in no step key, so ("ab") and ("a", "b") differ.
        void Add(string text, char separator)
        {
            foreach (var c in text)
            {
                hash = (hash ^ c) * 1099511628211UL;
            }

            hash = (hash ^ separator) * 1099511628211UL;
        }
    }
}
