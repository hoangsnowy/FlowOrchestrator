using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Core.Hosting.Internal;

/// <summary>
/// Worker that recovers a single in-flight flow run on host startup. Collaborator of
/// <see cref="FlowRunRecoveryHostedService"/>; the host iterates active runs and
/// delegates per-run work here.
/// </summary>
/// <remarks>
/// Pulled out of <see cref="FlowRunRecoveryHostedService"/> so the host stays a thin
/// orchestration loop while the per-run state machine (settle loop barriers, re-dispatch ready
/// steps, then zombie-detect and close) lives in one focused type.
/// </remarks>
internal sealed class RunRecoverer
{
    /// <summary>
    /// After this many sweeps, and more than the flow has steps, recovery gives a run up. Every sweep but one that is followed by another has written a status, so this is
    /// only against a store that says it has recorded a skip and has not. Workers of other hosts may finish steps meanwhile whose skips this pass finds first, so
    /// the number of steps alone is no limit.
    /// </summary>
    private const int MaxSweeps = 1_000;

    private readonly IFlowRunStore _runStore;
    private readonly IFlowRunRuntimeStore _runtimeStore;
    private readonly IFlowGraphPlanner _graphPlanner;
    private readonly IStepDispatcher _dispatcher;
    private readonly IOutputsRepository _outputsRepository;
    private readonly WhenSkipGate _whenGate;
    private readonly LifecycleAnnouncer _announcer;
    private readonly ILogger _logger;
    private readonly TimeSpan? _orphanedClaimTimeout;
    private readonly IFlowManifestPinStore? _pinStore;

    /// <summary>Step type recorded for a redelivered step whose key the manifest no longer contains.</summary>
    private const string UnknownStepType = "Unknown";

    /// <summary>Initialises the recoverer with the dependencies inherited from the host service.</summary>
    /// <param name="runStore">Run store (dispatch ledger, zombie close).</param>
    /// <param name="runtimeStore">Runtime store (statuses, orphaned claims).</param>
    /// <param name="graphPlanner">Planner that classifies ready steps.</param>
    /// <param name="dispatcher">Runtime adapter recovered steps are handed to.</param>
    /// <param name="outputsRepository">Outputs repository (trigger data, loop iteration counts).</param>
    /// <param name="whenGate">Gate that applies a ready step's <c>When</c> clauses before it is dispatched.</param>
    /// <param name="announcer">Told of the runs and loops that recovery ends.</param>
    /// <param name="logger">Logger of the host service.</param>
    /// <param name="orphanedClaimTimeout">
    /// Age past which a claim with no step status row is released before the run is evaluated;
    /// <see langword="null"/> or non-positive turns the release off.
    /// </param>
    /// <param name="pinStore">Knows which steps are parked; those are left to the park sweep.</param>
    public RunRecoverer(
        IFlowRunStore runStore,
        IFlowRunRuntimeStore runtimeStore,
        IFlowGraphPlanner graphPlanner,
        IStepDispatcher dispatcher,
        IOutputsRepository outputsRepository,
        WhenSkipGate whenGate,
        LifecycleAnnouncer announcer,
        ILogger logger,
        TimeSpan? orphanedClaimTimeout = null,
        IFlowManifestPinStore? pinStore = null)
    {
        _runStore = runStore;
        _runtimeStore = runtimeStore;
        _graphPlanner = graphPlanner;
        _dispatcher = dispatcher;
        _outputsRepository = outputsRepository;
        _whenGate = whenGate;
        _announcer = announcer;
        _logger = logger;
        _orphanedClaimTimeout = orphanedClaimTimeout is { } timeout && timeout > TimeSpan.Zero ? timeout : null;
        _pinStore = pinStore;
    }

    /// <summary>Waits between two tries; replaced in tests.</summary>
    internal Func<TimeSpan, Task> Pause { get; init; } = Task.Delay;

    /// <summary>Whether the last run could not get its payload although it was waited for. The next one is not waited for: a host with many runs would start late by two seconds for each.</summary>
    private bool _arePayloadsAway;

