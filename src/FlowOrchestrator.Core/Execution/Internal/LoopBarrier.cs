using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Core.Execution.Internal;

/// <summary>
/// Completion barrier for scoped (loop / ForEach) steps: keeps a loop step in
/// <see cref="StepStatus.Running"/> from the moment it fans out until every iteration of
/// its body has reached a terminal status, then settles it as <see cref="StepStatus.Succeeded"/>.
/// </summary>
/// <remarks>
/// <para>
/// Without the barrier the loop step reported <see cref="StepStatus.Succeeded"/> the instant
/// it enqueued its children, so a step declaring <c>RunAfter = { loop: [Succeeded] }</c> was
/// dispatched in parallel with — not after — the iterations. With fast children the race was
/// invisible; with a parked child (<c>WaitForSignal</c>, a polling step) the downstream step
/// ran first, which is issue #169.
/// </para>
/// <para>
/// The iteration count is read back from the loop step's own persisted output
/// (<c>{"iterations":N}</c>), which the engine writes <b>before</b> it dispatches any child.
/// Counting dispatched or started children instead would be racy: iteration 0 can finish on
/// another worker while the fan-out loop is still enqueuing iteration 1.
/// </para>
/// <para>
/// Settling is exclusive: two workers completing the last two children concurrently can both
/// observe "all terminal", but the settle write is a compare-and-swap
/// (<see cref="IFlowRunStore.TryCompleteRunningStepAsync"/>, <c>Running → Succeeded</c>), so only
/// one of them reports the loop as settled and publishes its <c>StepCompletedEvent</c>. Before
/// 2.0 the write was unconditional and both workers published the event. A ledger-based latch was
/// rejected because a synthetic key never gets a status row and would make
/// <c>HasInFlightWorkAsync</c> consider the run permanently in flight.
/// </para>
/// </remarks>
internal static class LoopBarrier
{
    private static readonly JsonSerializerOptions _webOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Reason recorded on a loop step that a deploy removed while a run was inside it.</summary>
    internal const string RemovedLoopReason = "Loop removed from the flow definition.";

    /// <summary>Property name carrying the iteration count in a loop step's output.</summary>
    private const string IterationCountProperty = "iterations";

    /// <summary>Property name carrying the <see cref="LoopBodyVersion"/> in a loop step's output.</summary>
    private const string BodyVersionProperty = "bodyVersion";

    /// <summary>Builds the output a loop step records when it fans out: what the engine needs to advance and settle it.</summary>
    /// <param name="iterations">The number of iterations.</param>
    /// <param name="bodyVersion">The version of the loop body the iterations start with.</param>
    /// <returns>The output object, serialised by the outputs repository.</returns>
    public static object FanOutOutput(int iterations, string bodyVersion) => new { iterations, bodyVersion };

    /// <summary>Reads the loop body version a loop step recorded in its output.</summary>
    /// <param name="loopOutput">The stored output; see <see cref="TryReadIterationCount"/>.</param>
    /// <returns>The version, or <see langword="null"/> for a loop started by a version that did not record one (2.0.1 or earlier).</returns>
    public static string? ReadBodyVersion(object? loopOutput)
    {
        switch (loopOutput)
        {
            case JsonElement { ValueKind: JsonValueKind.Object } element:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals(BodyVersionProperty))
                    {
                        return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
                    }
                }

                return null;

            case IDictionary<string, object?> dictionary when dictionary.TryGetValue(BodyVersionProperty, out var value):
                return value is JsonElement { ValueKind: JsonValueKind.String } text ? text.GetString() : value as string;

