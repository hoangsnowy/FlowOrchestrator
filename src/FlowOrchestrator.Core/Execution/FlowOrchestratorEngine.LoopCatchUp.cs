using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Observability;

namespace FlowOrchestrator.Core.Execution;

/// <summary>
/// Loop catch-up partial of <see cref="FlowOrchestratorEngine"/>: advances a loop whose body a deploy changed while the run
/// was inside it.
/// </summary>
internal sealed partial class FlowOrchestratorEngine
{
    /// <summary>
    /// Advances a loop that did not start with the body in this manifest: runs the steps its iterations miss, starts the
    /// iterations that have not started, and settles it once every iteration has every step.
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="flow">The flow being executed.</param>
    /// <param name="loopKey">Runtime key of the loop step.</param>
    /// <param name="scoped">The loop's body in this manifest.</param>
    /// <param name="iterations">The loop's iteration count.</param>
    /// <param name="recordedVersion">The body version in the loop's output; <see langword="null"/> for a loop started by 2.0.1 or earlier.</param>
    /// <param name="touchedIterations">The iterations a changed row belongs to, or <see langword="null"/> when the loop step itself completed.</param>
    /// <param name="changed">The changed rows; their dependents are left to the frontier evaluation of the same pass.</param>
    /// <param name="redelivered">Whether an earlier continuation may have advanced the loop for the same rows already.</param>
    /// <param name="slotMayBeGone">Whether that one may have given away the slot of a touched iteration.</param>
    /// <returns>What was enqueued and written.</returns>
    /// <remarks>
    /// <para>
    /// <b>Why it is needed.</b> The new body can have a step that an iteration started by the other version never got. The
    /// frontier only visits dependents of a step that completes, so nothing would dispatch it, and the loop would wait for it
    /// until the next restart. The regular path cannot find it either: it tells started from unstarted iterations by their
    /// entry steps, which may be the new ones.
    /// </para>
    /// <para>
    /// <b>Concurrency limit.</b> The last step of an iteration frees one slot, and this call gives it to one iteration: the
    /// lowest that misses a step or has not started. More start only when the limit has room even if every idle-looking
    /// iteration is about to continue on another worker (its last step recorded, the next not dispatched yet). In that moment
    /// this call may also dispatch such a next step itself; the ledger absorbs the duplicate, but a delay that the previous
    /// step asked for (<see cref="IStepResult.DelayNextStep"/>) is then lost. When the message of an iteration's last step is
    /// delivered again, its slot may have been given away before, so it counts as free only if no iteration is at work: any
    /// that is gives its own slot on when it ends.
    /// </para>
    /// <para>
    /// <b>No lost wake-up.</b> The mark is written before the rows are read, and the rows are read again after every skip this
    /// call records. So of two workers finishing the loop's last steps, or recording its last skips, the later one sees the
    /// other's rows, whichever version it runs.
    /// </para>
    /// <para>
    /// <b>Complexity per step completion:</b> O(|body|) keyed reads while the iteration is open. When an iteration ends, one
    /// read of the run's status map and one of its ledger, plus one more pair per level of a skip cascade. That is
    /// O(steps in the run) per iteration, paid only for the rest of a loop that was in flight when its body changed.
    /// </para>
    /// </remarks>
    private async Task<LoopAdvance> CatchUpLoopAsync(
        IExecutionContext ctx,
        IFlowDefinition flow,
        string loopKey,
        IScopedStep scoped,
        int iterations,
        string? recordedVersion,
        HashSet<int>? touchedIterations,
        List<string> changed,
        bool redelivered,
        bool slotMayBeGone)
    {
        var runId = ctx.RunId;
        await LoopBarrier.MarkMixedAsync(ctx, flow, loopKey, iterations, recordedVersion, _outputsRepository, _logger).ConfigureAwait(false);

        var admitted = 0;
        var freedSlots = int.MaxValue;
        IReadOnlyDictionary<string, StepStatus>? openRows = null;
        var repeated = false;
        List<string>? skipped = null;
        if (touchedIterations is not null)
        {
            var keys = new List<string> { loopKey };
            foreach (var index in touchedIterations)
            {
                LoopAdmission.AddIterationKeys(scoped, loopKey, index, keys);
            }

            var rows = await _runtimeStore.GetStepStatusesAsync(runId, keys).ConfigureAwait(false);
            if (!rows.TryGetValue(loopKey, out var loopStatus) || loopStatus != StepStatus.Running)
            {
                return IsOver(rows, loopKey) ? AlreadyOver : default;
            }

            var frontier = new HashSet<string>(StringComparer.Ordinal);
            foreach (var changedKey in changed)
            {
                FlowTopology.For(flow).TryAddDependents(flow.Manifest.Steps, changedKey, frontier);
            }

            // foreach on purpose (CLAUDE.md hot-path rule): per step completion, no closure.
            foreach (var index in touchedIterations)
            {
                // The loop step ran again over fewer items. This iteration has no place in the loop any more, but had a slot.
                slotMayBeGone |= index >= iterations;
                if (index < iterations && !LoopAdmission.IsIterationSettled(scoped, loopKey, index, rows))
                {
                    openRows = rows;
                }
            }

            // A repeated message says nothing about slots: its iteration may have handed its own on long ago, also when this body
            // finds a step missing in it. The iterations are then looked at as a whole.
            freedSlots = slotMayBeGone ? 1 : 0;
            foreach (var index in slotMayBeGone ? [] : touchedIterations.Where(index => index < iterations))
            {
                if (LoopAdmission.IsIterationSettled(scoped, loopKey, index, rows))
                {
                    freedSlots++;
                    continue;
                }

                // The iteration goes on, so it still holds its slot: whatever is due in it may run now.
                var resumed = await ResumeIterationAsync(ctx, flow, EvaluateIteration(flow, loopKey, scoped, index, rows), frontier, redelivered).ConfigureAwait(false);
                admitted += resumed.Dispatched;
                if (resumed.Dispatched == 0 && resumed.Skipped is { } written)
                {
                    // Nothing runs in the iteration on account of this call, so continue from the skips here. Otherwise the
                    // dispatched step does: it completes after these rows were written.
                    (skipped ??= []).AddRange(written);
                    repeated |= resumed.IsSkippedByOthers;
                }
            }

            if (freedSlots == 0)
            {
                // A skip can end the iteration or make its next step due: the next pass continues from it.
                return new LoopAdvance(admitted, Settled: false, Skipped: skipped, Wrote: skipped is not null, repeated, openRows);
            }
        }

        var limit = LoopAdmission.ConcurrencyLimitOf(scoped as StepMetadata);
        var used = 0;
        var wrote = skipped is not null;
        while (true)
        {
            var statuses = await _runtimeStore.GetStepStatusesAsync(runId).ConfigureAwait(false);
            if (!statuses.TryGetValue(loopKey, out var loopStatus) || loopStatus != StepStatus.Running)
            {
                return new LoopAdvance(admitted, Settled: false, skipped, wrote, repeated);
            }

            var dispatched = await _runStore.GetDispatchedStepKeysAsync(runId).ConfigureAwait(false);
            var atWork = LoopAdmission.IterationsAtWork(loopKey, statuses, dispatched);
            var open = new List<int>();
            var idle = 0;
            for (var index = 0; index < iterations; index++)
            {
                if (LoopAdmission.IsIterationSettled(scoped, loopKey, index, statuses))
                {
                    continue;
                }

                open.Add(index);
                if (!atWork.Contains(index) && LoopAdmission.HasAnyRow(scoped, loopKey, index, statuses))
                {
                    idle++;
                }
            }

            if (open.Count == 0)
            {
                return new LoopAdvance(admitted, await SettleLoopAsync(runId, loopKey, iterations).ConfigureAwait(false), skipped, wrote, repeated);
            }

            // When the loop itself continues (a second fan-out, or a repeated message) or a message is repeated, nothing says that
            // a slot is free. With no iteration at work one is given away all the same, to the first that can go on.
            var freed = touchedIterations is not null && !slotMayBeGone ? freedSlots
                : atWork.Count > 0 ? 0
                : idle > 0 ? 1
                : freedSlots;
            var slots = Math.Max((long)freed, (long)limit - atWork.Count - idle);
            var skippedHere = false;
            if (slotMayBeGone && touchedIterations is not null)
            {
                // The steps that follow from the repeated message are dispatched whatever is decided here, so the slot is theirs.
                open = [.. open.Where(touchedIterations.Contains), .. open.Where(index => !touchedIterations.Contains(index))];
            }

            // Another worker goes through the same iterations: it was first with a skip, and may have started the step after that. So
            // nothing is started before the rows are read again. The skips in the iterations after that are recorded all the same;
            // otherwise two workers could make each other read the whole run once for every iteration.
            var isMetByAnother = false;
            foreach (var index in open.Where(index => !atWork.Contains(index)))
            {
                if (used >= slots || atWork.Count >= limit)
                {
                    break;
                }

                var resumed = await ResumeIterationAsync(
                    ctx, flow, EvaluateIteration(flow, loopKey, scoped, index, statuses), frontier: null, redelivered, startsSteps: !isMetByAnother).ConfigureAwait(false);
                admitted += resumed.Dispatched;
                skippedHere |= resumed.Skipped is not null;
                used += resumed.Dispatched > 0 ? 1 : 0;
                isMetByAnother |= resumed.IsSkippedByOthers;
                if (resumed.IsSkippedByOthers && touchedIterations?.Contains(index) == true)
                {
                    // The other worker may have ended the iteration that this one came from, and goes on from there as well unless it failed.
                    (repeated, slotMayBeGone, freedSlots) = (true, true, Math.Min(freedSlots, 1));
                }

                if (resumed.HasStepToStart)
                {
                    break;
                }

                if (resumed.Dispatched > 0 || resumed.TakenByAnotherWorker)
                {
                    atWork.Add(index);
                }
            }

            if (!skippedHere)
            {
                return new LoopAdvance(admitted, Settled: false, skipped, wrote, repeated, openRows);
            }

            wrote = true;
        }
    }