    /// <summary>
    /// Settles finished loop barriers and re-dispatches orphaned ready steps for one run; if nothing is left to
    /// dispatch and no step is in-flight, closes the run with the canonical terminal
    /// status from <see cref="RunTerminationClassifier.ComputeTerminalStatus"/>.
    /// </summary>
    /// <param name="run">The active run record being recovered.</param>
    /// <param name="flow">What <paramref name="run"/> is executed from: its own version when it is pinned.</param>
    /// <param name="ct">Cancellation token from the host's <c>StartAsync</c>.</param>
    public async Task RecoverRunAsync(FlowRunRecord run, IFlowDefinition flow, CancellationToken ct)
    {
        await ReleaseOrphanedClaimsAsync(run.Id).ConfigureAwait(false);

        var statuses = await _runtimeStore.GetStepStatusesAsync(run.Id).ConfigureAwait(false);
        var ledger = await _runStore.GetDispatchedStepKeysAsync(run.Id).ConfigureAwait(false);

        // The ledger snapshot plus every key this pass dispatches, so a later sweep of the loop below neither
        // re-records them nor mistakes them for never-dispatched work.
        var dispatched = new HashSet<string>(ledger, StringComparer.Ordinal);

        var ctx = await BuildContextAsync(run, flow).ConfigureAwait(false);
        var recovered = 0;
        var failedDispatches = 0;

        // Whether a row was written after the last step this pass dispatched. That step may already be over, and its own
        // continuation left the run open because of a claim without a row — one of the skips recorded below.
        var wroteSinceDispatch = false;
        FlowGraphEvaluation evaluation;

        // A non-durable runtime (the in-process channel) lost every queued and delayed step with the process
        // that held it, while the ledger rows survived in the store. Without this pass the sweep below reads
        // those rows as "already in the runtime queue" and skips the steps for good.
        if (statuses.Count + ledger.Count > 0 && _dispatcher.LosesQueuedStepsOnRestart)
        {
            var redelivery = await RedeliverLostQueuedStepsAsync(ctx, flow, run, statuses, ledger).ConfigureAwait(false);
            recovered += redelivery.Dispatched;
            failedDispatches += redelivery.Failed;
        }

        // The same fixed point the engine's continuation reaches: a When-skip or blocked-skip recorded in one
        // sweep can unblock (or block) dependents, settle a loop or free a loop slot, so sweep again until a
        // sweep writes no status: nobody else goes on from what this pass has written. Each sweep is O(steps in the run);
        // recovery runs once per active run at startup, never per step completion.
        var sweeps = 0;
        var hasLookedAgain = false;
        while (true)
        {
            var isSkipRefused = false;

            // Loop barriers first: the host can have died between the last iteration completing and
            // the continuation settling its loop step, which would leave the loop Running forever and
            // its downstream steps unreachable. Settling here makes them Ready for the pass below.
            var settledLoops = await LoopBarrier.SettleAsync(
                flow,
                run.Id,
                LoopBarrier.RunningLoopKeys(flow, statuses),
                statuses,
                _outputsRepository,
                _runStore).ConfigureAwait(false);

            if (settledLoops.Count > 0)
            {
                wroteSinceDispatch = true;
                HostingLog.RecoverySettledLoops(_logger, settledLoops.Count, run.Id, string.Join(", ", settledLoops));
                foreach (var loopKey in settledLoops)
                {
                    await _announcer.LoopCompletedAsync(run.Id, loopKey, StepStatus.Succeeded).ConfigureAwait(false);
                }

                statuses = await _runtimeStore.GetStepStatusesAsync(run.Id).ConfigureAwait(false);
            }

            evaluation = _graphPlanner.Evaluate(flow, statuses);

            // Per loop, the iterations holding a concurrency slot: shared by the admission and the ready steps below.
            var iterationsAtWork = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);

            // Throttled loops: the host can have died between an iteration settling and the
            // continuation admitting the next one. Nothing else recovers that — the loop step is
            // Running (so the zombie check below leaves the run alone) and the un-admitted iteration
            // has no status row (so it is never classified Ready). Re-running the admission gate here
            // is idempotent: it re-derives the same window from the ledger + status map. An admitted
            // entry step has no in-scope RunAfter, so — exactly as in the engine — no When clause applies.
            var admission = await AdmitLoopIterationsAsync(ctx, flow, run, statuses, dispatched, iterationsAtWork, ct).ConfigureAwait(false);
            recovered += admission.Dispatched;
            failedDispatches += admission.Failed;
            wroteSinceDispatch &= admission.Dispatched == 0;

            // Loops a deploy removed while the run was inside them. The engine closes such a loop when one of its
            // steps is delivered; this covers a run with none left to deliver, including one stranded by an
            // earlier version.
            var wroteStatus = await SkipRemovedLoopsAsync(flow, run.Id, statuses, dispatched).ConfigureAwait(false);
            wroteSinceDispatch |= wroteStatus;

            // Blocked steps — a prerequisite finished in a status the clause does not accept and the host
            // died before the continuation recorded the dependent skipped (or a When-skip in the previous
            // sweep blocked it). Recorded exactly as the continuation's blocked-step pass does.
            for (var i = 0; i < evaluation.BlockedStepKeys.Count; i++)
            {
                var blockedKey = evaluation.BlockedStepKeys[i];
                var blockedMetadata = flow.Manifest.Steps.FindStep(blockedKey);
                if (await _whenGate.TrySkipBlockedAsync(run.Id, blockedKey, blockedMetadata?.Type ?? "Unknown", evaluation.RuledOutBy[i]).ConfigureAwait(false))
                {
                    wroteStatus = wroteSinceDispatch = true;
                    HostingLog.RecoverySkippedBlockedStep(_logger, blockedKey, run.Id);
                }
                else
                {
                    isSkipRefused = true;
                }
            }

            // Ready steps — re-enqueue if no dispatch record (crash between persist and enqueue).
            foreach (var stepKey in evaluation.ReadyStepKeys)
            {
                if (dispatched.Contains(stepKey))
                {
                    continue;  // already in the runtime queue; the worker will pick it up
                }

                var metadata = flow.Manifest.Steps.FindStep(stepKey);
                if (metadata is null)
                {
                    continue;
                }

                // When is evaluated only at schedule time; RunStepAsync never re-checks it. Recovery is a
                // scheduling path, so it applies the clause here — otherwise a host that died between a
                // parent's completion and its continuation runs a child whose When is false on restart.
                var verdict = await _whenGate.SkipIfFalseAsync(ctx, flow, stepKey, metadata).ConfigureAwait(false);
                if (verdict == WhenVerdict.Skipped)
                {
                    wroteStatus = wroteSinceDispatch = true;
                    HostingLog.RecoverySkippedWhenFalse(_logger, stepKey, run.Id);
                }

                if (verdict != WhenVerdict.Runs)
                {
                    isSkipRefused |= verdict == WhenVerdict.SkippedElsewhere;
                    continue;
                }

                // A step a deploy added to a loop body is ready in every iteration that had finished without it, all
                // at once. The engine resumes one of them for each iteration that settles, so start only what the
                // loop's ConcurrencyLimit has room for. After the When clause, because a skipped step needs no slot.
                if (!TryTakeLoopSlot(flow, stepKey, statuses, dispatched, iterationsAtWork))
                {
                    continue;
                }

                var step = new StepInstance(stepKey, metadata.Type)
                {
                    RunId = run.Id,
                    ScheduledTime = DateTimeOffset.UtcNow,
                    Inputs = new Dictionary<string, object?>(metadata.Inputs)
                };

                switch (await TryDispatchIsolatedAsync(ctx, flow, step, ct).ConfigureAwait(false))
                {
                    case DispatchOutcome.Dispatched:
                        dispatched.Add(stepKey);
                        recovered++;
                        wroteSinceDispatch = false;
                        HostingLog.RecoveryRedispatchedReadyStep(_logger, stepKey, run.Id);
                        break;
                    case DispatchOutcome.Failed:
                        failedDispatches++;
                        break;
                }
            }

            if (!wroteStatus)
            {
                if (!isSkipRefused || hasLookedAgain)
                {
                    break;
                }

                // Another worker has the step. It may have recorded the skip since the statuses were read, and have died before it went on from it. Only one more
                // look: a claim that a dead worker left behind is refused every time, and hosts at work in a long loop record one skip after the other.
                hasLookedAgain = true;
            }

            if (++sweeps > MaxSweeps && PassLimit.IsReached(flow, sweeps))
            {
                // Not converged: the statuses in hand predate the last writes, so take no decision to close the run on them.
                HostingLog.RecoveryNothingOrphaned(_logger, run.Id);
                return;
            }

            statuses = await _runtimeStore.GetStepStatusesAsync(run.Id).ConfigureAwait(false);
        }

