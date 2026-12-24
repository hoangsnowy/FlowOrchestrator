using System.Collections.Frozen;
using System.Diagnostics;
using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Expressions;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.Core.Execution;

/// <summary>
/// DAG-continuation partial of <see cref="FlowOrchestratorEngine"/>: frontier evaluation with When-skip and
/// blocked-step propagation, loop admission and settling, and the run-completion gate whose terminal status
/// comes from <see cref="RunTerminationClassifier"/>.
/// </summary>
internal sealed partial class FlowOrchestratorEngine
{
    /// <summary>Key of the synthetic step the trigger path continues from when every entry step was When-skipped.</summary>
    internal const string RunLevelStepKey = "__run";

    private static readonly FlowGraphEvaluation EmptyEvaluation = new();

    /// <summary>
    /// Drives the run forward after <paramref name="step"/> reached a status: cascade-skips blocked
    /// steps, advances parked loops, evaluates <c>When</c> clauses, dispatches every ready step, and —
    /// when nothing is left to do — completes the run.
    /// </summary>
    /// <param name="ctx">Execution context of the step whose completion triggered this continuation.</param>
    /// <param name="flow">The flow being executed.</param>
    /// <param name="step">The step that just reached a status.</param>
    /// <param name="result">The step's result; its <see cref="IStepResult.DelayNextStep"/> delays the dependents.</param>
    /// <param name="changedStepKeys">
    /// The steps whose rows were written, when that is not <paramref name="step"/> itself — the trigger path
    /// passes the entry steps it When-skipped. <see langword="null"/> means <paramref name="step"/>.
    /// </param>
    /// <param name="redelivered">
    /// <see langword="true"/> to finish what an earlier continuation from <paramref name="step"/> may have left half done
    /// (<see cref="ContinueAfterRedeliveryAsync"/>): a skip that one claimed but did not record is recorded, and a loop slot it
    /// may have given away is not given away again.
    /// </param>
    /// <param name="holdsSlot">
    /// With <paramref name="redelivered"/>: <paramref name="step"/> ended in this call, so its iteration still holds its slot and
    /// frees it when it is over, whatever an earlier attempt of the step did.
    /// </param>
    /// <remarks>
    /// <para>
    /// <b>Frontier, not the run (#189 P0-1, RFC 2.0 §3.5).</b> A step's classification is a function of its own
    /// row and its dependencies' rows. When step <c>X</c> changes, only <c>D(X)</c> — the steps that list
    /// <c>X</c> in <c>RunAfter</c>, in <c>X</c>'s scope instance — can change classification. Each pass
    /// therefore reads the rows of <c>D(changed) ∪ deps(D(changed))</c> by key
    /// (<see cref="IFlowRunRuntimeStore.GetStepStatusesAsync(Guid, IReadOnlyCollection{string})"/>) and classifies
    /// only <c>D(changed)</c>. A pass that writes rows — a blocked or <c>When</c> skip, a loop settle — feeds
    /// those keys to the next pass, so a cascade is walked wave by wave instead of by re-reading the run.
    /// </para>
    /// <para>
    /// <b>Write skew.</b> Take a join <c>J</c> waiting on <c>A</c> and <c>C</c>, which complete on two workers.
    /// Each worker's frontier read is a separate statement issued after its own status write committed (the
    /// write is awaited in <c>RunStepAsync</c> before this method runs, and every skip or settle below is
    /// awaited before the next pass reads). Let A commit first: C's read starts after C's commit, which is
    /// after A's, so it sees both rows and finds <c>J</c> ready. In every interleaving the last committer
    /// observes all prior commits, and the dispatch ledger is insert-if-absent, so a double "ready" costs
    /// nothing and a double "waiting" cannot happen.
    /// </para>
    /// <para>
    /// <b>Completion gate.</b> Only a continuation that dispatched nothing reaches it. Its first check is
    /// <see cref="IFlowRunRuntimeStore.HasRunningOrPendingStepAsync"/>: an open row is work that runs a
    /// continuation of its own later — and a ForEach is <see cref="StepStatus.Running"/> on its barrier for its
    /// whole life — so the gate stands down without reading the run, exactly where the full-map gate used to
    /// find the same row and stand down. Only with no open row does it read the whole status map, claims and
    /// ledger, and run a full <see cref="IFlowGraphPlanner.Evaluate"/> on that one snapshot: nothing in flight,
    /// no claimed or dispatched key without a row, and no step ready or blocked. That last check is what keeps
    /// the run open when another worker wrote a terminal row but has not dispatched its successor yet — the
    /// gate then dispatches the successor itself (the ledger absorbs the duplicate) instead of closing.
    /// </para>
    /// <para>
    /// <b>Complexity per step completion.</b> O(Σ fan-out · fan-in) keys read per pass, plus O(1) store calls
    /// per ready, blocked or parked-loop step (see <see cref="AdvanceLoopAsync"/> for the loop's own cost), plus
    /// one indexed existence query at the gate. Nothing is proportional to the run's status rows except the
    /// closing read, which happens once a run has no open step left — at its end. Extra passes happen only when
    /// a pass wrote a row, bounded by the depth of the skip/settle cascade one completion triggers.
    /// </para>
    /// </remarks>
    private async Task RunGraphContinuationAsync(
        IExecutionContext ctx,
        IFlowDefinition flow,
        IStepInstance step,
        IStepResult result,
        IReadOnlyList<string>? changedStepKeys = null,
        bool redelivered = false,
        bool holdsSlot = false)
    {
        var runId = ctx.RunId;
        var slotHolder = holdsSlot && RuntimeStepKey.TryGetInnermostScope(step.Key, out var ownScope) ? ownScope.ScopeKey : null;

        // A synthetic run-level step with no list of what changed names no row to start from: fall back to one
        // full evaluation (at the trigger that covers only the entry rows).
        var isRunLevel = string.Equals(step.Key, RunLevelStepKey, StringComparison.Ordinal);
        var evaluateFully = isRunLevel && changedStepKeys is null;
        List<string> changed = changedStepKeys is not null ? [.. changedStepKeys] : evaluateFully ? [] : [step.Key];

        // The completed step itself may be a loop parked on its barrier: just fanned out, or re-run by a retry
        // after its iterations had all finished (RetryStepAsync clears the ledger of the retried key only, so
        // the children are suppressed as already dispatched and could never settle it again).
        var selfLoopKey = isRunLevel ? null : step.Key;
        FlowGraphEvaluation? carried = null;
        List<string>? next = null;

        string? termination = null;
        var terminationResolved = false;

        // Admitted iterations count as enqueued work: they hold a dispatch-ledger row but no status
        // row yet, so this continuation must not take a completion decision under them.
        var enqueued = 0;

        // Whether a row was written after the last step this continuation enqueued. That step may already be over: its
        // own continuation then found a claim or a dependency without a row and left the run open, so nobody would
        // close it if this one stood down too.
        var wroteSinceEnqueue = false;

        for (var pass = 1; ; pass++)
        {
            next = null;
            if (!terminationResolved)
            {
                // Before the loops: a run that is cancelled or timed out starts no further iteration.
                termination = await ResolveTerminationStatusAsync(runId).ConfigureAwait(false);
                terminationResolved = true;
            }

            // Loop advance first: a change in an iteration may have settled it, which frees a concurrency slot
            // or settles the loop. A settled loop is a change of its own, evaluated next pass.
            if (changed.Count > 0 || selfLoopKey is not null)
            {
                var advance = await AdvanceLoopsAsync(ctx, flow, changed, selfLoopKey, redelivered, slotHolder, startsMore: termination is null).ConfigureAwait(false);
                selfLoopKey = null;
                enqueued += advance.Admitted;
                if (advance.Repeated)
                {
                    redelivered = true;
                    slotHolder = null;
                }
                else if (slotHolder is not null && advance.Changed?.Contains(slotHolder) == true)
                {
                    // The step also ended the loop it is in, so the iteration around that loop goes on or ends in this call too.
                    slotHolder = RuntimeStepKey.TryGetInnermostScope(slotHolder, out var outerScope) ? outerScope.ScopeKey : null;
                }

                wroteSinceEnqueue = advance.Wrote || (wroteSinceEnqueue && advance.Admitted == 0);
                if (advance.Changed is { } written)
                {
                    (next ??= []).AddRange(written);
                }
            }

            FlowGraphEvaluation evaluation;
            if (carried is not null)
            {
                evaluation = carried;
                carried = null;
            }
            else
            {
                evaluation = await EvaluateChangesAsync(flow, runId, changed, evaluateFully).ConfigureAwait(false);
                evaluateFully = false;
            }

            if (evaluation.BlockedStepKeys.Count > 0)
            {
                wroteSinceEnqueue |= await SkipBlockedStepsAsync(ctx, flow, evaluation.BlockedStepKeys, next ??= [], redelivered).ConfigureAwait(false);
            }

            if (termination is null)
            {
                foreach (var readyStepKey in evaluation.ReadyStepKeys)
                {
                    var metadata = flow.Manifest.Steps.FindStep(readyStepKey);
                    if (metadata is null)
                    {
                        continue;
                    }

                    switch (await EvaluateWhenAsync(ctx, flow, readyStepKey, redelivered).ConfigureAwait(false))
                    {
                        case WhenOutcome.Skipped:
                            (next ??= []).Add(readyStepKey);
                            wroteSinceEnqueue = true;
                            continue;

                        // The worker holding the claim records the skip and continues from it. Dispatching the step here
                        // would queue a delivery that can only lose the claim and exit without a continuation.
                        case WhenOutcome.TakenByAnotherWorker:
                            continue;
                    }

                    var nextStep = new StepInstance(readyStepKey, metadata.Type)
                    {
                        RunId = runId,
                        PrincipalId = ctx.PrincipalId,
                        TriggerData = ctx.TriggerData,
                        TriggerHeaders = ctx.TriggerHeaders,
                        ScheduledTime = DateTimeOffset.UtcNow,
                        Inputs = new Dictionary<string, object?>(metadata.Inputs)
                    };

                    if (await TryScheduleStepAsync(ctx, flow, nextStep, result.DelayNextStep).ConfigureAwait(false))
                    {
                        enqueued++;
                        wroteSinceEnqueue = false;
                    }
                }
            }

            if (next is { Count: > 0 })
            {
                if (PassLimitReached(flow, pass))
                {
                    // Safety net against a cascade that does not converge. Leave the run open rather than
                    // close it under unfinished work; recovery re-evaluates the whole graph.
                    EngineLog.ContinuationPassLimitReached(_logger, runId, pass);
                    return;
                }

                // The rows this pass wrote can block dependents (cascade-skipped next pass), unblock others,
                // or complete a loop iteration: walk their frontier next.
                changed = next;
                continue;
            }

            if (enqueued > 0 && !wroteSinceEnqueue)
            {
                return;
            }

            changed = [];

            if (termination is not null && !isRunLevel)
            {
                // Cancelled or timed out while this step ran, so nothing after it is dispatched. A loop around it can then
                // never finish its iteration; close it as the termination gate at the top of RunStepAsync does.
                await AbandonEnclosingLoopsAsync(ctx, step, termination).ConfigureAwait(false);
            }

            // Completion gate. O(1): an indexed existence query on the open rows. The common completion of a
            // long run stops here — a parked ForEach alone is an open row.
            if (await _runtimeStore.HasRunningOrPendingStepAsync(runId).ConfigureAwait(false))
            {
                return;
            }

            // Nothing is open: the run is about to close, so every check below reads the same full snapshot —
            // the one place the continuation reads every row of the run.
            var statuses = await _runtimeStore.GetStepStatusesAsync(runId).ConfigureAwait(false);
            if (await HasInFlightWorkAsync(runId, statuses).ConfigureAwait(false))
            {
                return;
            }

            // A step the planner reports ready on this snapshot (dependencies terminal, no status row, and
            // no ledger row — the in-flight check just returned for a dispatched one) or blocked (owed its
            // cascade-skip row) is work nobody has done yet. Do it here rather than close the run: the
            // continuation that unlocked it may still be between its write and its dispatch, or may have died
            // there. Under a cancel/timeout verdict ready steps are never dispatched, so they do not hold the
            // run open.
            var gate = _graphPlanner.Evaluate(flow, statuses);
            if (gate.BlockedStepKeys.Count > 0 || (termination is null && gate.ReadyStepKeys.Count > 0))
            {
                if (PassLimitReached(flow, pass))
                {
                    EngineLog.ContinuationPassLimitReached(_logger, runId, pass);
                    return;
                }

                carried = gate;
                continue;
            }

            // Single source of truth — same classifier that FlowRunRecoveryHostedService uses.
            termination ??= RunTerminationClassifier.ComputeTerminalStatus(flow, statuses);

            await CompleteActiveRunAsync(runId, termination).ConfigureAwait(false);
            return;
        }
    }