    /// <summary>
    /// Returns what a loop step that fanned out records as its output. When the loop fanned out before (a retry, or a worker
    /// that took over an expired lease), its iterations can predate this body, so the loop counts as mixed.
    /// </summary>
    /// <remarks>One output read per fan-out, none per iteration.</remarks>
    private async Task<IStepResult> KeepMixedLoopVersionAsync(Guid runId, string loopKey, IStepResult result)
    {
        var previous = await _outputsRepository.GetStepOutputAsync(runId, loopKey).ConfigureAwait(false);
        return LoopBarrier.TryReadIterationCount(previous, out _)
            && LoopBarrier.TryReadIterationCount(JsonSerializer.SerializeToElement(result.Result, WebJsonOptions), out var iterations)
            ? new StepResult { Key = loopKey, Status = result.Status, Result = LoopBarrier.FanOutOutput(iterations, LoopBodyVersion.Mixed) }
            : result;
    }

    /// <summary>Classifies the body steps of one iteration that have no row. O(|body| · fan-in), no store call.</summary>
    private FlowGraphEvaluation EvaluateIteration(
        IFlowDefinition flow, string loopKey, IScopedStep scoped, int index, IReadOnlyDictionary<string, StepStatus> statuses)
    {
        var keys = new List<string>(scoped.Steps.Count);
        LoopAdmission.AddIterationKeys(scoped, loopKey, index, keys);
        return _graphPlanner.EvaluateFrontier(flow, keys, statuses);
    }

