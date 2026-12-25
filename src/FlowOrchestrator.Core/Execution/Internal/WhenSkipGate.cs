using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Expressions;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Core.Execution.Internal;

/// <summary>
/// Schedule-time gate for a ready step: evaluates its <c>When</c> clauses and, when one is false, records
/// the step <see cref="StepStatus.Skipped"/> under the step claim — the same decision, skip reason and
/// persisted trace the engine's graph continuation applies before it dispatches a successor.
/// </summary>
/// <remarks>
/// <para>
/// <c>When</c> is evaluated only when a step is SCHEDULED; <c>RunStepAsync</c> never re-checks it. Every
/// path that dispatches a ready step outside the continuation — startup recovery today — must therefore go
/// through this gate, or a host that died between a parent's completion and its continuation executes a
/// child whose <c>When</c> is false on restart.
/// </para>
/// <para>
/// The engine still carries its own copy (<c>FlowOrchestratorEngine.EvaluateWhenAsync</c>), which
/// additionally emits the <c>flow.step.when</c> span and the skip counter. The two must keep the same skip
/// reason text and trace shape; folding the engine's copy onto this type is tracked as follow-up work.
/// </para>
/// </remarks>
internal sealed class WhenSkipGate
{
    private static readonly JsonSerializerOptions TraceJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly WhenClauseEvaluator _evaluator;
    private readonly IFlowRunRuntimeStore _runtimeStore;
    private readonly ILogger _logger;

    /// <summary>Initialises the gate.</summary>
    /// <param name="evaluator">Evaluator that resolves the <c>When</c> expressions against the run's state.</param>
    /// <param name="runtimeStore">Store that owns the step claim and the skipped-status write.</param>
    /// <param name="logger">Logger for malformed-expression diagnostics.</param>
    public WhenSkipGate(WhenClauseEvaluator evaluator, IFlowRunRuntimeStore runtimeStore, ILogger logger)
    {
        _evaluator = evaluator;
        _runtimeStore = runtimeStore;
        _logger = logger;
    }

    /// <summary>
    /// Evaluates <paramref name="metadata"/>'s <c>When</c> clauses for <paramref name="stepKey"/> and records
    /// the step skipped when one of them is false.
    /// </summary>
    /// <param name="ctx">Execution context of the run (trigger body and headers feed the expressions).</param>
    /// <param name="flow">The flow being executed.</param>
    /// <param name="stepKey">The (runtime) key of the ready step.</param>
    /// <param name="metadata">The step's manifest metadata.</param>
    /// <returns>Whether the step may be dispatched, and if not, whether this call has recorded that.</returns>
    /// <remarks>
    /// A malformed expression is an authoring error and skips the step with a synthetic trace, exactly as the
    /// engine does, so the dashboard surfaces it. Cost: one evaluation (output reads per referenced step)
    /// plus, on a false clause, one status write.
    /// </remarks>
    public async ValueTask<WhenVerdict> SkipIfFalseAsync(IExecutionContext ctx, IFlowDefinition flow, string stepKey, StepMetadata metadata)
    {
        if (metadata.RunAfter.Count == 0 || !HasAnyWhen(metadata))
        {
            return WhenVerdict.Runs;
        }

        WhenEvaluationTrace? trace;
        try
        {
            // The step key gives the evaluator the loop scope, so @steps('sibling') inside a ForEach body resolves
            // to this iteration's sibling, exactly as in the graph continuation.
            trace = await _evaluator.EvaluateAsync(ctx, flow, metadata, stepKey).ConfigureAwait(false);
        }
        catch (FlowExpressionException ex)
        {
            EngineLog.WhenEvaluationFailed(_logger, ex, stepKey);
            trace = new WhenEvaluationTrace
            {
                Expression = ex.Expression,
                Resolved = ex.Message,
                Result = false
            };
        }

        if (trace is null)
        {
            return WhenVerdict.Runs;
        }

        // Refused when another worker has the step; then that one records the skip.
        var isRecorded = await _runtimeStore.TryRecordSkippedStepAsync(
            new StepSkip(ctx.RunId, stepKey, metadata.Type, $"When clause '{trace.Expression}' evaluated to false ({trace.Resolved}).")
            {
                EvaluationTraceJson = JsonSerializer.Serialize(trace, TraceJsonOptions)
            }).ConfigureAwait(false);
        return isRecorded ? WhenVerdict.Skipped : WhenVerdict.SkippedElsewhere;
    }

    /// <summary>
    /// Records <paramref name="stepKey"/> skipped because its <c>runAfter</c> prerequisites finished in a status
    /// the clause does not accept — the continuation's blocked-step pass.
    /// </summary>
    /// <param name="runId">The run the step belongs to.</param>
    /// <param name="stepKey">The (runtime) key of the blocked step.</param>
    /// <param name="stepType">The step's handler type name, stored with the skipped row.</param>
    /// <param name="ruledOutBy">The prerequisite that rules the step out.</param>
    /// <returns><see langword="true"/> when this call recorded the skip.</returns>
    public Task<bool> TrySkipBlockedAsync(Guid runId, string stepKey, string stepType, StepPrerequisite ruledOutBy)
        => _runtimeStore.TryRecordSkippedStepAsync(
            new StepSkip(runId, stepKey, stepType, StepSkipReasons.PrerequisitesUnmet) { RuledOutBy = ruledOutBy });

    // foreach rather than LINQ: RunAfter is small, but this runs once per ready step and a closure-free walk
    // allocates nothing.
    private static bool HasAnyWhen(StepMetadata metadata)
    {
        foreach (var condition in metadata.RunAfter.Values)
        {
            if (!string.IsNullOrWhiteSpace(condition.When))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>What <see cref="WhenSkipGate.SkipIfFalseAsync"/> has found.</summary>
internal enum WhenVerdict
{
    /// <summary>The step has no <c>When</c> clause, or every clause is true.</summary>
    Runs,

    /// <summary>A clause is false, and the call has recorded the skip.</summary>
    Skipped,

    /// <summary>A clause is false, and another worker has claimed the step to record that. Nothing was written.</summary>
    SkippedElsewhere
}