        // NOTE: WaitingStepKeys are deliberately NOT dispatched here. "Waiting" means at least one
        // RunAfter dependency is still non-terminal (a Running step, a parked poll, a loop whose
        // barrier has not settled) — running such a step would execute it out of order, which is
        // the very failure mode issue #169 reported. A step whose dependencies ARE satisfied is
        // classified Ready and is recovered by the pass above; a polling step keeps its own status
        // row, so it is never classified Waiting in the first place.

        if (failedDispatches > 0 || (recovered > 0 && !wroteSinceDispatch))
        {
            // A failed dispatch released its ledger row, so its step is still Ready: the run is not a zombie,
            // and the next recovery pass dispatches it again.
            return;
        }

        // Zombie detection: nothing left to dispatch AND nothing in-flight AND nothing
        // is waiting on a dependency. The run reached a terminal state but the engine's
        // continuation never closed it (e.g., the host crashed between persisting the
        // last step result and calling CompleteRunAsync, or an earlier deserialisation
        // failure prevented continuation). We close it here using the same termination
        // rules the engine uses inline.
        var anyInFlight = statuses.Values.Any(s => s is StepStatus.Running or StepStatus.Pending);
        if (anyInFlight
            || evaluation.ReadyStepKeys.Count > 0
            || evaluation.WaitingStepKeys.Count > 0
            || statuses.Count == 0)
        {
            HostingLog.RecoveryNothingOrphaned(_logger, run.Id);
            return;
        }

        // A blocked step still has no row here because the store refused to skip it: a worker has claimed it and is about to start it. It was sent before an
        // operator's retry changed what it should have followed. A claim without a ledger row is one that a dead worker left behind.
        foreach (var blockedKey in evaluation.BlockedStepKeys)
        {
            if (await _runStore.IsStepDispatchedAsync(run.Id, blockedKey).ConfigureAwait(false))
            {
                HostingLog.RecoveryNothingOrphaned(_logger, run.Id);
                return;
            }
        }

        var terminalStatus = RunTerminationClassifier.ComputeTerminalStatus(flow, statuses);
        try
        {
            // Only if it is still Running and its steps are the ones just read: the last step's own continuation can be
            // closing it at the same time, or an operator retrying a step. Any other queued or claimed step without a row does not
            // hold it open here: this manifest does not have it, and nothing tells whether a newer version still runs it.
            var completion = new RunCompletion(run.Id, terminalStatus) { DecidedOn = statuses, IgnoresUnstartedSteps = true };
            if (await _runStore.TryCompleteRunAsync(completion).ConfigureAwait(false))
            {
                HostingLog.RecoveryClosedZombieRun(_logger, run.Id, terminalStatus);
                await _announcer.RunCompletedAsync(run.Id, terminalStatus).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            HostingLog.RecoveryZombieCloseFailed(_logger, ex, run.Id);
        }
    }

