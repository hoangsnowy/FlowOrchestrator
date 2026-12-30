using System.Collections;
using System.Runtime.CompilerServices;
using FlowOrchestrator.Core.Serialization;
using System.Text.Json.Serialization;

namespace FlowOrchestrator.Core.Abstractions;

/// <summary>
/// A single entry inside a <see cref="RunAfterCollection"/>: combines the legacy
/// status-based gate (<see cref="Statuses"/>) with an optional boolean expression
/// (<see cref="When"/>) that is evaluated against the run's outputs at planning time.
/// </summary>
/// <remarks>
/// The <c>[CollectionBuilder]</c> attribute together with the <see cref="Create"/> factory
/// keeps the historical collection-expression syntax compiling unchanged:
/// <code>RunAfter = new RunAfterCollection { ["validate"] = [StepStatus.Succeeded] }</code>
/// In that path the array literal is folded into a condition with only <see cref="Statuses"/> set.
/// </remarks>
[CollectionBuilder(typeof(RunAfterCondition), nameof(Create))]
[JsonConverter(typeof(RunAfterConditionJsonConverter))]
public sealed class RunAfterCondition : IEnumerable<StepStatus>
{
    /// <summary>
    /// The set of predecessor statuses that satisfy this gate. <see langword="null"/> or empty
    /// means that the predecessor may end in any way; the step still waits until it has ended.
    /// </summary>
    public StepStatus[]? Statuses { get; set; }

    /// <summary>
    /// Optional boolean expression evaluated at planning time. When present and evaluates to
    /// <see langword="false"/>, the dependent step transitions to <see cref="StepStatus.Skipped"/>
    /// and a <see cref="Expressions.WhenEvaluationTrace"/> is persisted to the step record.
    /// </summary>
    /// <remarks>
    /// Supported operators: <c>==</c>, <c>!=</c>, <c>&gt;</c>, <c>&lt;</c>, <c>&gt;=</c>, <c>&lt;=</c>,
    /// <c>&amp;&amp;</c>, <c>||</c>, <c>!</c>, parentheses. Operands are literals (number, string,
    /// <c>true</c>, <c>false</c>, <c>null</c>) and <c>@steps()</c> / <c>@triggerBody()</c> /
    /// <c>@triggerHeaders()</c> expressions.
    /// </remarks>
    public string? When { get; set; }

    /// <summary>Creates a condition from a collection-expression literal of statuses.</summary>
    public static RunAfterCondition Create(ReadOnlySpan<StepStatus> statuses)
        => new() { Statuses = statuses.ToArray() };

    /// <summary>Implicit conversion from a <see cref="StepStatus"/> array — preserves <c>StepStatus[]</c> assignment.</summary>
    public static implicit operator RunAfterCondition(StepStatus[] statuses)
        => new() { Statuses = statuses };

    /// <summary>Whether a predecessor with <paramref name="status"/> satisfies this gate.</summary>
    /// <param name="status">The status the predecessor has now.</param>
    /// <returns><see langword="true"/> for one of <see cref="Statuses"/>; without any, for every status in which a step has ended.</returns>
    /// <remarks>
    /// Without statuses, <c>Pending</c> and <c>Running</c> are no answer yet. The graph is also evaluated while the predecessor is at work, when a host starts or
    /// another step ends; a step let through then ran too early, or its <see cref="When"/> clause read an output that was not there and skipped it for good.
    /// </remarks>
    public bool AcceptsStatus(StepStatus status)
        => Statuses is { Length: > 0 } statuses
            ? Array.IndexOf(statuses, status) >= 0
            : status is StepStatus.Succeeded or StepStatus.Failed or StepStatus.Skipped;

    /// <inheritdoc/>
    public IEnumerator<StepStatus> GetEnumerator()
        => ((IEnumerable<StepStatus>)(Statuses ?? Array.Empty<StepStatus>())).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
