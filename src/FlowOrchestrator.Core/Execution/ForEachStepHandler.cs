using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution.Internal;

namespace FlowOrchestrator.Core.Execution;

/// <summary>
/// Built-in step handler for the <c>"ForEach"</c> step type.
/// Resolves the iteration source via <see cref="ForEachSourceResolver"/>, then returns a
/// <see cref="StepDispatchHint"/> instructing the engine to enqueue each child step.
/// </summary>
/// <remarks>
/// <para>
/// Concurrency is controlled by <see cref="LoopStepMetadata.ConcurrencyLimit"/>, which this handler
/// enforces by fanning out only the first <c>ConcurrencyLimit</c> iterations. Every later iteration
/// is admitted by <see cref="LoopAdmission"/> from the DAG continuation, as an earlier one settles —
/// so <c>ConcurrencyLimit = 1</c> really does run the body one iteration at a time even when it
/// parks on a <c>WaitForSignal</c> or a polling step (issue #181).
/// Child steps receive <c>__loopItem</c> and <c>__loopIndex</c> injected into their inputs.
/// </para>
/// <para>
/// A loop that fans out returns <see cref="StepStatus.Running"/>, not
/// <see cref="StepStatus.Succeeded"/>: the loop step is settled — by <see cref="LoopBarrier"/>,
/// from the continuation of its last child — only once every iteration reached a terminal
/// status. That is what makes a step declaring <c>RunAfter = { loop: [Succeeded] }</c> run
/// <b>after</b> the loop body instead of racing it. A loop with nothing to run (zero items, or
/// an empty body) still returns <see cref="StepStatus.Succeeded"/> immediately — there is no
/// barrier to wait on. A source that is there and is not a list fails the step.
/// </para>
/// </remarks>
public sealed class ForEachStepHandler : IStepHandler
{
    /// <inheritdoc/>
    public ValueTask<object?> ExecuteAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step)
    {
        if (flow.Manifest.Steps.FindStep(step.Key) is not LoopStepMetadata loopMetadata)
        {
            return ValueTask.FromResult<object?>(null);
        }

        var source = ForEachSourceResolver.Resolve(loopMetadata.ForEach, context.TriggerData, context.TriggerHeaders);
        if (ForEachSourceResolver.DescribeIfNotAList(source) is { } kind)
        {
            // Not zero iterations: the work would be left out, and the run succeed.
            return ValueTask.FromResult<object?>(new StepResult
            {
                Key = step.Key,
                Status = StepStatus.Failed,
                FailedReason = $"The ForEach source{ExpressionOf(loopMetadata.ForEach)} is {kind}, not a list."
            });
        }

        var items = ForEachSourceResolver.ToItemList(source);

        // Nothing to wait for: no items, or a loop declared without a body. Settle immediately —
        // arming the barrier here would park the loop step on children that never exist.
        if (items.Count == 0 || loopMetadata.Steps.Count == 0)
        {
            return ValueTask.FromResult<object?>(new StepResult
            {
                Key = step.Key,
                Status = StepStatus.Succeeded,
                Result = new { iterations = 0 }
            });
        }

        var entryChildren = LoopAdmission.EntrySteps(loopMetadata);

        // Only the first window of iterations is fanned out here. The rest are admitted one settled
        // iteration at a time by the continuation's admission pass — dispatching them all now and
        // spacing them with a delay (the pre-#181 behaviour) bounds nothing, because a body that
        // parks stays live long after its delay elapsed.
        var window = Math.Min(items.Count, LoopAdmission.ConcurrencyLimitOf(loopMetadata));
        var children = new List<StepDispatchRequest>(window * entryChildren.Count);

        for (var index = 0; index < window; index++)
        {
            var item = items[index];
            var isShared = false;

            foreach (var (childKey, childMetadata) in entryChildren)
            {
                // Each entry step gets an item of its own; most loops have one, which takes the one in the list.
                item = isShared ? ForEachSourceResolver.CopyContainers(item) : item;
                isShared = true;
                var runtimeChildKey = $"{step.Key}.{index}.{childKey}";
                children.Add(new StepDispatchRequest(
                    StepKey: runtimeChildKey,
                    StepType: childMetadata.Type,
                    Inputs: BuildChildInputs(childMetadata.Inputs, item, index),
                    Delay: null));
            }
        }

        // Running arms the completion barrier (see the remarks on this type). The iteration count
        // is persisted with this result and is what LoopBarrier reads back to know how many
        // iterations it must account for before settling the loop step. The body version tells a later version of the
        // flow that these iterations started without the steps it added.
        var result = new StepResult
        {
            Key = step.Key,
            Status = StepStatus.Running,
            Result = LoopBarrier.FanOutOutput(items.Count, LoopBodyVersion.Of(loopMetadata.Steps)),
            DispatchHint = new StepDispatchHint(children)
        };

        return ValueTask.FromResult<object?>(result);
    }

    // Only an expression is shown: any other text is data.
    private static string ExpressionOf(object? source)
    {
        var text = (source as string ?? (source is JsonElement { ValueKind: JsonValueKind.String } json ? json.GetString() : null))?.Trim();
        return text?.StartsWith('@') == true ? $" {text}" : string.Empty;
    }

    private static IDictionary<string, object?> BuildChildInputs(IDictionary<string, object?> metadataInputs, object? item, int index)
    {
        var result = new Dictionary<string, object?>(metadataInputs, StringComparer.Ordinal);
        result["__loopItem"] = item;
        result["__loopIndex"] = index;
        return result;
    }
}