    /// <summary>
    /// Sends the queued steps of a run again whose manifest version is not available. Nothing else can be decided about it: each of the steps is parked
    /// when it is delivered, and goes on once the version is back.
    /// </summary>
    /// <param name="run">The active run record being recovered.</param>
    /// <param name="registered">The registered flow, for the runtime to find the run's flow by.</param>
    /// <remarks>
    /// Only does something on a runtime whose queue does not survive a restart. Claims that a dead worker left behind stay: releasing one takes its ledger row along,
    /// and nobody here can send the step again. With its claim the sweep of expired leases finds it.
    /// </remarks>
    public async Task RedeliverWithoutManifestAsync(FlowRunRecord run, IFlowDefinition registered)
    {
        if (_dispatcher.LosesQueuedStepsOnRestart)
        {
            var statuses = await _runtimeStore.GetStepStatusesAsync(run.Id).ConfigureAwait(false);
            var ledger = await _runStore.GetDispatchedStepKeysAsync(run.Id).ConfigureAwait(false);
            await RedeliverLostQueuedStepsAsync(await BuildContextAsync(run, registered).ConfigureAwait(false), registered, run, statuses, ledger).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Releases the claims of the run that a worker left behind which died between winning a claim and writing the step's first status row (RFC 2.0 S1b).
    /// </summary>
    /// <param name="runId">The run.</param>
    /// <remarks>
    /// Such a claim makes every later attempt exit and keeps the run in flight for ever. Releasing it (with its ledger row) makes the step plain "ready,
    /// never dispatched", which the caller dispatches again. A blocked or When-skipped step orphaned the same way stays without a row; the zombie check
    /// then closes the run on the statuses it has.
    /// </remarks>
    private async Task ReleaseOrphanedClaimsAsync(Guid runId)
    {
        if (_orphanedClaimTimeout is not { } orphanAge)
        {
            return;
        }

        var released = await _runtimeStore.ReleaseOrphanedClaimsAsync(runId, orphanAge).ConfigureAwait(false);
        if (released.Count > 0)
        {
            HostingLog.RecoveryReleasedOrphanedClaims(_logger, released.Count, runId, string.Join(", ", released));
        }
    }

    /// <summary>
    /// Returns whether <paramref name="stepKey"/> may start now under the <see cref="LoopStepMetadata.ConcurrencyLimit"/>
    /// of the loop it belongs to: its iteration is already at work, or the loop has a free slot, which it then takes.
    /// </summary>
    /// <param name="flow">The flow being recovered.</param>
    /// <param name="stepKey">A ready step.</param>
    /// <param name="statuses">Status map read by the current sweep.</param>
    /// <param name="dispatched">Dispatch-ledger keys, including those this pass added.</param>
    /// <param name="iterationsAtWork">Per loop, the iterations holding a slot; filled on first use and updated here.</param>
    /// <returns><see langword="true"/> for a step outside any parked loop, and for one that fits the limit.</returns>
    /// <remarks>
    /// An iteration is at work when a step anywhere below it is Running or Pending, or is dispatched and has no row
    /// yet; in a loop that no deploy has changed also when it was interrupted (<see cref="AddInterruptedIterations"/>). A step held back is not lost: with every
    /// slot taken, an iteration is at work, and the continuation of its last step picks up the next one. O(steps in the run) once per loop, at startup only.
    /// </remarks>
    private static bool TryTakeLoopSlot(
        IFlowDefinition flow,
        string stepKey,
        IReadOnlyDictionary<string, StepStatus> statuses,
        HashSet<string> dispatched,
        Dictionary<string, HashSet<int>> iterationsAtWork)
    {
        if (!RuntimeStepKey.TryGetInnermostScope(stepKey, out var scope)
            || !statuses.TryGetValue(scope.ScopeKey, out var loopStatus)
            || loopStatus != StepStatus.Running
            || flow.Manifest.Steps.FindStep(scope.ScopeKey) is not LoopStepMetadata loop)
        {
            return true;
        }

        var atWork = IterationsAtWork(scope.ScopeKey, statuses, dispatched, iterationsAtWork);
        if (atWork.Contains(scope.Index))
        {
            return true;
        }

        if (atWork.Count >= LoopAdmission.ConcurrencyLimitOf(loop))
        {
            return false;
        }

        atWork.Add(scope.Index);
        return true;
    }

    private static HashSet<int> IterationsAtWork(
        string loopKey, IReadOnlyDictionary<string, StepStatus> statuses, HashSet<string> dispatched, Dictionary<string, HashSet<int>> iterationsAtWork)
    {
        if (!iterationsAtWork.TryGetValue(loopKey, out var atWork))
        {
            iterationsAtWork[loopKey] = atWork = LoopAdmission.IterationsAtWork(loopKey, statuses, dispatched);
        }

        return atWork;
    }

    /// <summary>
    /// Counts the iterations of an unchanged loop that had a slot when the process died, and are not over, as at work, also when none of their steps is under way:
    /// they keep the slot. Nobody else would go on with them, because a slot that becomes free goes to the iteration after the last one that has begun.
    /// </summary>
    /// <remarks>
    /// An iteration without a trace, before one that has begun, had been sent too; its claim was released just now with its ledger row. In a loop whose body a deploy
    /// has changed, an iteration that finished without a new step looks like an interrupted one; the engine looks through such a loop one by one.
    /// </remarks>
    private static void AddInterruptedIterations(
        IScopedStep scoped, string loopKey, int iterations, IReadOnlyDictionary<string, StepStatus> statuses, HashSet<int> atWork)
    {
        var last = iterations - 1;
        while (last >= 0 && !atWork.Contains(last) && !LoopAdmission.HasAnyRow(scoped, loopKey, last, statuses))
        {
            last--;
        }

        atWork.UnionWith(Enumerable.Range(0, last + 1).Where(index => !LoopAdmission.IsIterationSettled(scoped, loopKey, index, statuses)));
    }

    /// <summary>
    /// The entry steps that an iteration at work is missing, because the process that started it died between two of them. Not found otherwise: while none of the
    /// iteration's steps has a row, the graph evaluation does not know of it, and the admission takes it for started.
    /// </summary>
    private static IEnumerable<LoopAdmissionRequest> MissingEntrySteps(
        IScopedStep scoped, string loopKey, int iterations, HashSet<int> atWork, IReadOnlyDictionary<string, StepStatus> statuses, HashSet<string> dispatched)
        => from index in atWork.Where(index => index < iterations).Order()
           from entry in LoopAdmission.EntrySteps(scoped)
           let key = $"{loopKey}.{index}.{entry.Key}"
           where !statuses.ContainsKey(key) && !dispatched.Contains(key)
           select new LoopAdmissionRequest(index, key, entry.Value);

    /// <summary>Records every removed loop that nothing in flight can finish as <see cref="StepStatus.Skipped"/>.</summary>
    /// <param name="flow">The flow being recovered.</param>
    /// <param name="runId">The run being recovered.</param>
    /// <param name="statuses">Status map read by the current sweep.</param>
    /// <param name="dispatched">Dispatch-ledger keys, including those this pass added.</param>
    /// <returns><see langword="true"/> when a row was written, so the caller sweeps again.</returns>
    private async Task<bool> SkipRemovedLoopsAsync(
        IFlowDefinition flow, Guid runId, IReadOnlyDictionary<string, StepStatus> statuses, HashSet<string> dispatched)
    {
        var removed = await LoopBarrier.RemovedLoopKeysAsync(
            flow,
            runId,
            statuses,
            async () => [.. dispatched, .. await _runtimeStore.GetClaimedStepKeysAsync(runId).ConfigureAwait(false)],
            _outputsRepository).ConfigureAwait(false);

        var wrote = false;
        foreach (var loopKey in removed)
        {
            wrote |= await SkipRemovedLoopAsync(runId, loopKey).ConfigureAwait(false);
        }

        return wrote;
    }

    /// <summary>Records one removed loop as <see cref="StepStatus.Skipped"/> unless another writer finished it first.</summary>
    private async Task<bool> SkipRemovedLoopAsync(Guid runId, string loopKey)
    {
        var won = await _runStore.TryCompleteRunningStepAsync(
            runId, loopKey, StepStatus.Skipped.ToString(), null, LoopBarrier.RemovedLoopReason).ConfigureAwait(false);
        if (won)
        {
            EngineLog.RemovedLoopSkipped(_logger, loopKey, runId);
            await _announcer.LoopCompletedAsync(runId, loopKey, StepStatus.Skipped).ConfigureAwait(false);
        }

        return won;
    }

    /// <summary>
    /// Re-runs the <see cref="LoopAdmission"/> gate for every loop step still parked on its
    /// barrier, dispatching the entry steps of any iteration the gate has room for.
    /// </summary>
    /// <param name="ctx">Execution context rebuilt for the run.</param>
    /// <param name="flow">The flow definition matching the run.</param>
    /// <param name="run">The active run record being recovered.</param>
    /// <param name="statuses">Status map read after the barrier settle pass.</param>
    /// <param name="dispatched">Keys with a dispatch-ledger row for the run; extended with every key this pass dispatches.</param>
    /// <param name="iterationsAtWork">Per loop, the iterations holding a concurrency slot.</param>
    /// <param name="ct">Cancellation token from the host's <c>StartAsync</c>.</param>
    /// <returns>The number of loop-body entry steps this pass enqueued, and the number whose dispatch failed.</returns>
    private async Task<(int Dispatched, int Failed)> AdmitLoopIterationsAsync(
        IExecutionContext ctx,
        IFlowDefinition flow,
        FlowRunRecord run,
        IReadOnlyDictionary<string, StepStatus> statuses,
        HashSet<string> dispatched,
        Dictionary<string, HashSet<int>> iterationsAtWork,
        CancellationToken ct)
    {
        var admitted = 0;
        var failed = 0;

        foreach (var loopKey in LoopBarrier.RunningLoopKeys(flow, statuses))
        {
            var loopMetadata = flow.Manifest.Steps.FindStep(loopKey);
            if (loopMetadata is not IScopedStep scoped)
            {
                continue;
            }

            var output = await _outputsRepository.GetStepOutputAsync(run.Id, loopKey).ConfigureAwait(false);
            if (!LoopBarrier.TryReadIterationCount(output, out var iterations))
            {
                continue;
            }

            // Everything this pass dispatches in the loop belongs to this version's body. A replica of the version that
            // started the loop must know, or it takes an iteration started here for one with its own entry steps.
            var bodyVersion = LoopBarrier.ReadBodyVersion(output);
            if (string.Equals(bodyVersion, LoopBodyVersion.Of(scoped.Steps), StringComparison.Ordinal))
            {
                AddInterruptedIterations(scoped, loopKey, iterations, statuses, IterationsAtWork(loopKey, statuses, dispatched, iterationsAtWork));
            }
            else
            {
                await LoopBarrier.MarkMixedAsync(ctx, flow, loopKey, iterations, bodyVersion, _outputsRepository, _logger).ConfigureAwait(false);
            }

            var missing = MissingEntrySteps(scoped, loopKey, iterations, IterationsAtWork(loopKey, statuses, dispatched, iterationsAtWork), statuses, dispatched).ToList();
            var requests = missing.Concat(LoopAdmission.NextAdmissions(loopMetadata, loopKey, iterations, statuses, dispatched));
            foreach (var request in requests)
            {
                // The gate finds unstarted iterations by their entry steps, which a deploy may have changed: an iteration
                // it takes for unstarted can be at work already, or finished without the new entry step.
                if (!TryTakeLoopSlot(flow, request.RuntimeStepKey, statuses, dispatched, iterationsAtWork))
                {
                    continue;
                }

                var step = new StepInstance(request.RuntimeStepKey, request.Metadata.Type)
                {
                    RunId = run.Id,
                    ScheduledTime = DateTimeOffset.UtcNow,
                    Inputs = new Dictionary<string, object?>(request.Metadata.Inputs)
                };

                var outcome = await TryDispatchIsolatedAsync(ctx, flow, step, ct).ConfigureAwait(false);
                if (outcome == DispatchOutcome.Failed)
                {
                    failed++;
                    continue;
                }

                if (outcome != DispatchOutcome.Dispatched)
                {
                    continue;
                }

                dispatched.Add(request.RuntimeStepKey);
                admitted++;
                HostingLog.RecoveryAdmittedLoopIteration(_logger, loopKey, request.Index, run.Id, request.RuntimeStepKey);
            }
        }

        return (admitted, failed);
    }

    /// <summary>
    /// Re-enqueues every ledgered step that has not started — no status row, a <see cref="StepStatus.Pending"/>
    /// poll whose delayed re-attempt was lost, or a <see cref="StepStatus.Running"/> step that an operator retried —
    /// and that no worker currently claims. Only called for a runtime
    /// whose queued steps do not survive a restart (<see cref="IStepDispatcher.LosesQueuedStepsOnRestart"/>).
    /// </summary>
    /// <param name="ctx">Execution context rebuilt for the run.</param>
    /// <param name="flow">The flow definition matching the run.</param>
    /// <param name="run">The active run record being recovered.</param>
    /// <param name="statuses">Status map read at the start of recovery.</param>
    /// <param name="ledger">Keys holding a dispatch-ledger row.</param>
    /// <returns>The number of steps re-enqueued and the number whose re-enqueue threw.</returns>
    /// <remarks>
    /// The ledger row normally exists already; for a step with an open row and none, it is recorded first. Then the step goes straight to the runtime.
    /// "Dispatch many, execute once" still holds — if the step is delivered twice (another replica sharing
    /// the store still holds it in its own channel), the execution claim lets only one attempt run. A claimed
    /// step is left alone: its claimer is either still running it or orphaned, and orphaned claims are released
    /// by the pass above once they are old enough. <c>When</c> is not re-evaluated: a ledgered step passed its
    /// <c>When</c> gate when it was scheduled. A ledgered key missing from the manifest is redelivered as well, so
    /// the engine records it removed instead of the run waiting on it for ever. Cost: one claim point-lookup per
    /// ledgered or open, not-yet-terminal key — once per active run at startup.
    /// </remarks>
    private async Task<(int Dispatched, int Failed)> RedeliverLostQueuedStepsAsync(
        IExecutionContext ctx,
        IFlowDefinition flow,
        FlowRunRecord run,
        IReadOnlyDictionary<string, StepStatus> statuses,
        IReadOnlySet<string> ledger)
    {
        var redelivered = 0;
        var failed = 0;

        // A parked step is in the ledger as well. Its message is in the store and comes from the park sweep; a second one could start a second chain of polls.
        var hasParks = _pinStore is not null && (await _pinStore.GetRunPinAsync(run.Id).ConfigureAwait(false)).HasParks;

        // Also a step that is waiting, or whose start is recorded, and that has no ledger row and no owner: the process died after a call had failed, before the message
        // could be delivered again. Every step that is really at work is claimed.
        var unledgered = statuses.Where(pair => pair.Value is StepStatus.Pending or StepStatus.Running && !ledger.Contains(pair.Key)).Select(static pair => pair.Key);
        foreach (var stepKey in ledger.Concat(unledgered))
        {
            var hasRow = statuses.TryGetValue(stepKey, out var status);
            if (hasRow && status != StepStatus.Pending && status != StepStatus.Running)
            {
                continue;  // terminal
            }

            if (await _runtimeStore.IsStepClaimedAsync(run.Id, stepKey).ConfigureAwait(false)
                || (hasParks && await _pinStore!.GetParkIdAsync(run.Id, stepKey).ConfigureAwait(false) is not null))
            {
                continue;
            }

            // A ledgered key this host's manifest does not contain (the deploy that restarted the host removed
            // or renamed it) is redelivered too, not dropped: its ledger row with no status row would otherwise
            // read as in-flight work for ever and the run could never complete. The engine decides it — it is
            // recorded Skipped as removed, or handed back if another manifest version is still live.
            var metadata = flow.Manifest.Steps.FindStep(stepKey);
            var step = new StepInstance(stepKey, metadata?.Type ?? UnknownStepType)
            {
                RunId = run.Id,
                ScheduledTime = DateTimeOffset.UtcNow,
                Inputs = metadata is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(metadata.Inputs)
            };
            if (hasRow && status == StepStatus.Running)
            {
                // An operator retried it, and nobody had started it when the host went away.
                step.Inputs[FlowOrchestratorEngine.RetryInput] = true;
            }

            try
            {
                // A row that is there was recorded by the process before, under a token that ended with it.
                Guid? token = ledger.Contains(stepKey) ? null : Guid.NewGuid();
                if (token is { } own && !await _runStore.TryRecordDispatchAsync(run.Id, stepKey, own, CancellationToken.None).ConfigureAwait(false))
                {
                    continue; // a worker has just scheduled it
                }

                // CancellationToken.None: the ledger row is already durable (RFC 2.0 P-1(d)).
                ReservedInputs.Stamp(flow, step);
                var jobId = await _dispatcher.EnqueueStepAsync(ctx, flow, step, CancellationToken.None).ConfigureAwait(false);
                redelivered++;
                HostingLog.RecoveryRedeliveredLostStep(_logger, stepKey, run.Id);

                // Annotate the re-delivery: an unannotated row reads as a hand-off that never returned, and the
                // unsent-dispatch sweep would deliver the step yet again.
                await AnnotateBestEffortAsync(ctx.RunId, stepKey, token, jobId).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The ledger row stays, so the next startup (or the unsent-dispatch sweep) tries again.
                failed++;
                HostingLog.RecoveryRedeliveryFailed(_logger, ex, stepKey, run.Id);
            }
        }

        return (redelivered, failed);
    }

    /// <summary>
    /// <see cref="TryDispatchAsync"/> with per-step fault isolation: a dispatch that throws is logged and
    /// reported as <see cref="DispatchOutcome.Failed"/>, so the remaining ready steps of the run are still
    /// recovered instead of the whole run being abandoned until the next restart.
    /// </summary>
    /// <param name="ctx">Execution context rebuilt for the run.</param>
    /// <param name="flow">The flow definition matching the run.</param>
    /// <param name="step">The step to dispatch.</param>
    /// <param name="ct">Host token; honoured only before the ledger row is written.</param>
    /// <returns>What happened to the dispatch.</returns>
    private async Task<DispatchOutcome> TryDispatchIsolatedAsync(
        IExecutionContext ctx,
        IFlowDefinition flow,
        IStepInstance step,
        CancellationToken ct)
    {
        try
        {
            return await TryDispatchAsync(ctx, flow, step, delay: null, ct).ConfigureAwait(false)
                ? DispatchOutcome.Dispatched
                : DispatchOutcome.LostRace;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // TryDispatchAsync already released the ledger row, so the step stays Ready for the next pass.
            HostingLog.RecoveryDispatchFailed(_logger, ex, step.Key, ctx.RunId);
            return DispatchOutcome.Failed;
        }
    }

    /// <summary>
    /// Atomically records the dispatch and hands off to the runtime adapter.
    /// Returns <see langword="true"/> if this recovery instance won the dispatch race.
    /// </summary>
    private async Task<bool> TryDispatchAsync(
        IExecutionContext ctx,
        IFlowDefinition flow,
        IStepInstance step,
        TimeSpan? delay,
        CancellationToken ct)
    {
        // Idempotent guard — only one replica wins this INSERT.
        var token = Guid.NewGuid();
        if (!await _runStore.TryRecordDispatchAsync(ctx.RunId, step.Key, token, ct).ConfigureAwait(false))
        {
            return false;
        }

        // The ledger row is durable from here (RFC 2.0 P-1(d), review C10): the host's StartAsync token must
        // not reach the dispatch. A shutdown that cancelled it here would abort the hand-off after the row
        // was recorded. Cancellation is honoured above, before the row is written, and by the host loop
        // between runs.
        ReservedInputs.Stamp(flow, step);
        string? jobId;
        try
        {
            jobId = delay.HasValue
                ? await _dispatcher.ScheduleStepAsync(ctx, flow, step, delay.Value, CancellationToken.None).ConfigureAwait(false)
                : await _dispatcher.EnqueueStepAsync(ctx, flow, step, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Catch-all-and-rethrow: the ledger row recorded above claims "an attempt is queued" for an
            // attempt the runtime never received, and recovery skips ledgered keys — left in place it
            // strands the step for good. Release it (CancellationToken.None: also on shutdown
            // cancellation) so the next recovery pass can dispatch again; a duplicate delivery, if the
            // runtime did accept the message, is absorbed by the step claim. Mirrors the engine's
            // DispatchReservedStepAsync.
            try
            {
                await _runStore.ReleaseDispatchAsync(ctx.RunId, step.Key, token, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception releaseFailure) when (releaseFailure is not OperationCanceledException)
            {
                HostingLog.RecoveryDispatchReleaseFailed(_logger, releaseFailure, step.Key);
            }

            throw;
        }

        await AnnotateBestEffortAsync(ctx.RunId, step.Key, token, jobId).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Records the runtime job id — or <see cref="DispatchLedgerMarker.AcceptedWithoutJobId"/> when the runtime
    /// gave none — on the step's ledger row; a failure is logged, never thrown.
    /// </summary>
    private async Task AnnotateBestEffortAsync(Guid runId, string stepKey, Guid? token, string? jobId)
    {
        try
        {
            await (token is { } own
                ? _runStore.AnnotateDispatchAsync(runId, stepKey, own, DispatchLedgerMarker.For(jobId), CancellationToken.None)
                : _runStore.AnnotateDispatchAsync(runId, stepKey, DispatchLedgerMarker.For(jobId), CancellationToken.None)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            HostingLog.RecoveryDispatchAnnotateFailed(_logger, ex, stepKey);
        }
    }

    /// <summary>The context that the steps of a run are sent with.</summary>
    /// <remarks>
    /// Also completes a trigger that ended between the record of the run and its payload. The steps read the payload from the outputs, so it is saved there.
    /// When the storage does not answer within two seconds (which are waited once, not for each run), the recovery of the run fails: with an empty payload its steps would do the wrong thing, and a
    /// <c>When</c> clause that reads it would skip a step for good.
    /// </remarks>
    private async Task<IExecutionContext> BuildContextAsync(FlowRunRecord run, IFlowDefinition flow)
    {
        var ctx = new Execution.ExecutionContext { RunId = run.Id };
        for (var tries = 0; ; tries++)
        {
            try
            {
                ctx.TriggerData = await _outputsRepository.GetTriggerDataAsync(run.Id).ConfigureAwait(false);
                ctx.TriggerHeaders = await _outputsRepository.GetTriggerHeadersAsync(run.Id).ConfigureAwait(false);
                _arePayloadsAway = false;
                break;
            }
            catch (Exception ex) when (StorageOutage.IsTransient(ex) && !_arePayloadsAway)
            {
                if (tries == StorageRetry.Pauses.Length)
                {
                    _arePayloadsAway = true;
                    throw;
                }

                await Pause(StorageRetry.Pauses[tries]).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !StorageOutage.IsTransient(ex))
            {
                HostingLog.RecoveryTriggerDataUnavailable(_logger, ex, run.Id);
                return ctx;
            }
        }

        if (ctx.TriggerData is null && !string.IsNullOrWhiteSpace(run.TriggerDataJson))
        {
            JsonElement data;
            try
            {
                data = JsonSerializer.Deserialize<JsonElement>(run.TriggerDataJson);
            }
            catch (JsonException ex)
            {
                // A store of the host can keep it in a form of its own, encrypted for example. The run goes on as before without a payload.
                HostingLog.RecoveryTriggerDataUnavailable(_logger, ex, run.Id);
                return ctx;
            }

            if (data.ValueKind != JsonValueKind.Null)
            {
                var trigger = new Trigger(run.TriggerKey ?? string.Empty, string.Empty, data);
                await _outputsRepository.SaveTriggerDataAsync(new TriggerContext { RunId = run.Id, Flow = flow, Trigger = trigger, TriggerData = data }, flow, trigger).ConfigureAwait(false);
                ctx.TriggerData = data;
                HostingLog.RecoveryRestoredTriggerData(_logger, run.Id);
            }
        }

        return ctx;
    }

    /// <summary>Result of one recovery dispatch attempt.</summary>
    private enum DispatchOutcome
    {
        /// <summary>This pass recorded the ledger row and handed the step to the runtime.</summary>
        Dispatched,

        /// <summary>Another replica (or an earlier pass) already holds the ledger row.</summary>
        LostRace,

        /// <summary>The runtime threw; the ledger row was released and the step stays Ready.</summary>
        Failed,
    }
}