    /// <summary>
    /// Continues the run from a step that has finished already, for a delivery of its message that lost the execution claim.
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="flow">The flow being executed.</param>
    /// <param name="step">The step whose message was delivered again.</param>
    /// <param name="isRecheck">Whether the message carries <see cref="RecheckInput"/>.</param>
    /// <param name="isRetry">Whether the message carries <see cref="RetryInput"/>.</param>
    /// <remarks>
    /// <para>
    /// A step's outcome is recorded before the run is continued from it. When the continuation then failed (the store or the
    /// runtime's queue was unavailable for a moment), the runtime delivered the message again, and that delivery found the
    /// step claimed and ended. Nothing else continues the run from there, so it stayed Running until a host restarted. This
    /// delivery now does the rest.
    /// </para>
    /// <para>
    /// It can run next to the first worker's continuation or repeat a finished one: every dispatch goes through the ledger
    /// and every skip through a claim. A run that is over is left alone, because a newer version of the flow may have steps
    /// that would be ready in it. A delay the step asked for (<see cref="IStepResult.DelayNextStep"/>) is not recorded
    /// anywhere and is lost.
    /// </para>
    /// <para>
    /// <b>Cost.</b> One keyed read when the step is running elsewhere, two reads when the run is over. Otherwise
    /// <see cref="CollectRowsWrittenFromAsync"/>, a continuation, and <see cref="CompleteFanOutAsync"/> for every loop around the
    /// step, which is O(iterations started): fine after a failure, but one kind of duplicate is part of normal operation. A
    /// <c>WaitForSignal</c> step leaves its timeout message behind when a signal wakes it with another one, so a loop whose
    /// iterations wait for signals gets one per iteration. The step's row names the message that executed it, and a re-check that
    /// is not that message ends here: the other one is delivered again itself when it failed. A runtime that supplies no message
    /// ids gets the full treatment.
    /// </para>
    /// </remarks>
    private async Task ContinueAfterRedeliveryAsync(IExecutionContext ctx, IFlowDefinition flow, IStepInstance step, bool isRecheck, bool isRetry)
    {
        var statuses = await _runtimeStore.GetStepStatusesAsync(ctx.RunId, [step.Key]).ConfigureAwait(false);
        if (!statuses.TryGetValue(step.Key, out var status))
        {
            return;
        }

        // A loop is Running from its fan-out until its last iteration, and no worker is busy with it in between. Its output,
        // written at the fan-out, tells it from a step that is being executed, also when a deploy removed it from the manifest.
        // Without the manifest the body version has to be there as well: a handler's own output may count iterations too.
        var isLoop = flow.Manifest.Steps.FindStep(step.Key) is IScopedStep;
        var isParkedLoop = false;
        if (status == StepStatus.Running)
        {
            var output = await _outputsRepository.GetStepOutputAsync(ctx.RunId, step.Key).ConfigureAwait(false);
            isParkedLoop = LoopBarrier.TryReadIterationCount(output, out _) && (isLoop || LoopBarrier.ReadBodyVersion(output) is not null);
        }

        var isInFlight = IsInFlight(status) && !isParkedLoop;
        if (isInFlight && !isRetry)
        {
            return;
        }

        if (await _runtimeStore.GetRunStatusAsync(ctx.RunId).ConfigureAwait(false) != StepStatus.Running.ToString())
        {
            return;
        }

        if (isInFlight)
        {
            // Another message won the step that an operator retried, and that one may not know that there is something to finish.
            await FinishEarlierAttemptAsync(ctx, flow, step, status).ConfigureAwait(false);
            return;
        }

        if (isRecheck && !isRetry && !await MayHaveExecutedAsync(ctx, step.Key).ConfigureAwait(false))
        {
            return;
        }

        EngineLog.ContinuedAfterRedelivery(_logger, step.Key, ctx.RunId);
        if (isParkedLoop && !isLoop)
        {
            // No loop in this manifest. A newer version may have made it one: then the message is for a replica that runs it.
            if (await TryHandBackStepUnknownToManifestAsync(ctx, flow, step, isRecheck, isRetry).ConfigureAwait(false))
            {
                return;
            }

            // A deploy removed it, and no step of it may be left whose end would close it.
            _ = await SkipRemovedLoopAsync(ctx.RunId, step.Key).ConfigureAwait(false);
            status = StepStatus.Skipped;
        }

        await CompleteFanOutsAsync(ctx, flow, step.Key, includeStep: true).ConfigureAwait(false);
        var changed = await CollectRowsWrittenFromAsync(flow, ctx.RunId, step.Key).ConfigureAwait(false);
        if (flow.Manifest.Steps.FindStep(step.Key) is null)
        {
            changed.AddRange(await SettleOpenLoopsAsync(ctx, flow).ConfigureAwait(false));
        }

        await RunGraphContinuationAsync(ctx, flow, step, new StepResult { Key = step.Key, Status = status }, changed, redelivered: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Finishes what the attempt before this one left half done, while the step itself is not over: iterations it was starting,
    /// and skips that followed from its failure.
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="flow">The flow being executed.</param>
    /// <param name="step">The step that runs or waits again.</param>
    /// <param name="status">Its status.</param>
    /// <remarks>
    /// The message that failed half way finds the step in flight again and ends, so without this the rest waits for the step, and
    /// a step that waits for a signal may wait for the rest. O(iterations started), once or twice per operator's retry. Only for
    /// messages with <see cref="RetryInput"/>: they are sent once the retry has reset the skips that followed from the failure.
    /// </remarks>
    private async Task FinishEarlierAttemptAsync(IExecutionContext ctx, IFlowDefinition flow, IStepInstance step, StepStatus status)
    {
        await CompleteFanOutsAsync(ctx, flow, step.Key, includeStep: false).ConfigureAwait(false);
        if (flow.Manifest.Steps.FindStep(step.Key) is IScopedStep)
        {
            // Its iterations belong to the attempt that is under way.
            return;
        }

        var written = await CollectRowsWrittenFromAsync(flow, ctx.RunId, step.Key).ConfigureAwait(false);
        written.Remove(step.Key);
        if (written.Count > 0)
        {
            await RunGraphContinuationAsync(ctx, flow, step, new StepResult { Key = step.Key, Status = status }, written, redelivered: true).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Looks at every open loop of the run as a whole: settles the finished ones, closes those a deploy removed, and starts
    /// iterations where there is room.
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="flow">The flow being executed.</param>
    /// <returns>The loops that are over now, to continue from.</returns>
    /// <remarks>
    /// For the repeated message of a step that a deploy removed. Nothing in this manifest depends on such a step, so its
    /// continuation evaluates the whole graph, and may have recorded skips anywhere before it failed. O(steps in the run).
    /// </remarks>
    private async Task<List<string>> SettleOpenLoopsAsync(IExecutionContext ctx, IFlowDefinition flow)
    {
        var over = new List<string>();
        var startsMore = await ResolveTerminationStatusAsync(ctx.RunId).ConfigureAwait(false) is null;
        var statuses = await _runtimeStore.GetStepStatusesAsync(ctx.RunId).ConfigureAwait(false);
        IReadOnlySet<string>? dispatched = null;
        foreach (var loopKey in statuses.Where(row => row.Value == StepStatus.Running).Select(row => row.Key))
        {
            if (flow.Manifest.Steps.FindStep(loopKey) is not IScopedStep)
            {
                // A loop that a deploy removed as well, told by its output from a step that is being executed. While one of its
                // steps is queued or runs, maybe on a replica that still has the loop, it is left to that step's end.
                var output = await _outputsRepository.GetStepOutputAsync(ctx.RunId, loopKey).ConfigureAwait(false);
                if (LoopBarrier.TryReadIterationCount(output, out _) && LoopBarrier.ReadBodyVersion(output) is not null
                    && LoopAdmission.IterationsAtWork(loopKey, statuses, dispatched ??= await _runStore.GetDispatchedStepKeysAsync(ctx.RunId).ConfigureAwait(false)).Count == 0)
                {
                    _ = await SkipRemovedLoopAsync(ctx.RunId, loopKey).ConfigureAwait(false);
                    over.Add(loopKey);
                }

                continue;
            }

            if (startsMore)
            {
                // The delivery before this one may have failed half way through starting an iteration of any of them.
                await CompleteFanOutAsync(ctx, flow, loopKey).ConfigureAwait(false);
            }

            var advance = await AdvanceLoopAsync(ctx, flow, loopKey, touchedIterations: null, changed: [], redelivered: true, slotMayBeGone: true, startsMore).ConfigureAwait(false);
            if (advance.Settled)
            {
                over.Add(loopKey);
            }

            over.AddRange(advance.Skipped ?? []);
        }

        return over;
    }

    /// <summary>
    /// Whether the message being handled can be the one that executed the step: its row names no other one. One point read.
    /// </summary>
    private async Task<bool> MayHaveExecutedAsync(IExecutionContext ctx, string stepKey)
        => ctx.JobId is null
            || (await _runStore.GetStepAsync(ctx.RunId, stepKey).ConfigureAwait(false))?.JobId is not { } executedBy
            || string.Equals(ctx.JobId, executedBy, StringComparison.Ordinal);

    /// <summary>
    /// Returns <paramref name="stepKey"/> and every step whose row a continuation from it may have written: the skips that
    /// follow from it, the loops it settled, and what follows from those.
    /// </summary>
    /// <param name="flow">The flow being executed.</param>
    /// <param name="runId">The run.</param>
    /// <param name="stepKey">The step that finished.</param>
    /// <returns>The keys to continue from; the step itself first.</returns>
    /// <remarks>
    /// The failed continuation may have stopped at any of them, and a step that has a row does not lead to its dependents
    /// again. Steps that were executed are not followed: their own message continues the run. Not a full evaluation of the
    /// graph instead: that finds steps of iterations that have not started, and would dispatch them past the loop's
    /// concurrency limit. One keyed read per level of the cascade.
    /// </remarks>
    private async Task<List<string>> CollectRowsWrittenFromAsync(IFlowDefinition flow, Guid runId, string stepKey)
    {
        var topology = FlowTopology.For(flow);
        List<string> written = [stepKey];
        var seen = new HashSet<string>(StringComparer.Ordinal) { stepKey };
        var enclosingLoops = new HashSet<string>(StringComparer.Ordinal);
        for (var from = 0; from < written.Count;)
        {
            var candidates = new HashSet<string>(StringComparer.Ordinal);
            for (; from < written.Count; from++)
            {
                _ = topology.TryAddDependents(flow.Manifest.Steps, written[from], candidates);
                if (RuntimeStepKey.TryGetInnermostScope(written[from], out var scope))
                {
                    // By its place in the key, not by the manifest: a deploy may have removed the loop since it was settled.
                    enclosingLoops.Add(scope.ScopeKey);
                    candidates.Add(scope.ScopeKey);
                }
            }

            candidates.ExceptWith(seen);
            if (candidates.Count == 0)
            {
                break;
            }

            seen.UnionWith(candidates);
            var statuses = await _runtimeStore.GetStepStatusesAsync(runId, candidates).ConfigureAwait(false);
            written.AddRange(statuses
                .Where(row => row.Value == StepStatus.Skipped
                    || (row.Value == StepStatus.Succeeded
                        && (enclosingLoops.Contains(row.Key) || flow.Manifest.Steps.FindStep(row.Key) is IScopedStep)))
                .Select(row => row.Key));
        }

        return written;
    }

    /// <summary>
    /// Runs <see cref="CompleteFanOutAsync"/> for <paramref name="stepKey"/> and every loop around it, unless the run is cancelled
    /// or timed out: then it starts nothing more.
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="flow">The flow being executed.</param>
    /// <param name="stepKey">A step of the loops, or a loop.</param>
    /// <param name="includeStep">Whether the step itself is one of them; not when it has just fanned out.</param>
    private async Task CompleteFanOutsAsync(IExecutionContext ctx, IFlowDefinition flow, string stepKey, bool includeStep)
    {
        var loops = new List<string>();
        if (includeStep && flow.Manifest.Steps.FindStep(stepKey) is IScopedStep)
        {
            loops.Add(stepKey);
        }

        for (var key = stepKey; RuntimeStepKey.TryGetInnermostScope(key, out var scope); key = scope.ScopeKey)
        {
            loops.Add(scope.ScopeKey);
        }

        if (loops.Count == 0 || await ResolveTerminationStatusAsync(ctx.RunId).ConfigureAwait(false) is not null)
        {
            return;
        }

        foreach (var loopKey in loops)
        {
            await CompleteFanOutAsync(ctx, flow, loopKey).ConfigureAwait(false);
        }
    }

    private static readonly IReadOnlyDictionary<string, StepStatus> NoStatuses = FrozenDictionary<string, StepStatus>.Empty;

    /// <summary>
    /// Dispatches the entry steps that a loop is missing because a worker that started iterations failed half way.
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="flow">The flow being executed.</param>
    /// <param name="loopKey">Runtime key of the loop step.</param>
    /// <remarks>
    /// <see cref="AdvanceLoopAsync"/> starts from the number of settled iterations and takes those before the window as started,
    /// which holds unless a dispatch failed: another worker may since have started later ones. O(iterations up to the end of the
    /// window), and only after a failure or an operator's retry. A loop that is mixed is left to
    /// <see cref="CatchUpLoopAsync"/>, which looks at every step anyway.
    /// </remarks>
    private async Task CompleteFanOutAsync(IExecutionContext ctx, IFlowDefinition flow, string loopKey)
    {
        if (flow.Manifest.Steps.FindStep(loopKey) is not IScopedStep { Steps.Count: > 0 } scoped)
        {
            return;
        }

        var output = await _outputsRepository.GetStepOutputAsync(ctx.RunId, loopKey).ConfigureAwait(false);
        if (!LoopBarrier.TryReadIterationCount(output, out var iterations)
            || !string.Equals(LoopBarrier.ReadBodyVersion(output), LoopBodyVersion.Of(scoped.Steps), StringComparison.Ordinal))
        {
            return;
        }

        var loop = await _runtimeStore.GetStepStatusesAsync(ctx.RunId, [loopKey]).ConfigureAwait(false);
        if (!loop.TryGetValue(loopKey, out var status) || status != StepStatus.Running)
        {
            return;
        }

        var settled = await CountSettledIterationsAsync(ctx.RunId, loopKey, iterations, scoped).ConfigureAwait(false);
        var window = (int)Math.Min(iterations, (long)settled + LoopAdmission.ConcurrencyLimitOf(scoped as StepMetadata));
        var entries = LoopAdmission.EntrySteps(scoped);
        while (window < iterations && await IsIterationStartedAsync(ctx.RunId, loopKey, window, entries, NoStatuses).ConfigureAwait(false))
        {
            // Begun under a higher limit that a deploy has lowered since.
            window++;
        }

        await AdmitWindowAsync(ctx, flow, loopKey, entries, iterations, settled: 0, limit: window).ConfigureAwait(false);
    }

    /// <summary>
    /// Classifies the dependents of <paramref name="changed"/> from a keyed read of their rows and their
    /// dependencies' rows, or the whole graph when <paramref name="evaluateFully"/> is set or a dependent
    /// cannot be enumerated by key.
    /// </summary>
    /// <param name="flow">The flow being executed.</param>
    /// <param name="runId">The run being continued.</param>
    /// <param name="changed">Steps whose rows were written since the previous evaluation.</param>
    /// <param name="evaluateFully">Evaluate the whole graph from the full status map.</param>
    /// <returns>The readiness of the dependents (or, in full mode, of every step without a row).</returns>
    /// <remarks>
    /// <b>Complexity per step completion:</b> O(Σ fan-out · fan-in) to build the key set from
    /// <see cref="FlowTopology"/>, one keyed read of that many rows, and the planner's frontier evaluation over
    /// the dependents — no term in the run's status rows. The full-map fallback is taken for the trigger path
    /// (entry rows only), and for a key that does not resolve to a step or that a nested step names by a
    /// literal dotted <c>RunAfter</c> key — a manifest shape whose dependents exist once per scope instance and
    /// so cannot be listed by key.
    /// </remarks>
    private async Task<FlowGraphEvaluation> EvaluateChangesAsync(IFlowDefinition flow, Guid runId, List<string> changed, bool evaluateFully)
    {
        if (!evaluateFully)
        {
            if (changed.Count == 0)
            {
                return EmptyEvaluation;
            }

            var topology = FlowTopology.For(flow);
            var dependents = new HashSet<string>(StringComparer.Ordinal);
            var enumerable = true;
            // foreach on purpose (CLAUDE.md hot-path rule): per step completion, TryAddDependents mutates the set;
            // an All() would hide that side effect and allocate a closure. CodeQL cs/linq/missed-all dismissed.
            foreach (var changedKey in changed)
            {
                if (!topology.TryAddDependents(flow.Manifest.Steps, changedKey, dependents))
                {
                    enumerable = false;
                    break;
                }
            }

            if (enumerable)
            {
                if (dependents.Count == 0)
                {
                    return EmptyEvaluation;
                }

                var readKeys = new HashSet<string>(dependents, StringComparer.Ordinal);
                foreach (var dependent in dependents)
                {
                    FlowGraphPlanner.AddRuntimeDependencyKeys(flow, dependent, readKeys);
                }

                var frontier = await _runtimeStore.GetStepStatusesAsync(runId, readKeys).ConfigureAwait(false);
                return _graphPlanner.EvaluateFrontier(flow, dependents, frontier);
            }
        }

        var statuses = await _runtimeStore.GetStepStatusesAsync(runId).ConfigureAwait(false);
        return _graphPlanner.Evaluate(flow, statuses);
    }

    /// <summary>
    /// Returns <see langword="true"/> once <paramref name="pass"/> exceeds the number of passes a
    /// converging continuation could need: one per step in the manifest, across every scope, plus slack.
    /// </summary>
    /// <param name="flow">The flow being executed.</param>
    /// <param name="pass">The 1-based number of the pass that just finished.</param>
    /// <remarks>
    /// Every extra pass is caused by a status row the previous one wrote, so a converging cascade needs
    /// at most one pass per dependency level. The deep count walks nested scopes and is only taken once
    /// the cheap top-level bound is exceeded, so the common completion never pays for it.
    /// </remarks>
    private static bool PassLimitReached(IFlowDefinition flow, int pass)
    {
        const int slack = 4;
        return pass > flow.Manifest.Steps.Count + slack && pass > CountStepsDeep(flow.Manifest.Steps) + slack;

        static int CountStepsDeep(StepCollection steps)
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

    /// <summary>
    /// Records a <see cref="StepStatus.Skipped"/> row with <see cref="StepSkipReasons.PrerequisitesUnmet"/>
    /// for every blocked step whose claim this worker wins.
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="flow">The flow being executed.</param>
    /// <param name="blockedStepKeys">Steps whose dependencies reached a terminal status they do not accept.</param>
    /// <param name="skipped">Receives the key of every step this call skipped, for the next pass's frontier.</param>
    /// <param name="redelivered">See <see cref="TryClaimForSkipAsync"/>.</param>
    /// <returns><see langword="true"/> when this call skipped a step.</returns>
    /// <remarks>O(1) store calls per blocked step: a claim, plus a skip write when the claim is won.</remarks>
    private async Task<bool> SkipBlockedStepsAsync(IExecutionContext ctx, IFlowDefinition flow, IReadOnlyList<string> blockedStepKeys, List<string> skipped, bool redelivered)
    {
        var any = false;
        foreach (var blockedStepKey in blockedStepKeys)
        {
            var recorded = await TrySkipBlockedStepAsync(ctx, flow, blockedStepKey, redelivered).ConfigureAwait(false);
            if (recorded)
            {
                skipped.Add(blockedStepKey);
                any = true;
            }
        }

        return any;
    }

    /// <summary>
    /// Records one blocked step Skipped with <see cref="StepSkipReasons.PrerequisitesUnmet"/>, unless another worker
    /// holds its claim.
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="flow">The flow being executed.</param>
    /// <param name="blockedStepKey">The step whose dependencies reached a terminal status it does not accept.</param>
    /// <param name="redelivered">See <see cref="TryClaimForSkipAsync"/>.</param>
    /// <param name="sendAgain">See <see cref="RecordClaimedSkipAsync"/>.</param>
    /// <returns><see langword="true"/> when this call recorded the skip.</returns>
    private async Task<bool> TrySkipBlockedStepAsync(IExecutionContext ctx, IFlowDefinition flow, string blockedStepKey, bool redelivered = false, bool sendAgain = true)
    {
        if (!await TryClaimForSkipAsync(ctx.RunId, blockedStepKey, redelivered).ConfigureAwait(false))
        {
            return false;
        }

        var metadata = flow.Manifest.Steps.FindStep(blockedStepKey);
        await RecordClaimedSkipAsync(ctx, flow, blockedStepKey, metadata?.Type ?? UnresolvedStepType, StepSkipReasons.PrerequisitesUnmet, traceJson: null, sendAgain).ConfigureAwait(false);

        if (_observabilityOptions.EnableOpenTelemetry)
        {
            _telemetry.StepSkippedCounter.Add(
                1,
                new KeyValuePair<string, object?>("flow_id", flow.Id.ToString()),
                // Template key, not the runtime key: bounded metric cardinality. O(key length) per call, no
                // allocation in steady state (MetricStepKey) — independent of the run's step count.
                new KeyValuePair<string, object?>("step_key", MetricStepKey.For(blockedStepKey)),
                new KeyValuePair<string, object?>("reason", "prerequisites_unmet"));
        }

        return true;
    }

    /// <summary>Claims a step that is about to be recorded Skipped.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="stepKey">The step to skip.</param>
    /// <param name="redelivered">Whether an earlier continuation may have claimed the step and then failed to record the skip.</param>
    /// <returns><see langword="true"/> when the caller must record the skip.</returns>
    /// <remarks>
    /// No worker executes a step that is to be skipped, so its claim belongs to one that is recording the skip, or failed while
    /// doing so. That claim never expires and is indistinguishable from work in flight: it kept the run open for ever. A
    /// repeated continuation therefore records the skip itself while the step has no row. Two workers doing so write the same
    /// row. A step that is in the dispatch ledger is left alone: the version of the flow that dispatched it did not skip it, and
    /// its worker may be about to record the start. O(1): one claim, and two point reads when a repeated continuation loses it.
    /// </remarks>
    private async Task<bool> TryClaimForSkipAsync(Guid runId, string stepKey, bool redelivered)
    {
        if (await _runtimeStore.TryClaimStepAsync(runId, stepKey).ConfigureAwait(false))
        {
            return true;
        }

        return redelivered
            && !await _runStore.IsStepDispatchedAsync(runId, stepKey).ConfigureAwait(false)
            && !(await _runtimeStore.GetStepStatusesAsync(runId, [stepKey]).ConfigureAwait(false)).ContainsKey(stepKey);
    }

    /// <summary>
    /// Records the skip of a step this call claimed. When that fails, the claim is released before the failure propagates, as
    /// after a failed start write: a claim without a row reads as work in flight. Not when the row is there and only the answer
    /// was lost: an operator's retry may have reset the step since, and the claim would then be another worker's.
    /// <para>
    /// A step that is in the dispatch ledger is sent again: a replica of another version has sent it, and its message ends when
    /// it finds the claim taken. The record stays, so that nobody takes the step for one that no version runs
    /// (<see cref="TryClaimForSkipAsync"/>). The message carries <see cref="IfDueInput"/>: with one version only, the step was
    /// sent before an operator's retry made it obsolete, and must not run now. O(1), and only after a failure.
    /// </para>
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="flow">The flow being executed.</param>
    /// <param name="stepKey">The claimed step.</param>
    /// <param name="stepType">Its handler type.</param>
    /// <param name="reason">Why it is skipped.</param>
    /// <param name="traceJson">The evaluated <c>When</c> clause, or <see langword="null"/>.</param>
    /// <param name="sendAgain">
    /// Whether to send the step again. Not when the message being handled is the step's own: the runtime delivers that one again,
    /// and another one each time would multiply them for as long as the store rejects the write.
    /// </param>
    private async Task RecordClaimedSkipAsync(IExecutionContext ctx, IFlowDefinition flow, string stepKey, string stepType, string reason, string? traceJson, bool sendAgain)
    {
        var runId = ctx.RunId;
        try
        {
            await (traceJson is null
                ? _runtimeStore.RecordSkippedStepAsync(runId, stepKey, stepType, reason)
                : _runtimeStore.RecordSkippedStepAsync(runId, stepKey, stepType, reason, traceJson)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Catch-all-and-rethrow: never swallowed.
            try
            {
                if (!await IsKnownToHaveRowAsync(runId, stepKey).ConfigureAwait(false))
                {
                    await _runtimeStore.ReleaseStepClaimAsync(runId, stepKey).ConfigureAwait(false);
                    if (sendAgain && await _runStore.IsStepDispatchedAsync(runId, stepKey).ConfigureAwait(false))
                    {
                        // A replica of 2.0.2 or earlier does not know the mark and runs the step with the inputs of the message.
                        var inputs = flow.Manifest.Steps.FindStep(stepKey) is { } metadata ? new Dictionary<string, object?>(metadata.Inputs) : [];
                        inputs[IfDueInput] = true;
                        var sentElsewhere = new StepInstance(stepKey, stepType)
                        {
                            RunId = runId,
                            PrincipalId = ctx.PrincipalId,
                            TriggerData = ctx.TriggerData,
                            TriggerHeaders = ctx.TriggerHeaders,
                            ScheduledTime = DateTimeOffset.UtcNow,
                            Inputs = inputs
                        };
                        await DispatchReservedStepAsync(ctx, flow, sentElsewhere, delay: null).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception releaseFailure) when (releaseFailure is not OperationCanceledException)
            {
                EngineLog.StepSkipTrackingFailed(_logger, releaseFailure, stepKey);
            }

            throw;
        }
    }

    /// <summary>
    /// Handles the message of a step that was sent again with <see cref="IfDueInput"/>: records the step Skipped when this
    /// manifest does not run it any more, and otherwise returns what to execute.
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="flow">The flow being executed.</param>
    /// <param name="step">The step of the message.</param>
    /// <returns>The step to execute, or <see langword="null"/> when nothing is left to do for the message.</returns>
    /// <remarks>
    /// <para>
    /// The step was sent once, by a replica that found it ready. Another one found it blocked, or its <c>When</c> clause false,
    /// and failed to record that. So either the two run different versions, or the step's prerequisites changed in between: an
    /// operator retried the failed step that an error branch follows, and it succeeded.
    /// </para>
    /// <para>
    /// A step whose prerequisites are still open here is executed, like any message from a replica of another version: with one
    /// version only, a step that was blocked does not get there. A step that is under way keeps the inputs of its message, which
    /// may be a poll scheduled by a replica that passes the mark on. O(fan-in of the step), and only after a failed write.
    /// </para>
    /// </remarks>
    private async Task<IStepInstance?> SkipUnlessDueAsync(IExecutionContext ctx, IFlowDefinition flow, IStepInstance step)
    {
        if (flow.Manifest.Steps.FindStep(step.Key) is not { } metadata)
        {
            // A deploy removed it; the executor records that.
            return step;
        }

        var keys = new HashSet<string>(StringComparer.Ordinal) { step.Key };
        FlowGraphPlanner.AddRuntimeDependencyKeys(flow, step.Key, keys);
        var rows = await _runtimeStore.GetStepStatusesAsync(ctx.RunId, keys).ConfigureAwait(false);
        if (rows.TryGetValue(step.Key, out var status))
        {
            if (IsInFlight(status))
            {
                return step;
            }

            // Not left to the execution claim: it was released, because the store did not say that the row is there.
            await ContinueAfterRedeliveryAsync(ctx, flow, step, isRecheck: false, isRetry: false).ConfigureAwait(false);
            return null;
        }

        if (await _runtimeStore.GetRunStatusAsync(ctx.RunId).ConfigureAwait(false) != StepStatus.Running.ToString())
        {
            // The run is over. This manifest may have steps that would become ready in it.
            return null;
        }

        var evaluation = _graphPlanner.EvaluateFrontier(flow, [step.Key], rows);
        var outcome = WhenOutcome.Run;
        if (evaluation.BlockedStepKeys.Count > 0)
        {
            outcome = await TrySkipBlockedStepAsync(ctx, flow, step.Key, redelivered: true, sendAgain: false).ConfigureAwait(false)
                ? WhenOutcome.Skipped
                : WhenOutcome.TakenByAnotherWorker;
        }
        else if (evaluation.ReadyStepKeys.Count > 0)
        {
            outcome = await EvaluateWhenAsync(ctx, flow, step.Key, redelivered: true, sendAgain: false).ConfigureAwait(false);
        }

        if (outcome == WhenOutcome.Run)
        {
            return WithManifestInputs(step, metadata);
        }

        if (outcome == WhenOutcome.Skipped)
        {
            // Its row was written in this call, so its iteration still holds its slot.
            await RunGraphContinuationAsync(
                ctx, flow, step, new StepResult { Key = step.Key, Status = StepStatus.Skipped }, redelivered: true, holdsSlot: true).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>
    /// Whether the store answers that a step has a row; <see langword="false"/> when it does not answer. Then the claim is released
    /// all the same: that it became another worker's in the meantime takes an operator's retry at this very moment.
    /// </summary>
    private async Task<bool> IsKnownToHaveRowAsync(Guid runId, string stepKey)
    {
        try
        {
            return (await _runtimeStore.GetStepStatusesAsync(runId, [stepKey]).ConfigureAwait(false)).ContainsKey(stepKey);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EngineLog.StepSkipTrackingFailed(_logger, ex, stepKey);
            return false;
        }
    }

    /// <summary>
    /// Advances the loops that the rows in <paramref name="changed"/> belong to — the innermost loop enclosing
    /// each key — plus <paramref name="selfLoopKey"/> when it is a loop step: admits the iterations a freed
    /// concurrency slot has room for, and settles a loop whose iterations have all finished.
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="flow">The flow being executed.</param>
    /// <param name="changed">Steps whose rows were written since the previous pass.</param>
    /// <param name="selfLoopKey">The completed step itself, considered when it is a scoped step; otherwise <see langword="null"/>.</param>
    /// <param name="redelivered">Whether an earlier continuation may have advanced the loops for the same rows already.</param>
    /// <param name="slotHolder">With <paramref name="redelivered"/>: the loop whose touched iteration still holds its slot all the same.</param>
    /// <param name="startsMore">Whether iterations may be started; not when the run is cancelled or timed out.</param>
    /// <returns>
    /// The number of steps enqueued, the steps whose dependents the next pass has to look at (the loops this call moved to a
    /// terminal status, and body steps it skipped), whether any row was written, and whether a loop was over before.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Only the innermost loop of a changed key can be advanced by it: an iteration of loop <c>L</c> settles
    /// only when one of its <i>direct</i> children changes, and a nested loop child counts once it settles
    /// itself — which is a change of the nested loop's key, handled next pass. The old candidate set — every
    /// Running scoped step in the run, read from the full status map — existed because a cascade-skip could
    /// finish a <i>sibling</i> loop's last iteration; that skip is now a changed key of its own, so its loop
    /// is the candidate.
    /// </para>
    /// <para>
    /// <b>Complexity per step completion:</b> O(changed keys) to group, then <see cref="AdvanceLoopAsync"/>
    /// per distinct loop — typically one.
    /// </para>
    /// </remarks>
    private async Task<(int Admitted, List<string>? Changed, bool Wrote, bool Repeated)> AdvanceLoopsAsync(
        IExecutionContext ctx,
        IFlowDefinition flow,
        List<string> changed,
        string? selfLoopKey,
        bool redelivered,
        string? slotHolder,
        bool startsMore)
    {
        // Loop key → the iterations of it that a changed key belongs to; null means "consider the loop as a
        // whole" (the completed step is the loop itself).
        Dictionary<string, HashSet<int>?>? loops = null;
        // foreach on purpose (CLAUDE.md hot-path rule): per step completion, no closure; CodeQL cs/linq/missed-where dismissed.
        foreach (var changedKey in changed)
        {
            if (RuntimeStepKey.TryGetInnermostScope(changedKey, out var scope))
            {
                loops ??= new Dictionary<string, HashSet<int>?>(StringComparer.Ordinal);
                if (!loops.TryGetValue(scope.ScopeKey, out var touched))
                {
                    loops[scope.ScopeKey] = touched = [];
                }

                touched?.Add(scope.Index);
            }
        }

        if (selfLoopKey is not null && flow.Manifest.Steps.FindStep(selfLoopKey) is IScopedStep)
        {
            (loops ??= new Dictionary<string, HashSet<int>?>(StringComparer.Ordinal))[selfLoopKey] = null;
        }

        if (loops is null)
        {
            return (0, null, false, false);
        }

        var admitted = 0;
        var wrote = false;
        var repeated = false;
        List<string>? written = null;
        foreach (var (loopKey, touched) in loops)
        {
            var slotMayBeGone = redelivered && !string.Equals(loopKey, slotHolder, StringComparison.Ordinal);
            var advance = await AdvanceLoopAsync(ctx, flow, loopKey, touched, changed, redelivered, slotMayBeGone, startsMore).ConfigureAwait(false);
            admitted += advance.Admitted;
            wrote |= advance.Wrote || advance.Settled;
            repeated |= advance.Repeated;
            if (advance.Settled)
            {
                (written ??= []).Add(loopKey);
            }

            if (advance.Skipped is { } skipped)
            {
                (written ??= []).AddRange(skipped);
            }
        }

        return (admitted, written, wrote, repeated);
    }

    /// <summary>
    /// Advances one loop parked on its barrier: settles it when every iteration finished, otherwise admits the
    /// iterations its <see cref="LoopStepMetadata.ConcurrencyLimit"/> now has room for.
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="flow">The flow being executed.</param>
    /// <param name="loopKey">Runtime key of the loop step.</param>
    /// <param name="touchedIterations">
    /// The iterations a changed row belongs to, or <see langword="null"/> when the loop step itself completed.
    /// </param>
    /// <param name="changed">The changed rows themselves.</param>
    /// <param name="redelivered">Whether an earlier continuation may have advanced the loop for the same rows already.</param>
    /// <param name="slotMayBeGone">Whether that one may have given away the slot of a touched iteration.</param>
    /// <param name="startsMore">Whether iterations may be started. If not, the loop is only settled when it is finished.</param>
    /// <returns>The entry steps enqueued, and whether the loop is now terminal (settled by this or another worker).</returns>
    /// <remarks>
    /// <para>
    /// <b>Derived state, no cursor.</b> Iteration <c>i</c> is <i>settled</i> when every direct child of
    /// <c>{loop}.{i}.</c> has a terminal row; it is <i>started</i> when an entry child has a row or a ledger
    /// row. Started iterations form a prefix <c>[0, A)</c> (admission only hands out the lowest unstarted
    /// indices), so with <c>S</c> settled iterations — all inside the prefix — the gate's target
    /// <c>min(n, A + limit − (A − S))</c> is <c>min(n, S + limit)</c>, and <c>A ≥ S</c>. Admission is
    /// therefore: read <c>S</c> (<see cref="IFlowRunRuntimeStore.CountSettledIterationsAsync"/>, one row), then
    /// dispatch the entries of every iteration in <c>[S, min(n, S + limit))</c> without an entry row; the
    /// already-started ones in that window are absorbed by the dispatch ledger. That is exactly the set the
    /// former full-map scan admitted, and the window is at most <c>limit</c> iterations wide.
    /// </para>
    /// <para>
    /// <b>Concurrency.</b> Two iterations that settle on two workers each read <c>S</c> after their own commit,
    /// so the later one counts both and admits both replacements; <c>S</c> only grows, so neither can admit
    /// past the limit. Two workers that both see <c>S = n</c> race the settle's compare-and-swap
    /// (<see cref="IFlowRunStore.TryCompleteRunningStepAsync"/>) and only the winner publishes the loop's
    /// <see cref="StepCompletedEvent"/>; both report the loop terminal so both evaluate its dependents, which
    /// the ledger deduplicates.
    /// </para>
    /// <para>
    /// <b>Complexity per step completion:</b> one output read and one keyed read of O(|body|) rows (the loop
    /// row, the touched iterations, the last iteration). It stops there unless a touched iteration just
    /// settled — a change that frees no slot can neither admit nor settle. A settle costs one
    /// <see cref="IFlowRunRuntimeStore.CountSettledIterationsAsync"/> — in the built-in stores a walk from the
    /// loop's low-water mark, O(limit · |body|) point reads in steady state (#302), with one exact O(n) range
    /// read when the loop is about to settle — and, before the last
    /// iteration has started, one keyed read of O(limit · |entries|) rows. An unbounded loop dispatched every
    /// iteration at fan-out, so it is counted only once its last iteration settled.
    /// </para>
    /// <para>
    /// <b>One body.</b> All of this holds while every iteration runs the body in this manifest. The loop's output records the
    /// body it started with; when a deploy changed it since, <see cref="CatchUpLoopAsync"/> takes over. The check reads the
    /// output this method reads anyway.
    /// </para>
    /// </remarks>
    private async Task<LoopAdvance> AdvanceLoopAsync(
        IExecutionContext ctx,
        IFlowDefinition flow,
        string loopKey,
        HashSet<int>? touchedIterations,
        List<string> changed,
        bool redelivered,
        bool slotMayBeGone,
        bool startsMore)
    {
        var metadata = flow.Manifest.Steps.FindStep(loopKey);
        if (metadata is not IScopedStep { Steps.Count: > 0 } scoped)
        {
            // A step of an iteration settled, yet the manifest has no such loop: a deploy removed, renamed or
            // replaced it while the run was inside. Nothing else can ever finish its row.
            // When it was closed before, by another step of it, what follows from it may still be missing: see AlreadyOver.
            return metadata is IScopedStep ? default
                : await SkipRemovedLoopAsync(ctx.RunId, loopKey).ConfigureAwait(false) ? new LoopAdvance(0, Settled: true)
                : AlreadyOver;
        }

        var runId = ctx.RunId;
        var output = await _outputsRepository.GetStepOutputAsync(runId, loopKey).ConfigureAwait(false);
        if (!LoopBarrier.TryReadIterationCount(output, out var iterations))
        {
            return default;
        }

        var bodyVersion = LoopBarrier.ReadBodyVersion(output);
        if (!string.Equals(bodyVersion, LoopBodyVersion.Of(scoped.Steps), StringComparison.Ordinal))
        {
            return !startsMore ? default : await CatchUpLoopAsync(ctx, flow, loopKey, scoped, iterations, bodyVersion, touchedIterations, changed, redelivered, slotMayBeGone).ConfigureAwait(false);
        }

        var last = iterations - 1;
        var keys = new List<string> { loopKey };
        if (touchedIterations is not null)
        {
            // foreach on purpose (CLAUDE.md hot-path rule): per step completion, no closure; CodeQL cs/linq/missed-where dismissed.
            foreach (var index in touchedIterations)
            {
                if (index < iterations && index != last)
                {
                    LoopAdmission.AddIterationKeys(scoped, loopKey, index, keys);
                }
            }
        }

        if (iterations > 0)
        {
            LoopAdmission.AddIterationKeys(scoped, loopKey, last, keys);
        }

        var statuses = await _runtimeStore.GetStepStatusesAsync(runId, keys).ConfigureAwait(false);
        if (!statuses.TryGetValue(loopKey, out var loopStatus) || loopStatus != StepStatus.Running)
        {
            return touchedIterations is not null && IsOver(statuses, loopKey) ? AlreadyOver : default;
        }

        if (touchedIterations is not null && !AnyIterationSettled(scoped, loopKey, touchedIterations, iterations, statuses))
        {
            return default;
        }

        var limit = LoopAdmission.ConcurrencyLimitOf(scoped as StepMetadata);
        var lastSettled = iterations == 0 || LoopAdmission.IsIterationSettled(scoped, loopKey, last, statuses);
        int settledCount;
        if (lastSettled)
        {
            settledCount = await CountSettledIterationsAsync(runId, loopKey, iterations, scoped).ConfigureAwait(false);
            if (settledCount >= iterations)
            {
                return new LoopAdvance(0, await SettleLoopAsync(runId, loopKey, iterations).ConfigureAwait(false));
            }

            // Every iteration has started (the last one settled, so the prefix is complete): nothing to admit.
            return default;
        }

        if (limit == LoopAdmission.Unbounded || !startsMore)
        {
            // The fan-out dispatched every iteration, and the loop cannot settle before its last one does.
            return default;
        }

        var entries = LoopAdmission.EntrySteps(scoped);
        if (await IsIterationStartedAsync(runId, loopKey, last, entries, statuses).ConfigureAwait(false))
        {
            // The whole prefix has started: no iteration is left to admit.
            return default;
        }

        settledCount = await CountSettledIterationsAsync(runId, loopKey, iterations, scoped).ConfigureAwait(false);
        var admitted = await AdmitWindowAsync(ctx, flow, loopKey, entries, iterations, settledCount, limit).ConfigureAwait(false);
        return new LoopAdvance(admitted, Settled: false);

        static bool AnyIterationSettled(
            IScopedStep scoped, string loopKey, HashSet<int> touched, int iterations, IReadOnlyDictionary<string, StepStatus> statuses)
        {
            foreach (var index in touched)
            {
                if (index < iterations && LoopAdmission.IsIterationSettled(scoped, loopKey, index, statuses))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Dispatches an entry step of a loop iteration with its template inputs; see <see cref="AdmitWindowAsync"/>.</summary>
    /// <returns><see langword="true"/> when this call won the dispatch.</returns>
    private Task<bool> TryScheduleEntryAsync(IExecutionContext ctx, IFlowDefinition flow, string key, StepMetadata metadata)
        => TryScheduleStepAsync(
            ctx,
            flow,
            new StepInstance(key, metadata.Type)
            {
                RunId = ctx.RunId,
                PrincipalId = ctx.PrincipalId,
                TriggerData = ctx.TriggerData,
                TriggerHeaders = ctx.TriggerHeaders,
                ScheduledTime = DateTimeOffset.UtcNow,
                Inputs = new Dictionary<string, object?>(metadata.Inputs)
            },
            delay: null);

    /// <summary>Reads the number of settled iterations of <paramref name="loopKey"/> from the store. One row.</summary>
    private Task<int> CountSettledIterationsAsync(Guid runId, string loopKey, int iterations, IScopedStep scoped)
        => _runtimeStore.CountSettledIterationsAsync(runId, loopKey, iterations, scoped.Steps.Keys);

    /// <summary>
    /// Returns whether iteration <paramref name="index"/> has started: an entry child has a status row in
    /// <paramref name="statuses"/>, or — asked only when none has — a dispatch-ledger row.
    /// </summary>
    /// <remarks>O(|entries|): status lookups first, then at most one ledger point lookup per entry child.</remarks>
    private async Task<bool> IsIterationStartedAsync(
        Guid runId,
        string loopKey,
        int index,
        IReadOnlyList<KeyValuePair<string, StepMetadata>> entries,
        IReadOnlyDictionary<string, StepStatus> statuses)
    {
        var prefix = $"{loopKey}.{index}.";
        for (var i = 0; i < entries.Count; i++)
        {
            if (statuses.ContainsKey(prefix + entries[i].Key))
            {
                return true;
            }
        }

        for (var i = 0; i < entries.Count; i++)
        {
            if (await _runStore.IsStepDispatchedAsync(runId, prefix + entries[i].Key).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Dispatches the entry steps without a status row of every iteration in
    /// <c>[settled, min(iterations, settled + limit))</c>, and returns how many dispatches this call won.
    /// </summary>
    /// <remarks>
    /// Each entry step on its own: an iteration can have one of them and miss another when the worker that was starting it
    /// failed between the two.
    /// One keyed read of at most <c>limit · |entries|</c> rows, then one ledger insert per entry step of each
    /// iteration without a row — which absorbs the iterations already dispatched but not yet started, and a
    /// concurrent admission of the same iteration on another worker. Template inputs only:
    /// <c>DefaultStepExecutor</c> re-derives <c>__loopItem</c> / <c>__loopIndex</c> from the runtime key via
    /// <c>LoopScopeInputs</c>, which is also what every other late-dispatch path (signal resume, retry,
    /// recovery) relies on.
    /// </remarks>
    private async Task<int> AdmitWindowAsync(
        IExecutionContext ctx,
        IFlowDefinition flow,
        string loopKey,
        IReadOnlyList<KeyValuePair<string, StepMetadata>> entries,
        int iterations,
        int settled,
        int limit)
    {
        var end = (int)Math.Min(iterations, (long)settled + limit);
        if (end <= settled || entries.Count == 0)
        {
            return 0;
        }

        var keys = new List<string>((end - settled) * entries.Count);
        for (var index = settled; index < end; index++)
        {
            var prefix = $"{loopKey}.{index}.";
            foreach (var entry in entries)
            {
                keys.Add(prefix + entry.Key);
            }
        }

        var statuses = await _runtimeStore.GetStepStatusesAsync(ctx.RunId, keys).ConfigureAwait(false);
        var admitted = 0;
        for (var index = settled; index < end; index++)
        {
            var offset = (index - settled) * entries.Count;
            for (var i = 0; i < entries.Count; i++)
            {
                if (statuses.ContainsKey(keys[offset + i]))
                {
                    continue;
                }

                if (await TryScheduleEntryAsync(ctx, flow, keys[offset + i], entries[i].Value).ConfigureAwait(false))
                {
                    admitted++;
                    EngineLog.LoopIterationAdmitted(_logger, loopKey, index, keys[offset + i]);
                }
            }
        }

        return admitted;
    }

    /// <summary>
    /// Moves a loop whose iterations all settled from <see cref="StepStatus.Running"/> to
    /// <see cref="StepStatus.Succeeded"/> and, when this call won that compare-and-swap, publishes its
    /// deferred <see cref="StepCompletedEvent"/>.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> either way: a lost swap means another writer already moved the row out of
    /// Running (a concurrent settle, or a run-control abandon), and every such writer writes a terminal status.
    /// </returns>
    /// <remarks>
    /// A loop step is the only step whose completion is decided outside its own handler, so its
    /// <c>step.completed</c> event is published here, at the point the loop is actually finished. O(1): one
    /// conditional write.
    /// </remarks>
    private async Task<bool> SettleLoopAsync(Guid runId, string loopKey, int iterations)
    {
        var won = await _runStore.TryCompleteRunningStepAsync(
            runId,
            loopKey,
            StepStatus.Succeeded.ToString(),
            JsonSerializer.Serialize(new { iterations }, LoopOutputJsonOptions),
            null).ConfigureAwait(false);

        if (won)
        {
            await PublishEventSafelyAsync(new StepCompletedEvent
            {
                RunId = runId,
                StepKey = loopKey,
                Status = StepStatus.Succeeded.ToString()
            }, CancellationToken.None).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Records a loop that the manifest no longer contains as <see cref="StepStatus.Skipped"/>, like any other step
    /// a deploy removed, and publishes its <see cref="StepCompletedEvent"/>.
    /// </summary>
    /// <param name="runId">The run that was inside the loop when it was removed.</param>
    /// <param name="loopKey">Runtime key of the removed loop.</param>
    /// <returns><see langword="true"/> when this call moved the row out of <see cref="StepStatus.Running"/>.</returns>
    /// <remarks>
    /// <para>
    /// Without it the loop's row stays Running for ever: the barrier only settles loops the manifest declares, and an
    /// open row makes the completion gate, cancellation, the timeout sweep and recovery all leave the run alone.
    /// </para>
    /// <para>
    /// It does not wait for the loop's other iterations. Each one still queued is recorded Skipped on its own
    /// delivery, and its dispatch-ledger row holds the run open until then. Only a worker holding the registered
    /// manifest gets here: a stale one hands an unknown step back before it is claimed. O(1): one conditional write, and
    /// only for a step whose loop is gone.
    /// </para>
    /// </remarks>
    private async Task<bool> SkipRemovedLoopAsync(Guid runId, string loopKey)
    {
        var won = await _runStore.TryCompleteRunningStepAsync(
            runId,
            loopKey,
            StepStatus.Skipped.ToString(),
            null,
            LoopBarrier.RemovedLoopReason).ConfigureAwait(false);

        if (won)
        {
            EngineLog.RemovedLoopSkipped(_logger, loopKey, runId);
            await PublishEventSafelyAsync(new StepCompletedEvent
            {
                RunId = runId,
                StepKey = loopKey,
                Status = StepStatus.Skipped.ToString()
            }, CancellationToken.None).ConfigureAwait(false);
        }

        return won;
    }

    private static readonly JsonSerializerOptions LoopOutputJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Evaluates the <c>When</c> clauses on <paramref name="stepKey"/>'s metadata. If any
    /// clause returns <see langword="false"/>, marks the step <see cref="StepStatus.Skipped"/>
    /// and persists the evaluation trace for dashboard display.
    /// </summary>
    /// <returns>Whether the step may be dispatched, was skipped here, or is being skipped by another worker.</returns>
    private async Task<WhenOutcome> EvaluateWhenAsync(IExecutionContext ctx, IFlowDefinition flow, string stepKey, bool redelivered = false, bool sendAgain = true)
    {
        var metadata = flow.Manifest.Steps.FindStep(stepKey);
        if (metadata is null || metadata.RunAfter.Count == 0)
        {
            return WhenOutcome.Run;
        }

        var hasAnyWhen = metadata.RunAfter.Values.Any(v => !string.IsNullOrWhiteSpace(v.When));
        if (!hasAnyWhen)
        {
            return WhenOutcome.Run;
        }

        using var whenActivity = _observabilityOptions.EnableOpenTelemetry
            ? _telemetry.ActivitySource.StartActivity("flow.step.when", ActivityKind.Internal)
            : null;
        whenActivity?.SetTag("flow.id", flow.Id.ToString());
        whenActivity?.SetTag("run.id", ctx.RunId.ToString());
        whenActivity?.SetTag("step.key", stepKey);

        WhenEvaluationTrace? trace;
        try
        {
            trace = await _whenEvaluator.EvaluateAsync(ctx, flow, metadata, stepKey).ConfigureAwait(false);
        }
        catch (FlowExpressionException ex)
        {
            EngineLog.WhenEvaluationFailed(_logger, ex, stepKey);
            // Surface to the parent flow.step activity (if any) so APMs see a failure event.
            Activity.Current?.RecordError(ex);
            // A malformed expression is an authoring error. Skip with a synthetic trace
            // so the dashboard surfaces the problem to the user.
            trace = new WhenEvaluationTrace
            {
                Expression = ex.Expression,
                Resolved = ex.Message,
                Result = false
            };
        }

        if (trace is null)
        {
            return WhenOutcome.Run;
        }

        if (!await TryClaimForSkipAsync(ctx.RunId, stepKey, redelivered).ConfigureAwait(false))
        {
            return WhenOutcome.TakenByAnotherWorker;
        }

        var traceJson = JsonSerializer.Serialize(trace, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var reason = $"When clause '{trace.Expression}' evaluated to false ({trace.Resolved}).";
        await RecordClaimedSkipAsync(ctx, flow, stepKey, metadata.Type, reason, traceJson, sendAgain).ConfigureAwait(false);

        whenActivity?.SetTag("flow.when.expression", trace.Expression);
        whenActivity?.SetTag("flow.when.resolved", trace.Resolved);
        whenActivity?.SetTag("flow.when.result", false);
        if (_observabilityOptions.EnableOpenTelemetry)
        {
            _telemetry.StepSkippedCounter.Add(
                1,
                new KeyValuePair<string, object?>("flow_id", flow.Id.ToString()),
                // Template key, not the runtime key: bounded metric cardinality. O(key length) per call, no
                // allocation in steady state (MetricStepKey) — independent of the run's step count.
                new KeyValuePair<string, object?>("step_key", MetricStepKey.For(stepKey)),
                new KeyValuePair<string, object?>("reason", "when_false"));
        }

        return WhenOutcome.Skipped;
    }

    /// <summary>Outcome of <see cref="EvaluateWhenAsync"/>.</summary>
    private enum WhenOutcome
    {
        /// <summary>No <c>When</c> clause, or all of them are true: the step may be dispatched.</summary>
        Run,

        /// <summary>A clause is false, and this call recorded the step Skipped.</summary>
        Skipped,

        /// <summary>A clause is false, but another worker holds the step's claim.</summary>
        TakenByAnotherWorker,
    }
}