    /// <summary>
    /// Does what is due in one iteration: records the steps that will not run as Skipped, then dispatches the ones that will.
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="flow">The flow being executed.</param>
    /// <param name="due">The iteration's steps without a row, classified.</param>
    /// <param name="frontier">Steps to leave alone because the same pass evaluates them, or <see langword="null"/>.</param>
    /// <param name="redelivered">See <see cref="TryRecordSkipAsync"/>.</param>
    /// <param name="startsSteps">Whether to dispatch the steps that will run. If not, they are only reported.</param>
    /// <returns>What was dispatched and skipped.</returns>
    /// <remarks>
    /// All skips come before the first dispatch. A dispatched step can be over before this method returns; its continuation
    /// must find every row this call writes, or it leaves the iteration to a worker that considers it handed over.
    /// </remarks>
    private async Task<ResumedIteration> ResumeIterationAsync(
        IExecutionContext ctx, IFlowDefinition flow, FlowGraphEvaluation due, HashSet<string>? frontier, bool redelivered, bool startsSteps = true)
    {
        List<string>? skipped = null;
        List<string>? refused = null;
        var takenByAnotherWorker = false;
        for (var i = 0; i < due.BlockedStepKeys.Count; i++)
        {
            var key = due.BlockedStepKeys[i];
            if (!IsOurs(key))
            {
                continue;
            }

            if (await TrySkipBlockedStepAsync(ctx, flow, due, i, redelivered).ConfigureAwait(false))
            {
                (skipped ??= []).Add(key);
            }
            else
            {
                (refused ??= []).Add(key);
            }
        }

        List<string>? runnable = null;
        foreach (var key in due.ReadyStepKeys.Where(IsOurs))
        {
            if (await _runStore.IsStepDispatchedAsync(ctx.RunId, key).ConfigureAwait(false))
            {
                takenByAnotherWorker = true;
                continue;
            }

            switch (await EvaluateWhenAsync(ctx, flow, key, redelivered).ConfigureAwait(false))
            {
                case WhenOutcome.Run:
                    (runnable ??= []).Add(key);
                    break;
                case WhenOutcome.Skipped:
                    (skipped ??= []).Add(key);
                    break;
                case WhenOutcome.TakenByAnotherWorker:
                    (refused ??= []).Add(key);
                    break;
            }
        }

        var isSkippedByOthers = false;
        if (refused is not null)
        {
            // Whoever recorded the skip may fail before it has gone on from it: see SkipBlockedStepsAsync. Otherwise it is about to
            // run the step, so the iteration is not idle.
            List<string> skippedByOthers = [];
            isSkippedByOthers = await AddSkippedByOthersAsync(ctx.RunId, refused, skippedByOthers).ConfigureAwait(false) > 0;
            takenByAnotherWorker |= skippedByOthers.Count < refused.Count;
            if (isSkippedByOthers)
            {
                (skipped ??= []).AddRange(skippedByOthers);
            }
        }

        var dispatched = 0;
        foreach (var key in startsSteps ? runnable ?? [] : [])
        {
            var metadata = flow.Manifest.Steps.FindStep(key)!;
            var step = new StepInstance(key, metadata.Type)
            {
                RunId = ctx.RunId,
                PrincipalId = ctx.PrincipalId,
                TriggerData = ctx.TriggerData,
                TriggerHeaders = ctx.TriggerHeaders,
                ScheduledTime = DateTimeOffset.UtcNow,
                Inputs = new Dictionary<string, object?>(metadata.Inputs)
            };

            if (await TryScheduleStepAsync(ctx, flow, step, delay: null).ConfigureAwait(false))
            {
                dispatched++;
                EngineLog.MissingLoopStepDispatched(_logger, key, ctx.RunId);
            }
            else
            {
                takenByAnotherWorker = true;
            }
        }

        return new ResumedIteration(dispatched, skipped, takenByAnotherWorker, isSkippedByOthers, HasStepToStart: !startsSteps && runnable is not null);

        bool IsOurs(string key) => frontier is null || !frontier.Contains(key);
    }

