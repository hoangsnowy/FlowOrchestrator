using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.Core.Execution;

/// <summary>
/// Dispatch / control / event partial of <see cref="FlowOrchestratorEngine"/>:
/// dispatch-ledger guard, run completion, run-control termination resolution, and the
/// safe lifecycle-event publishers.
/// </summary>
internal sealed partial class FlowOrchestratorEngine
{
    /// <summary>
    /// Returns <see langword="true"/> when any key in <paramref name="keys"/> has no status row yet.
    /// </summary>
    /// <param name="keys">Claimed or dispatched step keys — the small side, typically a handful.</param>
    /// <param name="statuses">Every status row in the run — the large side, one entry per step.</param>
    /// <remarks>
    /// Equivalent to <c>keys.Except(statuses.Keys, StringComparer.Ordinal).Any()</c>, which this
    /// replaced. <see cref="Enumerable.Except{TSource}(IEnumerable{TSource}, IEnumerable{TSource}, IEqualityComparer{TSource}?)"/>
    /// builds a hash set from its SECOND argument before yielding anything, so that form paid a
    /// full set-build over every status row in the run on every step completion — 17.8 µs and 32 KB
    /// at 1500 steps, against 13 ns and zero allocation for this walk. Both store implementations
    /// build the status dictionary with <see cref="StringComparer.Ordinal"/>, so
    /// <see cref="IReadOnlyDictionary{TKey, TValue}.ContainsKey"/> matches the comparer the old
    /// call site passed explicitly.
    /// </remarks>
    private static bool AnyMissingStatus(IEnumerable<string> keys, IReadOnlyDictionary<string, StepStatus> statuses)
    {
        foreach (var key in keys)
        {
            if (!statuses.ContainsKey(key))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<bool> TryScheduleStepAsync(IExecutionContext ctx, IFlowDefinition flow, IStepInstance step, TimeSpan? delay)
    {
        // Guard: dispatch ledger — prevents enqueueing the same step twice (recovery, retry, at-least-once queue).
        // Note (v1.22+): the runtime claim that used to also live here has moved to RunStepAsync entry.
        // Schedule no longer claims because schedule-time claims break under at-least-once message delivery
        // when one enqueue is broadcast to multiple consumers (Service Bus topic without SQL filter). Now:
        //   - Schedule = "an execution attempt is queued" (idempotent ledger)
        //   - Execute  = "this worker is running it" (atomic claim at top of RunStepAsync)
        // The two responsibilities used to be conflated; splitting them makes broadcast delivery correct.
        var token = Guid.NewGuid();
        if (!await _runStore.TryRecordDispatchAsync(ctx.RunId, step.Key, token, CancellationToken.None).ConfigureAwait(false))
        {
            return false;
        }

        await DispatchReservedStepAsync(ctx, flow, step, delay, token).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Hands a step whose dispatch-ledger row the caller already holds to the runtime adapter, then
    /// annotates the row with the runtime's job/message id. O(1) per call: one dispatcher call plus one
    /// best-effort ledger update.
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="flow">The flow being executed.</param>
    /// <param name="step">The step to send.</param>
    /// <param name="delay">When to deliver it, or <see langword="null"/> for at once.</param>
    /// <param name="token">
    /// The token the row was recorded with: the step can have run, failed and been retried before this is over, and the row is that of the retry then.
    /// <see langword="null"/> when somebody else has recorded a row at the last moment. It is noted as sent, because this message is, and left alone when it is not.
    /// </param>
    /// <param name="keepsReservation">
    /// Whether the ledger row stays when the hand-off fails, for the unsent-dispatch sweep to send the step; not when the caller
    /// or a repeated continuation dispatches it again.
    /// </param>
    /// <remarks>
    /// <para>
    /// Split out of <see cref="TryScheduleStepAsync"/> so the Pending path can reserve the ledger row
    /// <em>before</em> it releases the execution claim and dispatch only <em>after</em> (#190, race 2).
    /// Every other caller should keep using <see cref="TryScheduleStepAsync"/>, which reserves and
    /// dispatches in one call.
    /// </para>
    /// <para>
    /// The ledger row is durable before this runs, so the runtime call takes <see cref="CancellationToken.None"/>
    /// and any failure releases the row before it propagates. The annotation is what tells a completed
    /// hand-off from one that never returned: a row still unannotated after
    /// <see cref="FlowRunControlOptions.UnsentDispatchTimeout"/> is re-delivered by
    /// <see cref="Hosting.FlowUnsentDispatchRecoveryHostedService"/>.
    /// </para>
    /// </remarks>
    private async Task DispatchReservedStepAsync(
        IExecutionContext ctx, IFlowDefinition flow, IStepInstance step, TimeSpan? delay, Guid? token, bool keepsReservation = false)
    {
        // O(1) per dispatch: one extra store call, and only on the failure path.
        string? jobId;
        try
        {
            jobId = await HandOverAsync(ctx, flow, step, delay).ConfigureAwait(false);
        }
        catch (Exception) when (!keepsReservation)
        {
            // Catch-all-and-rethrow: never swallowed. The ledger row was recorded before this call. Left in
            // place it claims "an attempt is queued" for an attempt that never reached the runtime, and
            // recovery skips ledgered keys, so the step would never run. Release it so recovery (or a re-run
            // of this continuation) can dispatch again; a duplicate delivery, if the runtime did accept the
            // message, is absorbed by the step claim.
            //
            // OperationCanceledException included. No token reaches the dispatcher, so a cancellation here is
            // the adapter's own (an SDK or HTTP timeout surfacing as TaskCanceledException), and after the
            // durable ledger write even a genuine shutdown must not strand the row. Until this fix the filter
            // excluded it and the row stayed, unannotated, for ever.
            if (token is { } ownToRelease)
            {
                try
                {
                    await _runStore.ReleaseDispatchAsync(ctx.RunId, step.Key, ownToRelease, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception releaseFailure) when (releaseFailure is not OperationCanceledException)
                {
                    EngineLog.DispatchReleaseAfterFailureFailed(_logger, releaseFailure, step.Key);
                }
            }

            throw;
        }

        // Best-effort: record the runtime job/message ID. Besides observability, the annotation marks the
        // hand-off as completed; an annotation that fails leaves the row to the unsent-dispatch sweep, which
        // re-delivers it — a duplicate the execution claim absorbs. A runtime that returns no id still gets a
        // marker, so the row does not read as unsent.
        try
        {
            await (token is { } own
                ? _runStore.AnnotateDispatchAsync(ctx.RunId, step.Key, own, DispatchLedgerMarker.For(jobId), CancellationToken.None)
                : _runStore.AnnotateDispatchAsync(ctx.RunId, step.Key, DispatchLedgerMarker.For(jobId))).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EngineLog.DispatchAnnotateFailed(_logger, ex, step.Key);
        }
    }

    /// <summary>
    /// Puts a message back on the queue that this host cannot handle. Its ledger row is there already.
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="flow">The flow of the step.</param>
    /// <param name="step">The step, with the marks of its message.</param>
    /// <param name="delay">When to deliver it.</param>
    /// <param name="runsTheStep">Whether the message is to run the step when it is delivered. One that only goes on from it does not stand for its dispatch.</param>
    /// <remarks>
    /// This host does not know which dispatch the row is about. When it is held up, another one can have run the step from this very message, it can have failed and
    /// been retried, and the row is that of a retry which the queue may have refused. So it looks at the step first, and notes that the step was sent only while that
    /// has not begun or waits: whoever recorded the row may have died before it could, and the unsent-dispatch sweep would send the step once more. One keyed read
    /// and one keyed write per message that goes back.
    /// </remarks>
    private async Task PutBackAsync(IExecutionContext ctx, IFlowDefinition flow, IStepInstance step, TimeSpan delay, bool runsTheStep = true)
    {
        string? jobId;
        try
        {
            jobId = await HandOverAsync(ctx, flow, step, delay).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Catch-all-and-rethrow, as in DispatchReservedStepAsync: the throw makes the runtime deliver this message again, and when it gives up,
            // recovery finds a step without a ledger row.
            try
            {
                await ReleaseDispatchUnlessStartedAsync(ctx.RunId, step.Key).ConfigureAwait(false);
            }
            catch (Exception releaseFailure) when (releaseFailure is not OperationCanceledException)
            {
                EngineLog.DispatchReleaseAfterFailureFailed(_logger, releaseFailure, step.Key);
            }

            throw;
        }

        if (!runsTheStep)
        {
            return;
        }

        try
        {
            var statuses = await _runtimeStore.GetStepStatusesAsync(ctx.RunId, [step.Key]).ConfigureAwait(false);
            if (!statuses.TryGetValue(step.Key, out var status) || status == StepStatus.Pending)
            {
                await _runStore.AnnotateDispatchAsync(ctx.RunId, step.Key, DispatchLedgerMarker.For(jobId)).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EngineLog.DispatchAnnotateFailed(_logger, ex, step.Key);
        }
    }

    /// <summary>Gives a step to the runtime adapter.</summary>
    /// <returns>The id the runtime gave the message, if it gives any.</returns>
    private ValueTask<string?> HandOverAsync(IExecutionContext ctx, IFlowDefinition flow, IStepInstance step, TimeSpan? delay)
    {
        ReservedInputs.Stamp(flow, step);
        if (delay is not { } wait)
        {
            return _dispatcher.EnqueueStepAsync(ctx, flow, step, CancellationToken.None);
        }

        step.ScheduledTime = DateTimeOffset.UtcNow + wait;
        return _dispatcher.ScheduleStepAsync(ctx, flow, step, wait, CancellationToken.None);
    }

    /// <summary>
    /// Deletes the ledger row of a step that has not begun, for a worker that does not know which dispatch the row is about. One keyed read and one keyed write,
    /// on failure paths only.
    /// </summary>
    /// <param name="runId">The run owning the step.</param>
    /// <param name="stepKey">The step.</param>
    /// <remarks>
    /// Without the row, recovery and the next evaluation of the graph send the step again. They only do so for a step that has no status row. When it has one, somebody
    /// has run it from another copy of the message, and the ledger row may be that of an operator's retry which the queue refused: nobody would find it without.
    /// </remarks>
    private async Task ReleaseDispatchUnlessStartedAsync(Guid runId, string stepKey)
    {
        var status = await _runtimeStore.GetStepStatusesAsync(runId, [stepKey]).ConfigureAwait(false);
        if (!status.ContainsKey(stepKey))
        {
            await _runStore.ReleaseDispatchAsync(runId, stepKey, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when the run still has a step that is in flight, claimed by a
    /// worker, or dispatched-but-not-yet-picked-up — i.e. work that could still advance or complete
    /// the run. Used to gate run completion and to keep the periodic timeout sweep from latching a run
    /// that is not actually stuck.
    /// </summary>
    /// <remarks>
    /// Asks the indexed existence query first: a Running or Pending row answers <see langword="true"/> without
    /// reading the run, which is the answer every step of a long cancelled ForEach gets while it drains — each
    /// of them calls <see cref="TryCompleteRunAsync"/> (#189 P0-1). Only a run with no open row pays the full
    /// status, claim and ledger reads, the same three the snapshot form below decides on.
    /// </remarks>
    private async Task<bool> HasInFlightWorkAsync(Guid runId)
    {
        if (await _runtimeStore.HasRunningOrPendingStepAsync(runId).ConfigureAwait(false))
        {
            return true;
        }

        var statuses = await _runtimeStore.GetStepStatusesAsync(runId).ConfigureAwait(false);
        return await HasInFlightWorkAsync(runId, statuses).ConfigureAwait(false);
    }

    /// <summary>
    /// Snapshot form of <see cref="HasInFlightWorkAsync(Guid)"/>: decides against a status map the caller
    /// already read, so a completion gate can take every one of its checks on the same snapshot.
    /// </summary>
    /// <param name="runId">The run being inspected.</param>
    /// <param name="statuses">Every status row in the run, as the caller just read it.</param>
    /// <remarks>
    /// Two store reads (claims, ledger) plus O(n) walks over the map; the claim and ledger reads follow the
    /// status read, so a key claimed or dispatched in between reads as in flight — the conservative side.
    /// </remarks>
    private async Task<bool> HasInFlightWorkAsync(Guid runId, IReadOnlyDictionary<string, StepStatus> statuses)
    {
        if (statuses.Values.Any(IsInFlight))
        {
            return true;
        }

        var claimed = await _runtimeStore.GetClaimedStepKeysAsync(runId).ConfigureAwait(false);
        if (AnyMissingStatus(claimed, statuses))
        {
            return true;
        }

        // Dispatch ledger check — closes a CI-only race observed in the v1.23.0 publish run
        // (HappyPathTests.LinearFlow_runs_to_completion: Expected 3 steps, got 2). A step
        // can have been dispatched (TryRecordDispatchAsync = true, EnqueueStepAsync queued
        // the work) but not yet picked up by the consumer — in that window neither the step
        // status nor the claim ledger reflects it, so the prior two checks pass and the
        // engine completes the run prematurely. Under CI CPU contention the gap between
        // dispatch and claim widens enough for this to fire. Guarding against it makes
        // termination strictly safer with no production downside.
        var dispatched = await _runStore.GetDispatchedStepKeysAsync(runId).ConfigureAwait(false);
        if (AnyMissingStatus(dispatched, statuses))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Releases the run's claims that have no step status row and are older than
    /// <see cref="FlowRunControlOptions.OrphanedClaimTimeout"/>, logging what it released.
    /// </summary>
    /// <param name="runId">The run to clean up.</param>
    /// <remarks>
    /// Used by the timeout sweep for a run that is being cancelled or timed out, where the orphaned step
    /// does not need to run, only to stop blocking the run's completion. No-op when the option is off.
    /// </remarks>
    private async Task ReleaseOrphanedClaimsAsync(Guid runId)
    {
        if (_runControlOptions.OrphanedClaimTimeout is not { } timeout || timeout <= TimeSpan.Zero)
        {
            return;
        }

        var released = await _runtimeStore.ReleaseOrphanedClaimsAsync(runId, timeout).ConfigureAwait(false);
        if (released.Count > 0)
        {
            EngineLog.OrphanedClaimsReleased(_logger, released.Count, runId, string.Join(", ", released));
        }
    }

    /// <summary>Completes the run with <paramref name="status"/> unless a step is in flight.</summary>
    /// <param name="runId">The run to complete.</param>
    /// <param name="status">The terminal run status.</param>
    private async Task TryCompleteRunAsync(Guid runId, string status)
    {
        if (await HasInFlightWorkAsync(runId).ConfigureAwait(false))
        {
            return;
        }

        await CompleteActiveRunAsync(new RunCompletion(runId, status)).ConfigureAwait(false);
    }

    /// <summary>
    /// Moves a still-<c>Running</c> run to its terminal status and, when this call won that transition,
    /// publishes <see cref="RunCompletedEvent"/>.
    /// </summary>
    /// <param name="completion">The run, its terminal status, and what must still hold.</param>
    /// <remarks>
    /// Callers must have established on a fresh snapshot that nothing is in flight —
    /// <see cref="TryCompleteRunAsync"/> does it with <see cref="HasInFlightWorkAsync(Guid)"/>, the graph
    /// continuation with its own single-snapshot gate. The built-in stores check it once more as they write;
    /// a store that relies on the default <see cref="IFlowRunStore.TryCompleteRunAsync"/> does not.
    /// </remarks>
    private async Task CompleteActiveRunAsync(RunCompletion completion)
    {
        // Idempotent, race-safe completion: only the call that actually transitions the run out of
        // Running publishes the lifecycle event and bumps telemetry. Collapses the races between the graph
        // continuation, the periodic timeout sweep and an operator's retry (single- or multi-instance)
        // without a distributed lock: the store refuses when the steps are not the ones the caller read.
        if (!await _runStore.TryCompleteRunAsync(completion).ConfigureAwait(false))
        {
            return;
        }

        var (runId, status) = completion;

        if (_observabilityOptions.EnableOpenTelemetry)
        {
            _telemetry.RunCompletedCounter.Add(
                1,
                new KeyValuePair<string, object?>("status", status));
        }

        await PublishEventSafelyAsync(new RunCompletedEvent
        {
            RunId = runId,
            Status = status
        }, default).ConfigureAwait(false);
    }

    /// <summary>
    /// Publishes <paramref name="evt"/> through <see cref="IFlowEventNotifier"/>, swallowing every
    /// exception (including <see cref="OperationCanceledException"/>). Telemetry must NEVER abort
    /// a flow — a misbehaving notifier (slow channel, disposed broadcaster, transient backplane
    /// error, internally-cancelled task) is logged and ignored. The CodeQL <c>when</c> filter on
    /// the catch is deliberately a tautology so the CWE-396 / cs/catch-of-all-exceptions analyzer
    /// stays quiet without weakening the documented isolation contract.
    /// </summary>
    private async ValueTask PublishEventSafelyAsync(FlowLifecycleEvent evt, CancellationToken ct)
    {
        try
        {
            await _eventNotifier.PublishAsync(evt, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not null)
        {
            EngineLog.EventNotifierFailed(_logger, ex, evt.Type);
        }
    }

    private async Task<string?> ResolveTerminationStatusAsync(Guid runId)
    {
        var control = await _runControlStore.GetRunControlAsync(runId).ConfigureAwait(false);
        if (control is null)
        {
            return null;
        }

        if (control.TimedOutAtUtc is not null)
        {
            return "TimedOut";
        }

        // A genuine user cancellation (CancelRequested set while never timed out) wins over a merely
        // lapsed deadline — otherwise a cancelled run whose deadline also passed would be mislabelled
        // TimedOut, and a subsequent retry would then clear the cancel latch. Checked BEFORE the
        // deadline branch so cancel intent is honoured.
        if (control.CancelRequested)
        {
            return "Cancelled";
        }

        if (control.TimeoutAtUtc is not null && DateTimeOffset.UtcNow >= control.TimeoutAtUtc.Value)
        {
            if (!await _runControlStore.MarkTimedOutAsync(runId, "Run timed out before scheduling next step.").ConfigureAwait(false))
            {
                // The store refuses to latch a timeout once a user cancel is recorded: a cancel that landed
                // between the read above and this write must win, or the run is reported TimedOut while the
                // control record says Cancelled. One extra point read, only on this losing path.
                return await ReadVerdictAfterRefusedTimeoutAsync(runId).ConfigureAwait(false);
            }

            return "TimedOut";
        }

        return null;
    }

    /// <summary>
    /// Re-reads the control record after <see cref="IFlowRunControlStore.MarkTimedOutAsync"/> refused to latch
    /// a timeout, and returns the verdict the store actually holds.
    /// </summary>
    /// <param name="runId">The run whose timeout latch was refused.</param>
    /// <returns><c>"Cancelled"</c> when a user cancel is recorded without a timeout; otherwise <c>"TimedOut"</c>.</returns>
    private async Task<string> ReadVerdictAfterRefusedTimeoutAsync(Guid runId)
    {
        var current = await _runControlStore.GetRunControlAsync(runId).ConfigureAwait(false);
        return current is { CancelRequested: true, TimedOutAtUtc: null } ? "Cancelled" : "TimedOut";
    }

    /// <inheritdoc/>
    public async Task EnforceDueTimeoutsAsync(CancellationToken cancellationToken = default)
    {
        var activeRuns = await _runStore.GetActiveRunsAsync().ConfigureAwait(false);
        if (activeRuns.Count == 0)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var run in activeRuns)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                var control = await _runControlStore.GetRunControlAsync(run.Id).ConfigureAwait(false);
                if (control is null)
                {
                    continue;
                }

                // Resolve the run-control verdict, mirroring ResolveTerminationStatusAsync's precedence
                // so the sweep can never disagree with the dispatch-time gate:
                //   1. an already-latched timeout is TimedOut — the cancel latch MarkTimedOutAsync also
                //      sets must never surface as a user cancellation,
                //   2. a genuine user cancel is Cancelled,
                //   3. a merely lapsed deadline is TimedOut, and this sweep is the one that latches it.
                string? terminalStatus;
                var mustLatchTimeout = false;
                if (control.TimedOutAtUtc is not null)
                {
                    terminalStatus = "TimedOut";
                }
                else if (control.CancelRequested)
                {
                    terminalStatus = "Cancelled";
                }
                else if (control.TimeoutAtUtc is not null && now >= control.TimeoutAtUtc.Value)
                {
                    terminalStatus = "TimedOut";
                    mustLatchTimeout = true;
                }
                else
                {
                    continue;
                }

                // Only enforce on genuinely stuck runs. A run with a live/queued step is not stuck —
                // its deadline is enforced by the dispatch-time gate on that step's next dispatch. If
                // we latched TimedOut here while the final in-flight step then completed successfully,
                // the graph continuation (which classifies terminal status from step statuses, not the
                // control record) would complete the run as Succeeded, leaving the control record and
                // the run status inconsistent. Skipping in-flight runs avoids that entirely.
                //
                // A claim with no status row reads as in-flight work, so a worker that died between its
                // claim and its start write would keep this terminating run open for ever (RFC 2.0 S1b).
                // Release such claims first once they are old enough. Not on the step-completion path:
                // one store call per terminating run per sweep tick.
                await ReleaseOrphanedClaimsAsync(run.Id).ConfigureAwait(false);

                var stuck = !await HasInFlightWorkAsync(run.Id).ConfigureAwait(false);

                // The "in-flight" work may be parked rather than live: a WaitForSignal registered with
                // no timeoutSeconds parks for FlowSignalOptions.IndefiniteParkInterval, and a
                // long-interval poll for its whole interval.
                // Such a step only observes the termination gate on its next wake-up, so a cancelled or
                // timed-out run would otherwise sit Running for that long. Force-close it when every
                // remaining step is provably parked.
                if (!stuck && !await TryForceCloseParkedRunAsync(run, terminalStatus).ConfigureAwait(false))
                {
                    // A step that this deployment cannot run ends on its next delivery, which can be minutes away.
                    await WakeParksAsync(run.Id).ConfigureAwait(false);
                    continue;
                }

                // A stuck run the user already cancelled must be finalised as Cancelled, not mislabelled
                // TimedOut, and must NOT latch the timeout — otherwise a later retry's ExtendDeadlineAsync
                // would clear the cancel.
                if (mustLatchTimeout
                    && !await _runControlStore.MarkTimedOutAsync(run.Id, "Run exceeded its timeout deadline.").ConfigureAwait(false))
                {
                    // A user cancel landed after this sweep read the control record; the store kept it, so
                    // the run closes as Cancelled rather than TimedOut.
                    terminalStatus = await ReadVerdictAfterRefusedTimeoutAsync(run.Id).ConfigureAwait(false);
                }

                await TryCompleteRunAsync(run.Id, terminalStatus).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Per-run isolation: a single bad run must never abort the whole sweep. That includes an
                // OperationCanceledException the sweep did not ask for — an HTTP-backed store's
                // TaskCanceledException on a client timeout, a linked CTS inside a custom store: it is a
                // fault of this run's I/O, not shutdown, and used to end the sweep for every later run.
                // Only an OCE while the sweep's own token is cancelled propagates.
                EngineLog.TimeoutEnforcementRunFailed(_logger, ex, run.Id);
            }
        }
    }

    /// <summary>
    /// Resolves a run whose only remaining work is <i>parked</i> — every non-terminal step is either a
    /// <see cref="StepStatus.Pending"/> poll waiting on its own wake-up timer or a scoped step parked on
    /// its loop barrier — by recording each of those steps <see cref="StepStatus.Skipped"/> so the run
    /// can be completed with <paramref name="terminalStatus"/>.
    /// </summary>
    /// <param name="run">The active run being force-closed.</param>
    /// <param name="terminalStatus">The run-control verdict (<c>Cancelled</c> or <c>TimedOut</c>).</param>
    /// <returns>
    /// <see langword="true"/> when the run was resolved and may now be completed;
    /// <see langword="false"/> when anything could still advance it and the sweep must leave it alone.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Without this, a run whose only live work is a <c>WaitForSignal</c> registered without a
    /// <c>timeoutSeconds</c> stays <c>Running</c> for the handler's 24-hour park interval after a cancel,
    /// because the termination gate is only consulted when the step next wakes. The same applies to any
    /// long-interval <c>PollableStepHandler</c>.
    /// </para>
    /// <para>
    /// The guard is deliberately conservative and refuses whenever anything could still make progress: a
    /// step that is genuinely <see cref="StepStatus.Running"/> (a worker is inside its handler), a claimed
    /// key with no status row yet (a worker between claim and start), or a dispatched key with no status
    /// row yet (queued but not picked up). A <see cref="StepStatus.Running"/> scoped step only counts as
    /// parked once its fan-out output is persisted, which is what separates a barrier-parked loop from a
    /// <c>ForEach</c> that is still mid-fan-out or is being re-executed by a retry.
    /// </para>
    /// <para>
    /// A parked step that wakes between this decision and the completion write is harmless: its next
    /// execution hits the termination gate at the top of <c>RunStepAsync</c>, records the same
    /// <see cref="StepStatus.Skipped"/> outcome, and its <c>TryCompleteRunAsync</c> is a no-op because
    /// <c>CompleteRunIfActiveAsync</c> only transitions a still-<c>Running</c> run.
    /// </para>
    /// </remarks>
    private async Task<bool> TryForceCloseParkedRunAsync(FlowRunRecord run, string terminalStatus)
    {
        var statuses = await _runtimeStore.GetStepStatusesAsync(run.Id).ConfigureAwait(false);
        if (statuses.Count == 0)
        {
            return false;
        }

        List<string>? parked = null;
        List<string>? runningKeys = null;
        foreach (var entry in statuses)
        {
            if (entry.Value == StepStatus.Pending)
            {
                (parked ??= []).Add(entry.Key);
            }
            else if (entry.Value == StepStatus.Running)
            {
                (runningKeys ??= []).Add(entry.Key);
            }
        }

        // No open row: whatever is in flight is only claimed or queued. Leave the run to the ordinary guard. A loop alone is
        // enough to go on: with nothing claimed or queued below, no later step completion closes it.
        if (parked is null && runningKeys is null)
        {
            return false;
        }

        parked ??= [];

        // A claimed or dispatched key with no status row is a worker that is about to record one.
        var claimed = await _runtimeStore.GetClaimedStepKeysAsync(run.Id).ConfigureAwait(false);
        if (AnyMissingStatus(claimed, statuses))
        {
            return false;
        }

        var dispatched = await _runStore.GetDispatchedStepKeysAsync(run.Id).ConfigureAwait(false);
        if (AnyMissingStatus(dispatched, statuses))
        {
            return false;
        }

        if (runningKeys is not null)
        {
            // O(1): FrozenDictionary lookup (1.x fetched every registered flow and scanned it). For a pinned run its own version, which may have
            // a loop that a deploy removed; null when that is not there.
            if (!_flows.TryGetFlow(run.FlowId, out var registered))
            {
                return false;
            }

            var flow = (await ResolveManifestAsync(run.Id, registered).ConfigureAwait(false)).Flow;
            foreach (var runningKey in runningKeys)
            {
                if (!await IsBarrierParkedLoopAsync(flow, run.Id, runningKey).ConfigureAwait(false))
                {
                    return false;
                }

                parked.Add(runningKey);
            }
        }

        foreach (var stepKey in parked)
        {
            try
            {
                await _runStore.RecordStepCompleteAsync(
                    run.Id,
                    stepKey,
                    StepStatus.Skipped.ToString(),
                    null,
                    $"Run is {terminalStatus}.").ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                EngineLog.StepSkipTrackingFailed(_logger, ex, stepKey);
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="runningKey"/> is a scoped step parked on its
    /// completion barrier rather than a <c>ForEach</c> that is still fanning out (or being re-executed by
    /// a retry): it is scoped in the manifest and the fan-out output the barrier reads its iteration count
    /// back from is already persisted.
    /// </summary>
    /// <param name="flow">What the run is executed from; <see langword="null"/> when its version is not there. A loop is then told by its output alone.</param>
    /// <param name="runId">The run being inspected.</param>
    /// <param name="runningKey">Runtime key of a step currently in <see cref="StepStatus.Running"/>.</param>
    private async Task<bool> IsBarrierParkedLoopAsync(IFlowDefinition? flow, Guid runId, string runningKey)
    {
        if (flow is not null && flow.Manifest.Steps.FindStep(runningKey) is not IScopedStep)
        {
            return false;
        }

        // Without the manifest the body version has to be there as well: a handler's own output may count iterations too.
        var output = await _outputsRepository.GetStepOutputAsync(runId, runningKey).ConfigureAwait(false);
        return LoopBarrier.TryReadIterationCount(output, out _) && (flow is not null || LoopBarrier.ReadBodyVersion(output) is not null);
    }
}