            default:
                return null;
        }
    }

    /// <summary>
    /// Records in a loop's output that two versions of its body work on it, unless that is recorded already or the loop
    /// never had a version. The version that started the loop then checks it for missing steps as well.
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="flow">The flow, in the version that is about to work on the loop.</param>
    /// <param name="loopKey">Runtime key of the loop step.</param>
    /// <param name="iterations">The loop's iteration count.</param>
    /// <param name="recordedVersion">The version in the loop's output, already found to differ from the flow's.</param>
    /// <param name="outputs">Repository the loop's output is written to.</param>
    /// <param name="logger">Receives one entry when the mark is written.</param>
    /// <remarks>
    /// Must be called before this version reads the rows it decides on or dispatches a step of the loop: a worker of the other
    /// version that completes a step later then reads the mark.
    /// </remarks>
    public static async ValueTask MarkMixedAsync(
        IExecutionContext ctx,
        IFlowDefinition flow,
        string loopKey,
        int iterations,
        string? recordedVersion,
        IOutputsRepository outputs,
        ILogger logger)
    {
        if (recordedVersion is null or LoopBodyVersion.Mixed)
        {
            return;
        }

        EngineLog.LoopBodyChanged(logger, loopKey, ctx.RunId);
        var loop = new StepInstance(loopKey, flow.Manifest.Steps.FindStep(loopKey)?.Type ?? "ForEach") { RunId = ctx.RunId };
        await outputs.SaveStepOutputAsync(ctx, flow, loop, new StepResult
        {
            Key = loopKey,
            Status = StepStatus.Running,
            Result = FanOutOutput(iterations, LoopBodyVersion.Mixed)
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the runtime keys of the loop steps enclosing <paramref name="runtimeStepKey"/>,
    /// innermost first — e.g. <c>"outer.1.inner.0.child"</c> yields
    /// <c>["outer.1.inner", "outer"]</c>. Empty for a top-level step.
    /// </summary>
    /// <param name="runtimeStepKey">A runtime step key, possibly carrying iteration indices.</param>
    public static IReadOnlyList<string> EnclosingLoopKeys(string runtimeStepKey)
        => RuntimeStepKey.EnclosingScopeKeys(runtimeStepKey);

    /// <summary>
    /// Reads the iteration count a loop step recorded in its output.
    /// </summary>
    /// <param name="loopOutput">
    /// The stored output, as returned by <see cref="IOutputsRepository.GetStepOutputAsync"/> —
    /// a <see cref="JsonElement"/> for every first-party store, but tolerant of a raw
    /// dictionary or boxed integer so custom stores keep working.
    /// </param>
    /// <param name="iterations">The number of iterations the loop fanned out.</param>
    /// <returns><see langword="true"/> when a non-negative count could be read.</returns>
    public static bool TryReadIterationCount(object? loopOutput, out int iterations)
    {
        iterations = 0;
        switch (loopOutput)
        {
            case null:
                return false;

            case int boxed:
                iterations = boxed;
                return boxed >= 0;

            case JsonElement element:
                return TryReadFromJson(element, out iterations);

            case IDictionary<string, object?> dictionary:
                foreach (var entry in dictionary)
                {
                    if (!string.Equals(entry.Key, IterationCountProperty, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    return TryReadIterationCount(entry.Value, out iterations);
                }

                return false;

            default:
                return false;
        }
    }

    /// <summary>
    /// Determines whether every step of every iteration of <paramref name="runtimeLoopKey"/>
    /// has reached a terminal status.
    /// </summary>
    /// <param name="flow">Flow whose manifest supplies the loop body's child keys.</param>
    /// <param name="runtimeLoopKey">Runtime key of the loop step (may itself be scoped).</param>
    /// <param name="iterations">Iteration count read from the loop's output.</param>
    /// <param name="statuses">Current runtime status map for the run.</param>
    /// <remarks>
    /// A child that never ran because its <c>RunAfter</c> could not be satisfied is recorded
    /// <see cref="StepStatus.Skipped"/> by the engine's blocked-step pass, which is terminal —
    /// so a failing iteration settles the barrier instead of deadlocking it. A nested loop child
    /// settles through its own barrier before it counts as terminal here.
    /// <para>
    /// An iteration the <see cref="LoopAdmission"/> gate has not handed out yet has no status rows
    /// at all, so it reads as non-terminal and holds the barrier open — which is exactly right: a
    /// throttled loop is not finished just because the iterations admitted so far are.
    /// </para>
    /// </remarks>
    public static bool AllIterationsSettled(
        IFlowDefinition flow,
        string runtimeLoopKey,
        int iterations,
        IReadOnlyDictionary<string, StepStatus> statuses)
    {
        if (flow.Manifest.Steps.FindStep(runtimeLoopKey) is not IScopedStep scoped || scoped.Steps.Count == 0)
        {
            return true;
        }

        // Scanned highest-index-first. The result is a conjunction over every (iteration, child)
        // pair, so the visit order cannot change it — only where the scan exits. Under the default
        // sequential ConcurrencyLimit the body completes in index order, so the outstanding
        // iteration is the last one and the scan stops on its first probe instead of re-walking
        // every finished iteration on every child completion (which made the barrier check
        // O(iterations²) over the life of a loop run). The per-iteration test is shared with
        // LoopAdmission so the barrier and the admission gate can never disagree on what "this
        // iteration is finished" means.
        for (var index = iterations - 1; index >= 0; index--)
        {
            if (!LoopAdmission.IsIterationSettled(scoped, runtimeLoopKey, index, statuses))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Settles every candidate loop step whose iterations have all reached a terminal status,
    /// persisting <see cref="StepStatus.Succeeded"/> for it.
    /// </summary>
    /// <param name="flow">The flow being executed.</param>
    /// <param name="runId">The run whose loop steps are being settled.</param>
    /// <param name="candidateLoopKeys">
    /// Runtime loop keys to consider, innermost first — settling an inner loop can settle the
    /// outer one in the same pass, so ordering matters.
    /// </param>
    /// <param name="statuses">Status map as read before this pass; not mutated.</param>
    /// <param name="outputs">Repository the iteration count is read from.</param>
    /// <param name="runStore">Store the settled status is written to.</param>
    /// <returns>
    /// The loop keys this call settled, in the order they settled. A loop another caller settled first
    /// (its compare-and-swap won) is not included, so the caller publishes each loop's completion once.
    /// </returns>
    public static async Task<IReadOnlyList<string>> SettleAsync(
        IFlowDefinition flow,
        Guid runId,
        IReadOnlyList<string> candidateLoopKeys,
        IReadOnlyDictionary<string, StepStatus> statuses,
        IOutputsRepository outputs,
        IFlowRunStore runStore)
    {
        if (candidateLoopKeys.Count == 0)
        {
            return [];
        }

        // Local copy so an inner loop settled in this pass is visible when the outer loop's
        // children are checked, without a storage round-trip per level.
        Dictionary<string, StepStatus>? working = null;
        List<string>? settled = null;

        foreach (var loopKey in candidateLoopKeys)
        {
            var view = (IReadOnlyDictionary<string, StepStatus>?)working ?? statuses;
            if (!view.TryGetValue(loopKey, out var loopStatus) || loopStatus != StepStatus.Running)
            {
                continue;
            }

            if (flow.Manifest.Steps.FindStep(loopKey) is not IScopedStep)
            {
                continue;
            }

            var output = await outputs.GetStepOutputAsync(runId, loopKey).ConfigureAwait(false);
            if (!TryReadIterationCount(output, out var iterations))
            {
                continue;
            }

            if (!AllIterationsSettled(flow, loopKey, iterations, view))
            {
                continue;
            }

            // Compare-and-swap, O(1) per settled loop (one conditional write in place of the old
            // unconditional one, so no extra round trip per step completion). Two workers that
            // complete the last two children of a loop concurrently both reach this line; only the
            // one whose write moves the row out of Running reports the loop as settled, so the loop's
            // StepCompletedEvent and its graph continuation happen once.
            var won = await runStore.TryCompleteRunningStepAsync(
                runId,
                loopKey,
                StepStatus.Succeeded.ToString(),
                JsonSerializer.Serialize(new { iterations }, _webOptions),
                null).ConfigureAwait(false);

            // Either way the loop is terminal now: a lost swap means another writer already moved it
            // out of Running (a concurrent settle, or a run-control abandon), and every such writer
            // writes a terminal status. Recording it in the local view keeps the outer-loop check
            // below correct for the loser too — the loser may hold a fresher view of the outer
            // loop's other iterations than the winner did, and its outer settle is itself a swap.
            working ??= new Dictionary<string, StepStatus>(statuses, StringComparer.Ordinal);
            working[loopKey] = StepStatus.Succeeded;
            if (won)
            {
                (settled ??= []).Add(loopKey);
            }
        }

        return settled is null ? [] : settled;
    }

    /// <summary>
    /// Returns the runtime keys of every scoped step currently parked on its barrier,
    /// innermost first. Used by run recovery to settle loops whose last child completed
    /// while the host was down.
    /// </summary>
    /// <param name="flow">The flow being recovered.</param>
    /// <param name="statuses">Current runtime status map for the run.</param>
    public static IReadOnlyList<string> RunningLoopKeys(
        IFlowDefinition flow,
        IReadOnlyDictionary<string, StepStatus> statuses)
    {
        List<string>? running = null;
        foreach (var (stepKey, status) in statuses)
        {
            if (status != StepStatus.Running || flow.Manifest.Steps.FindStep(stepKey) is not IScopedStep)
            {
                continue;
            }

            (running ??= []).Add(stepKey);
        }

        if (running is null)
        {
            return [];
        }

        // Deepest scope first, mirroring EnclosingLoopKeys' ordering contract.
        running.Sort(static (left, right) => CountSegments(right).CompareTo(CountSegments(left)));
        return running;
    }

    /// <summary>
    /// Returns the loops of a run that the manifest no longer contains and that nothing in flight can still finish:
    /// their row is <see cref="StepStatus.Running"/>, their fan-out is recorded, and no step of any iteration is
    /// running, pending, claimed or queued.
    /// </summary>
    /// <param name="flow">The flow being recovered.</param>
    /// <param name="runId">The run being recovered.</param>
    /// <param name="statuses">Current runtime status map for the run.</param>
    /// <param name="inFlightKeys">Reads the dispatched and claimed step keys; called only when a candidate exists.</param>
    /// <param name="outputs">Repository the loop's iteration count is read from.</param>
    /// <remarks>
    /// A loop with a step still in flight is left alone: that step's own delivery records it, and the continuation
    /// after it closes the loop. A nested loop counts as in flight for its outer loop until it is closed, so the
    /// caller repeats until nothing is returned. O(steps in the run), used by recovery only.
    /// </remarks>
    public static async Task<IReadOnlyList<string>> RemovedLoopKeysAsync(
        IFlowDefinition flow,
        Guid runId,
        IReadOnlyDictionary<string, StepStatus> statuses,
        Func<Task<IReadOnlyCollection<string>>> inFlightKeys,
        IOutputsRepository outputs)
    {
        List<string>? removed = null;
        IReadOnlyCollection<string>? inFlight = null;
        foreach (var (stepKey, status) in statuses)
        {
            if (status != StepStatus.Running || flow.Manifest.Steps.FindStep(stepKey) is IScopedStep)
            {
                continue;
            }

            var output = await outputs.GetStepOutputAsync(runId, stepKey).ConfigureAwait(false);
            if (!TryReadIterationCount(output, out _))
            {
                continue;
            }

            inFlight ??= await inFlightKeys().ConfigureAwait(false);
            if (!HasOpenIteration(stepKey, statuses, inFlight))
            {
                (removed ??= []).Add(stepKey);
            }
        }

        return removed is null ? [] : removed;
    }

    private static bool HasOpenIteration(
        string loopKey, IReadOnlyDictionary<string, StepStatus> statuses, IReadOnlyCollection<string> inFlight)
    {
        var prefix = loopKey + ".";
        var sawIteration = false;
        foreach (var (key, status) in statuses)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            sawIteration = true;
            if (status is StepStatus.Running or StepStatus.Pending)
            {
                return true;
            }
        }

        foreach (var key in inFlight)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal) && !statuses.ContainsKey(key))
            {
                return true;
            }
        }

        // Running with an iteration count but no iteration at all: not a loop parked on its barrier (a fan-out in
        // progress, or an ordinary step being retried whose output happens to have that shape). Leave it alone.
        return !sawIteration;
    }

    private static bool TryReadFromJson(JsonElement element, out int iterations)
    {
        iterations = 0;
        if (element.ValueKind == JsonValueKind.Number)
        {
            return element.TryGetInt32(out iterations) && iterations >= 0;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (!string.Equals(property.Name, IterationCountProperty, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return property.Value.ValueKind == JsonValueKind.Number
                && property.Value.TryGetInt32(out iterations)
                && iterations >= 0;
        }

        return false;
    }

    private static int CountSegments(string key) => key.AsSpan().Count('.');
}