    /// <summary>What <see cref="AdvanceLoopAsync"/> did.</summary>
    /// <param name="Admitted">Steps enqueued.</param>
    /// <param name="Settled">Whether the loop is now terminal.</param>
    /// <param name="Skipped">Body steps recorded Skipped whose dependents the next pass still has to look at.</param>
    /// <param name="Wrote">Whether any row was written; <paramref name="Settled"/> counts separately.</param>
    /// <param name="Repeated">
    /// Whether another continuation may have followed from the same rows already: the loop was over before this call, or another worker
    /// had recorded one of the skips.
    /// </param>
    /// <param name="OpenRows">
    /// The rows this call read of the loop and of the iterations that a changed row belongs to, unless all of those were over.
    /// </param>
    private readonly record struct LoopAdvance(
        int Admitted, bool Settled, List<string>? Skipped = null, bool Wrote = false, bool Repeated = false,
        IReadOnlyDictionary<string, StepStatus>? OpenRows = null);

    /// <summary>
    /// A step of the loop ended, and the loop was over by then. Reported as settled, so that its dependents and the loop around it
    /// are looked at once more: whoever settled it may have failed right afterwards, and then an operator retried the step,
    /// whose new attempt is the only one left to go on from here.
    /// </summary>
    private static readonly LoopAdvance AlreadyOver = new(0, Settled: true, Repeated: true);

    /// <summary>Whether <paramref name="loopKey"/> has a terminal row in <paramref name="rows"/>.</summary>
    private static bool IsOver(IReadOnlyDictionary<string, StepStatus> rows, string loopKey)
        => rows.TryGetValue(loopKey, out var status) && !IsInFlight(status);

    /// <summary>What <see cref="ResumeIterationAsync"/> did.</summary>
    /// <param name="Dispatched">Steps this call enqueued.</param>
    /// <param name="Skipped">Due steps that are recorded Skipped now, or <see langword="null"/>.</param>
    /// <param name="TakenByAnotherWorker">Whether another worker had enqueued or claimed a due step first.</param>
    /// <param name="IsSkippedByOthers">Whether another worker had recorded one of the skips first.</param>
    /// <param name="HasStepToStart">Whether a step is due that this call was not to dispatch.</param>
    private readonly record struct ResumedIteration(int Dispatched, List<string>? Skipped, bool TakenByAnotherWorker, bool IsSkippedByOthers, bool HasStepToStart);
}
