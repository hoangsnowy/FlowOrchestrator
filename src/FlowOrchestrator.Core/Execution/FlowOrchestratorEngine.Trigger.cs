using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Serialization;
using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.Core.Execution;

/// <summary>
/// Trigger-lifecycle partial of <see cref="FlowOrchestratorEngine"/>:
/// <see cref="TriggerAsync"/>, <see cref="TriggerByScheduleAsync"/>, idempotency-key handling,
/// and run-timeout resolution.
/// </summary>
internal sealed partial class FlowOrchestratorEngine
{
    /// <summary>
    /// The run ids made here that stay with their context, because the run may still be open. When the caller calls again with that context, the id is not taken for one of the caller.
    /// </summary>
    /// <remarks>Written only when a trigger has failed and its run could not be closed; read only for a context that comes with an id.</remarks>
    private static readonly ConditionalWeakTable<ITriggerContext, StrongBox<Guid>> s_idsLeftOpen = new();

    /// <inheritdoc/>
    public async ValueTask<object?> TriggerAsync(ITriggerContext triggerContext, CancellationToken ct = default)
    {
        using var activity = _observabilityOptions.EnableOpenTelemetry
            ? _telemetry.ActivitySource.StartActivity("flow.trigger", ActivityKind.Internal)
            : null;

        // An id of the caller can come again with the same trigger, when whoever delivers it keeps the context. An id made here is known to nobody
        // else, so a run that fails before its first step can be closed at once.
        var isNewRunId = triggerContext.RunId == Guid.Empty;
        var isOwnRunId = isNewRunId || (s_idsLeftOpen.TryGetValue(triggerContext, out var left) && left.Value == triggerContext.RunId);
        var hasBegun = false;
        // The run of an earlier call with this context may be open until this call has found out about it.
        var isLeftOpen = new StrongBox<bool>(!isNewRunId && isOwnRunId);
        triggerContext.RunId = isNewRunId ? Guid.NewGuid() : triggerContext.RunId;
        triggerContext.TriggerData = triggerContext.Trigger.Data;
        triggerContext.TriggerHeaders = triggerContext.Trigger.Headers;
        _contextAccessor.CurrentContext = triggerContext;

        // BeginScope ensures every nested log line in this run carries RunId/FlowId,
        // including logs emitted by user-written step handlers further down the stack.
        using var _scope = EngineLogScope.Begin(_logger, triggerContext.RunId, triggerContext.Flow.Id, stepKey: null, attempt: null,
            flowName: triggerContext.Flow.DisplayName(), triggerKey: triggerContext.Trigger.Key);

        activity?.SetTag("flow.id", triggerContext.Flow.Id.ToString());
        activity?.SetTag("flow.name", triggerContext.Flow.DisplayName());
        activity?.SetTag("run.id", triggerContext.RunId.ToString());
        activity?.SetTag("trigger.key", triggerContext.Trigger.Key);
        activity?.SetTag("trigger.type", triggerContext.Trigger.Type);

        try
        {
            // Reject the trigger early if the flow has been disabled via the dashboard / API.
            // Silent skip (no exception) so a webhook caller doesn't see a 5xx, and so cron
            // ticks racing the disable propagation don't spam alerts.
            var record = await _flowStore.GetByIdAsync(triggerContext.Flow.Id).ConfigureAwait(false);
            if (record is { IsEnabled: false })
            {
                EngineLog.TriggerRejectedDisabledFlow(_logger, triggerContext.Flow.Id, triggerContext.Trigger.Key);
                activity?.SetTag("flow.disabled", true);
                if (isOwnRunId)
                {
                    triggerContext.RunId = Guid.Empty;
                }

                return new FlowTriggerResult(null, Disabled: true);
            }

            // Before the idempotency key is taken: when the version cannot be stored, nothing has happened yet.
            var pinned = await PinNewRunAsync(triggerContext, ct).ConfigureAwait(false);

            var idempotencyKey = TryGetIdempotencyKey(triggerContext.TriggerHeaders);
            var registeredIdempotencyKey = false;
            if (!string.IsNullOrWhiteSpace(idempotencyKey))
            {
                bool registered;
                Guid? duplicateOf;
                try
                {
                    (registered, duplicateOf) = await ReserveIdempotencyKeyAsync(triggerContext, idempotencyKey).ConfigureAwait(false);
                    if (duplicateOf is { } reservedFor)
                    {
                        duplicateOf = await FindStartedRunAsync(triggerContext, idempotencyKey, reservedFor).ConfigureAwait(false);
                        registered = duplicateOf is null;
                    }
                }
                catch (Exception)
                {
                    // Catch-and-rethrow: never swallowed. The key may have been taken, and only the answer was lost.
                    // While it may still be reserved for this id, the id stays: the next call with this context has the key already then, and need not wait until the reservation has expired.
                    // Where an earlier call has left a run open, the key belongs to that.
                    isLeftOpen.Value = isLeftOpen.Value || !await ReleaseIdempotencyKeyAsync(triggerContext, idempotencyKey, unlessStarted: true).ConfigureAwait(false);
                    throw;
                }

                if (duplicateOf is { } existingRunId)
                {
                    triggerContext.RunId = existingRunId;
                    activity?.SetTag("duplicate", true);
                    return new FlowTriggerResult(existingRunId, Duplicate: true);
                }

                registeredIdempotencyKey = registered;
            }

            var anyEntryScheduled = false;
            var isLogged = false;
            var anyEntrySkipped = false;
            List<string>? skippedEntryKeys = null;
            var hasRun = false;
            var hasTouchedSteps = false;

            // A run with an id of the caller and no key stays open when it cannot be started.
            var closesOnFailure = isOwnRunId || registeredIdempotencyKey;
            try
            {
                isLeftOpen.Value = false;

                // As the outputs repository stores it: recovery and a re-run take the payload from the record of the run.
                var triggerDataJson = triggerContext.Trigger.Data is null or JsonElement ? SafeSerialize(triggerContext.Trigger.Data) : JsonSerializer.Serialize(triggerContext.Trigger.Data, WebJsonOptions);

                if (pinned is null)
                {
                    await StartUnpinnedRunAsync(triggerContext, triggerDataJson, closesOnFailure, isLeftOpen).ConfigureAwait(false);
                }
                else
                {
                    await StartPinnedRunAsync(triggerContext, pinned, triggerDataJson, closesOnFailure, isLeftOpen).ConfigureAwait(false);
                }

                hasRun = true;
                var timeoutAt = ResolveTimeoutAtUtc(triggerContext.TriggerData);
                await _runControlStore.ConfigureRunAsync(
                    triggerContext.RunId,
                    triggerContext.Flow.Id,
                    triggerContext.Trigger.Key,
                    idempotencyKey,
                    timeoutAt).ConfigureAwait(false);

                await _outputsRepository.SaveTriggerDataAsync(triggerContext, triggerContext.Flow, triggerContext.Trigger).ConfigureAwait(false);
                await _outputsRepository.SaveTriggerHeadersAsync(triggerContext, triggerContext.Flow, triggerContext.Trigger).ConfigureAwait(false);

                var entries = _graphPlanner.CreateEntrySteps(triggerContext);
                if (entries.Count == 0)
                {
                    throw new InvalidOperationException("No entry step found for flow.");
                }

                // Before the first step: a worker can be done with it, and with the run, before this method goes on.
                EngineLog.RunStarted(_logger, triggerContext.RunId, triggerContext.Flow.Id, triggerContext.Trigger.Key);
                isLogged = true;
                hasTouchedSteps = true;
                foreach (var entry in entries)
                {
                    var skipped = await EvaluateWhenAsync(triggerContext, triggerContext.Flow, entry.Key).ConfigureAwait(false) != WhenOutcome.Run;
                    if (skipped)
                    {
                        anyEntrySkipped = true;
                        (skippedEntryKeys ??= []).Add(entry.Key);
                        continue;
                    }

                    if (await TryScheduleStepAsync(triggerContext, triggerContext.Flow, entry, null).ConfigureAwait(false))
                    {
                        anyEntryScheduled = true;
                        hasBegun = triggerContext.EntryStepsStarted = true;
                    }
                }

                // A When-skipped entry step is a status change no step completion will report: continue the graph
                // from it, so its dependents are classified now (a dependent that runs after a skip is dispatched,
                // one that needs Succeeded is cascade-skipped) and a run whose every entry was skipped terminates.
                // Since the continuation reads only the changed steps' frontier (#189 P0-1), this is also needed
                // when other entries were scheduled: no later continuation re-reads the whole graph before the run
                // is about to close. The gate cannot close the run under the scheduled entries — their ledger rows
                // have no status row yet, which reads as in-flight work.
                if (skippedEntryKeys is not null)
                {
                    // Here, and not after the handler below: when every entry was skipped, a failure would leave a run that nobody goes on with.
                    await RunGraphContinuationAsync(
                        triggerContext,
                        triggerContext.Flow,
                        CreateRunLevelStep(triggerContext.RunId),
                        new StepResult { Key = "__entry_skipped", Status = StepStatus.Skipped },
                        skippedEntryKeys).ConfigureAwait(false);
                }

                // Only now: as long as the trigger can fail over the next step, a skipped one is no work.
                hasBegun = triggerContext.EntryStepsStarted |= anyEntrySkipped;
            }
            catch (Exception) when (closesOnFailure && !anyEntryScheduled)
            {
                // This trigger failed before any entry step was dispatched (StartRunAsync, run
                // control, trigger payload, or the entry dispatch itself threw). Left alone, the run stays
                // Running without a step until a host starts, which then runs it although the caller was told
                // that it had failed; and an idempotency key keeps answering "duplicate" of it, so a caller
                // retrying the failed delivery is silently absorbed. Neutralise the dead run and release the
                // key, then rethrow so the caller still sees the failure.
                // A run with an id of the caller and no key stays as it is: the same trigger may be delivered
                // again and goes on with it, which a closed run would refuse.
                // Catch-and-rethrow: never swallowed.
                if (hasRun)
                {
                    isLeftOpen.Value = !await CloseRunThatMayHaveStartedAsync(triggerContext, pinned?.ManifestHash, idempotencyKey, hasTouchedSteps, isLogged).ConfigureAwait(false);
                }
                else if (idempotencyKey is not null && !isLeftOpen.Value)
                {
                    // Not while the run may still be open: the next host that starts would run it beside that of the repeated request. The key stays with it, until its reservation has expired and the run is cancelled.
                    // When that fails, the id stays with the key, as above.
                    isLeftOpen.Value = !await ReleaseIdempotencyKeyAsync(triggerContext, idempotencyKey).ConfigureAwait(false);
                }

                throw;
            }

            if (_observabilityOptions.EnableOpenTelemetry)
            {
                _telemetry.RunStartedCounter.Add(
                    1,
                    new KeyValuePair<string, object?>("flow_id", triggerContext.Flow.Id.ToString()),
                    new KeyValuePair<string, object?>("trigger_key", triggerContext.Trigger.Key));
            }

            await _announcer.PublishAsync(new RunStartedEvent
            {
                RunId = triggerContext.RunId,
                FlowId = triggerContext.Flow.Id,
                FlowName = triggerContext.Flow.DisplayName(),
                TriggerKey = triggerContext.Trigger.Key
            }, ct).ConfigureAwait(false);

            return new FlowTriggerResult(triggerContext.RunId);
        }
        catch (Exception ex)
        {
            // Mark the trigger activity as failed before propagating. Without this, APM tools
            // see a span that simply ended with no error indicator and never raise an alert.
            activity?.RecordError(ex);
            if (isOwnRunId && !hasBegun)
            {
                // The caller can call again with the same context, and gets a new run: this one is closed, or was never there.
                // A run that could not be closed keeps its id, so that the next call goes on with it instead of starting a second one.
                if (isLeftOpen.Value)
                {
                    s_idsLeftOpen.AddOrUpdate(triggerContext, new StrongBox<Guid>(triggerContext.RunId));
                }
                else
                {
                    triggerContext.RunId = Guid.Empty;
                }
            }

            throw;
        }
        finally
        {
            _contextAccessor.CurrentContext = null;
        }
    }

    /// <summary>
    /// The cancel reason of a run whose trigger has failed. Its rows do not tell that nothing came of it: a step can have been recorded as sent although it was not, or as skipped. At the most
    /// its first step has run, when the queue took the message, reported a failure, and a worker took it just before the cancel; nothing follows from that step any more.
    /// </summary>
    private const string AbandonedReason = "Trigger failed before any step was dispatched.";

    /// <summary>
    /// Finds the run that a trigger is a duplicate of, once that run has begun. Whoever hears "duplicate" takes the request as done, a caller as well as the runtime of a schedule, so that
    /// answer must not be given for a run that may never start: that of a trigger which has failed, and could not free its key.
    /// </summary>
    /// <param name="triggerContext">The trigger.</param>
    /// <param name="idempotencyKey">Its key.</param>
    /// <param name="runId">The run that the key is reserved for.</param>
    /// <returns>The run; <see langword="null"/> when nobody will start it any more, and the key is that of this trigger now.</returns>
    /// <remarks>
    /// One to three point reads for a duplicate of a run that has begun. For one that has no step yet, as when the same request comes twice at once, it
    /// waits up to two seconds. A reservation without a live trigger is taken over once it is old enough, before this is asked.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The run has still not begun. The request has to be sent again: by then it has, or its reservation has expired.</exception>
    private async Task<Guid?> FindStartedRunAsync(ITriggerContext triggerContext, string idempotencyKey, Guid runId)
    {
        var (flowId, triggerKey) = (triggerContext.Flow.Id, triggerContext.Trigger.Key);
        for (var look = 0; ; look++)
        {
            var run = await _runStore.GetRunAsync(runId).ConfigureAwait(false);
            if (run?.Status == nameof(StepStatus.Succeeded))
            {
                return runId;
            }

            var isAbandoned = await IsAbandonedAsync(runId).ConfigureAwait(false);
            if (!isAbandoned && await HasBegunAsync(triggerContext.Flow, runId).ConfigureAwait(false))
            {
                return runId;
            }

            Guid? owner = runId;
            if (isAbandoned && await _runControlStore.ReleaseIdempotencyKeyAsync(flowId, triggerKey, idempotencyKey, runId).ConfigureAwait(false))
            {
                // Its trigger has failed, and could not free the key. That was done here in its place.
                owner = null;
            }
            else if (run is null)
            {
                // Not recorded yet, or its trigger has failed before that and freed the key.
                owner = await _runControlStore.FindRunIdByIdempotencyKeyAsync(flowId, triggerKey, idempotencyKey).ConfigureAwait(false);
            }
            else if (isAbandoned || run.Status != nameof(StepStatus.Running))
            {
                // Closed, and without a step; or the key is another run's by now, or the store cannot release one. No need to wait until the reservation has expired; the store checks once more that there is no step.
                owner = await _runControlStore
                    .TryTakeOverStaleIdempotencyKeyAsync(flowId, triggerKey, idempotencyKey, runId, triggerContext.RunId, TimeSpan.Zero)
                    .ConfigureAwait(false);
            }

            if (owner is null)
            {
                owner = await _runControlStore.TryRegisterIdempotencyKeyAsync(flowId, triggerKey, idempotencyKey, triggerContext.RunId).ConfigureAwait(false)
                    ? triggerContext.RunId
                    : await _runControlStore.FindRunIdByIdempotencyKeyAsync(flowId, triggerKey, idempotencyKey).ConfigureAwait(false);
            }

            if (owner == triggerContext.RunId)
            {
                EngineLog.IdempotencyReservationTakenOver(_logger, flowId, triggerKey, runId, triggerContext.RunId);
                return null;
            }

            runId = owner ?? runId;
            if (look == StorageRetry.Pauses.Length)
            {
                throw StorageOutage.RetryLater(new InvalidOperationException(
                    $"This request is reserved for run {runId}, which has not started a step yet. It has to be sent again: "
                    + "by then the run has started, or its reservation has expired and a new run takes its place."));
            }

            await Pause(StorageRetry.Pauses[look]).ConfigureAwait(false);
        }
    }

    /// <summary>Whether the trigger of a run has failed and cancelled it. One point read.</summary>
    private async Task<bool> IsAbandonedAsync(Guid runId)
        => (await _runControlStore.GetRunControlAsync(runId).ConfigureAwait(false))?.CancelReason == AbandonedReason;

    /// <summary>Whether a run has begun. One point read when the first entry step has been sent, as in nearly every run; otherwise as <see cref="HasStartedWorkAsync"/>.</summary>
    private async Task<bool> HasBegunAsync(IFlowDefinition flow, Guid runId)
    {
        foreach (var (key, step) in flow.Manifest.Steps)
        {
            // The empty key is a condition on the trigger.
            if (step.RunAfter is null or { Count: 0 } || (step.RunAfter.Count == 1 && step.RunAfter.ContainsKey(string.Empty)))
            {
                if (await _runStore.IsStepDispatchedAsync(runId, key).ConfigureAwait(false))
                {
                    return true;
                }

                break;
            }
        }

        return await HasStartedWorkAsync(runId).ConfigureAwait(false);
    }

    /// <summary>The <see cref="ITrigger.Type"/> of a run started by a schedule.</summary>
    private const string ScheduleTriggerType = "Cron";

    /// <summary>Whether a run has a step that was dispatched or recorded.</summary>
    /// <param name="runId">The run; it may not exist.</param>
    /// <returns><see langword="false"/> for a run that was reserved and never started, or is being started.</returns>
    /// <remarks>Only where a trigger has failed, or finds a run that seems not to have begun. O(steps in the run).</remarks>
    private async Task<bool> HasStartedWorkAsync(Guid runId)
        => (await _runStore.GetDispatchedStepKeysAsync(runId).ConfigureAwait(false)).Count > 0
            || (await _runtimeStore.GetStepStatusesAsync(runId).ConfigureAwait(false)).Count > 0;

    /// <summary>Whether a worker has taken a step of a run. A step that is only recorded as sent, or as skipped, can be the work of the trigger that asks.</summary>
    private async Task<bool> HasStepAtWorkAsync(Guid runId)
        => (await _runtimeStore.GetStepStatusesAsync(runId).ConfigureAwait(false)).Values.Any(static status => status != StepStatus.Skipped);

    /// <summary>
    /// Reserves <paramref name="idempotencyKey"/> for the trigger's run, taking over a stale reservation whose
    /// run never started work, and reports whether the trigger is a duplicate.
    /// </summary>
    /// <param name="triggerContext">The trigger; its run id is the one the key is reserved for.</param>
    /// <param name="idempotencyKey">The caller-supplied key, as read from the trigger headers.</param>
    /// <returns>
    /// <c>Registered</c>: the key now maps to this trigger's run. <c>DuplicateOf</c>: the run this trigger is a
    /// duplicate of, or <see langword="null"/> when it must start its run (with <c>Registered</c>
    /// <see langword="false"/> only when the key vanished between a lost registration and the re-read, the
    /// pre-existing behaviour of starting the run without a reservation).
    /// </returns>
    /// <remarks>
    /// <para>
    /// The key is registered before the run is created, so a trigger killed in between left it pointing at a
    /// run that never started work, and every retry of the delivery was answered "duplicate" of that dead run
    /// (RFC 2.0 S7). A trigger that finds the key taken therefore asks the store to take it over;
    /// the store decides staleness (age on its own clock, no dispatch-ledger and no step row) atomically with
    /// the re-point and returns the key's owner, so of N concurrent retries one wins and the rest are
    /// answered as duplicates of the winner.
    /// </para>
    /// <para>
    /// A trigger that loses the <i>registration</i> race does not try a takeover: the winner registered just
    /// now, so its reservation cannot be stale. Store round trips: two on a fresh key (read, register) and two on
    /// a taken one (read, takeover; one more than before). The built-in stores answer a duplicate of a fresh
    /// reservation or of a run that started work with one unlocked read of primary-key point lookups.
    /// </para>
    /// </remarks>
    private async Task<(bool Registered, Guid? DuplicateOf)> ReserveIdempotencyKeyAsync(ITriggerContext triggerContext, string idempotencyKey)
    {
        var flowId = triggerContext.Flow.Id;
        var triggerKey = triggerContext.Trigger.Key;
        var existingRunId = await _runControlStore
            .FindRunIdByIdempotencyKeyAsync(flowId, triggerKey, idempotencyKey)
            .ConfigureAwait(false);

        if (existingRunId is not { } staleCandidate)
        {
            if (await _runControlStore
                    .TryRegisterIdempotencyKeyAsync(flowId, triggerKey, idempotencyKey, triggerContext.RunId)
                    .ConfigureAwait(false))
            {
                return (true, null);
            }

            var winner = await _runControlStore
                .FindRunIdByIdempotencyKeyAsync(flowId, triggerKey, idempotencyKey)
                .ConfigureAwait(false);
            if (winner is null
                && await _runControlStore.TryRegisterIdempotencyKeyAsync(flowId, triggerKey, idempotencyKey, triggerContext.RunId).ConfigureAwait(false))
            {
                // The winner has failed and freed the key in between.
                return (true, null);
            }

            return (false, winner);
        }

        if (staleCandidate == triggerContext.RunId)
        {
            // A runtime delivers a trigger with a fixed id again. The key is that of this run already, which can be at work: it is neither taken over nor given up when this delivery fails.
            return (false, null);
        }

        var owner = await _runControlStore
            .TryTakeOverStaleIdempotencyKeyAsync(
                flowId,
                triggerKey,
                idempotencyKey,
                staleCandidate,
                triggerContext.RunId,
                _runControlOptions.IdempotencyReservationTimeout)
            .ConfigureAwait(false);

        if (owner != triggerContext.RunId)
        {
            // A live owner, a concurrent retry that won the takeover, or (null) a key its own trigger's
            // compensation released since the read above: a duplicate, exactly as before the takeover existed.
            return (false, owner ?? staleCandidate);
        }

        EngineLog.IdempotencyReservationTakenOver(_logger, flowId, triggerKey, staleCandidate, triggerContext.RunId);
        await CompleteAbandonedReservationRunAsync(staleCandidate).ConfigureAwait(false);
        return (true, null);
    }

    /// <summary>
    /// Completes the run of a taken-over idempotency reservation as <c>Failed</c>, so startup recovery and the
    /// dashboard do not keep a run that will never start counted as <c>Running</c>.
    /// </summary>
    /// <param name="staleRunId">The run the key pointed at before the takeover.</param>
    /// <remarks>
    /// Best-effort and logged: the store already set the stale run's cancel latch atomically with the takeover,
    /// so even when this write fails no step of the stale run can execute. A no-op when the run row was never
    /// written. No cancellation token: a caller that disconnects must not interrupt it.
    /// </remarks>
    private async Task CompleteAbandonedReservationRunAsync(Guid staleRunId)
    {
        try
        {
            await _runStore.CompleteRunIfActiveAsync(staleRunId, StepStatus.Failed.ToString()).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EngineLog.StaleReservationRunCompletionFailed(_logger, ex, staleRunId);
        }
    }

    /// <summary>
    /// Compensates a trigger that failed before dispatching or skipping any entry step: cancels and fails
    /// the run it created, then releases the idempotency key if it registered one, so the caller's retry of
    /// the same delivery starts a new run instead of being answered "duplicate".
    /// </summary>
    /// <param name="triggerContext">The failed trigger; its run id is the one the key points at.</param>
    /// <param name="idempotencyKey">The key this trigger registered, or <see langword="null"/>.</param>
    /// <param name="isLogged">Whether the log says that the run has started; then it says how it ended, too.</param>
    /// <param name="tries">How many of the tries are used up.</param>
    /// <returns><see langword="false"/> when the run may still be open.</returns>
    /// <remarks>
    /// <para>
    /// Releasing the key (rather than letting a duplicate re-drive the existing run) is the safer choice
    /// under concurrency: a duplicate arriving while the first trigger is still between its key
    /// registration and its trigger-payload write cannot tell a live start from a dead one, and re-driving
    /// would dispatch entry steps that read no payload. A duplicate that lands inside that window waits until
    /// the first run has begun; see <see cref="FindStartedRunAsync"/>, which also frees the key when that fails here.
    /// </para>
    /// <para>
    /// Order matters. The cancel latch goes first, so an entry step whose dispatch threw ambiguously (the
    /// broker accepted the message, then the call failed) is skipped by the termination gate rather than
    /// running alongside the retry's run. The run is completed <c>Failed</c> next, so startup recovery does
    /// not resurrect it. The key is released last, so no retry can start before the dead run is inert.
    /// Each write is best-effort and logged: the caller rethrows the original failure either way. None of
    /// these store calls takes a cancellation token, so a caller that disconnects cannot interrupt them.
    /// </para>
    /// <para>
    /// What failed the trigger is often still there, so the writes are repeated for up to two seconds. A run
    /// that cannot be closed by then can still be run: by the next host that starts, or by the sweep for steps that were not sent.
    /// </para>
    /// </remarks>
    private async Task<bool> AbandonUnstartedRunAsync(ITriggerContext triggerContext, string? idempotencyKey, bool isLogged, int tries = 0)
    {
        var runId = triggerContext.RunId;
        Exception? last = null;
        var isCancelled = false;
        var isClosed = false;
        var isOurs = false;   // a worker that was faster has ended the run, and logged how
        for (; !isCancelled || !isClosed; tries++)
        {
            isCancelled = isCancelled || await TryAsync(CancelAsync).ConfigureAwait(false);

            // The cancel comes first, but does not hold this up for ever: it is another table, and a run that is closed is not started later either.
            if (!isClosed && (isCancelled || tries > 0))
            {
                isClosed = await TryAsync(async () => isOurs = await _runStore.CompleteRunIfActiveAsync(runId, StepStatus.Failed.ToString()).ConfigureAwait(false)).ConfigureAwait(false);

                // The store is there again, and this can be the last try. Without the cancel, a step that the queue took although it reported a failure would run beside the repeated request.
                isCancelled = isCancelled || (isClosed && await TryAsync(CancelAsync).ConfigureAwait(false));
            }

            if (tries == StorageRetry.Pauses.Length)
            {
                break;
            }

            if (!isCancelled || !isClosed)
            {
                await Pause(StorageRetry.Pauses[tries]).ConfigureAwait(false);
            }
        }

        if (!isClosed)
        {
            // Best-effort compensation on a path that is already failing: logged, never masks the original.
            EngineLog.IdempotencyKeyReleaseFailed(_logger, last!, runId);
            return isCancelled;   // A cancelled run ends with the next sweep.
        }

        if (idempotencyKey is not null && isOurs)
        {
            // Not when somebody else has ended the run: it can have done its work, and the repeated request is a duplicate then. If it has not, that request frees the key itself, as the run is cancelled.
            await ReleaseIdempotencyKeyAsync(triggerContext, idempotencyKey).ConfigureAwait(false);
        }

        if (isLogged && isOurs)
        {
            EngineLog.RunCompleted(_logger, EngineLog.LevelOfEnd(nameof(StepStatus.Failed)), runId, nameof(StepStatus.Failed));
        }

        return true;

        async Task<bool> TryAsync(Func<Task> write)
        {
            try
            {
                await write().ConfigureAwait(false);
                return true;
            }
            // Any failure, a driver's own cancellation included: no token was passed, and it must not hide the failure of the trigger.
            catch (Exception ex) when (ex is not null)
            {
                last = ex;
                return false;
            }
        }

        async Task CancelAsync()
        {
            if (await _runControlStore.RequestCancelAsync(runId, AbandonedReason).ConfigureAwait(false))
            {
                return;
            }

            // The run has no control record when the trigger failed over that. Without the cancel, a step that a host has sent which started just now
            // would run, and the ones after it, although the run is closed: they look at the control record only.
            await _runControlStore.ConfigureRunAsync(runId, triggerContext.Flow.Id, triggerContext.Trigger.Key, idempotencyKey, timeoutAtUtc: null).ConfigureAwait(false);
            await _runControlStore.RequestCancelAsync(runId, AbandonedReason).ConfigureAwait(false);
        }
    }

    /// <summary>Frees the idempotency key of a trigger that is failing, so that the caller can send the same request again. Best-effort, with a second try.</summary>
    /// <remarks>Left in place, the key answers "duplicate" with the id of a run that will never start, until <c>FlowRunControlOptions.IdempotencyReservationTimeout</c> has passed.</remarks>
    /// <param name="triggerContext">The failed trigger; only a key that points at its run is released.</param>
    /// <param name="idempotencyKey">The key.</param>
    /// <param name="unlessStarted">Whether to look first if the run has begun, which it can have when a runtime delivers the same trigger again: then the key stays.</param>
    /// <returns><see langword="false"/> when the key may still point at the run.</returns>
    private async Task<bool> ReleaseIdempotencyKeyAsync(ITriggerContext triggerContext, string idempotencyKey, bool unlessStarted = false)
    {
        for (var isLast = false; ; isLast = true)
        {
            try
            {
                if (!unlessStarted || !await HasStartedWorkAsync(triggerContext.RunId).ConfigureAwait(false))
                {
                    await _runControlStore
                        .ReleaseIdempotencyKeyAsync(triggerContext.Flow.Id, triggerContext.Trigger.Key, idempotencyKey, triggerContext.RunId)
                        .ConfigureAwait(false);
                }

                return true;
            }
            // Any failure, a driver's own cancellation included: no token was passed, and it must not hide the failure of the trigger.
            catch (Exception ex) when (ex is not null)
            {
                EngineLog.IdempotencyKeyReleaseFailed(_logger, ex, triggerContext.RunId);
                if (isLast)
                {
                    return false;
                }
            }
        }
    }

    /// <summary>
    /// Pins the run that is being started, if its flow is pinned here: stores the current version if need be, and hands the run a view of it.
    /// </summary>
    /// <returns>The view, which <paramref name="triggerContext"/> has as its flow from now on, or <see langword="null"/>.</returns>
    /// <remarks>
    /// Also on the current version a pinned run is executed from the view, so that a handler gets the same kinds of values before and after a deploy.
    /// One write per version and process, and none after that.
    /// </remarks>
    private async ValueTask<PinnedFlowDefinition?> PinNewRunAsync(ITriggerContext triggerContext, CancellationToken ct)
    {
        var registered = triggerContext.Flow.GetRegisteredDefinition();
        if (!HonoursPins || !_manifests!.Options.IsPinned(registered))
        {
            return null;
        }

        var current = _manifests.GetCurrent(registered);
        await current.EnsureSavedAsync(_pinStore!, ct).ConfigureAwait(false);
        triggerContext.Flow = current.View;
        return current.View;
    }

    /// <summary>Creates the run. A failure here fails the trigger: the steps would run without a run that can be seen, recovered, signalled or cancelled.</summary>
    /// <remarks>
    /// A write that reports a failure may have gone through, and a runtime can deliver a trigger again whose run was created the first time. So the run is looked for before
    /// the write is made once more, and after that. No more reads than before when the write succeeds.
    /// A read that fails says nothing about the run: then the write is made again, and at the end the run is closed. It must not end the trigger past that.
    /// </remarks>
    /// <param name="triggerContext">The trigger.</param>
    /// <param name="triggerDataJson">Its payload.</param>
    /// <param name="closesOnFailure">Whether to close a run that is there although this fails.</param>
    /// <param name="isLeftOpen">Set when such a run could not be closed.</param>
    /// <exception cref="InvalidOperationException">The id belongs to a run of another flow, or to one that was closed before it had begun.</exception>
    private async Task StartUnpinnedRunAsync(ITriggerContext triggerContext, string? triggerDataJson, bool closesOnFailure, StrongBox<bool> isLeftOpen)
    {
        Exception first;
        try
        {
            await StartAsync().ConfigureAwait(false);
            return;
        }
        // Any failure, cancellation included: no token was passed.
        catch (Exception ex) when (ex is not null)
        {
            first = ex;
            EngineLog.RunStartTrackingFailed(_logger, first);
        }

        if (await IsThereAsync().ConfigureAwait(false))
        {
            return;
        }

        try
        {
            await StartAsync().ConfigureAwait(false);
        }
        catch (Exception second)
        {
            // Rethrown unless the run is there.
            if (!await IsThereAsync().ConfigureAwait(false))
            {
                isLeftOpen.Value = closesOnFailure && !await CloseRunThatMayHaveStartedAsync(triggerContext).ConfigureAwait(false);
                if (StorageOutage.IsTransient(first) && !StorageOutage.IsTransient(second))
                {
                    // When the first write has gone through, a database refuses the id. The caller has to hear of the outage, not of that: an endpoint answers it with 503.
                    EngineLog.RunStartTrackingFailed(_logger, second);
                    ExceptionDispatchInfo.Throw(first);
                }

                throw;
            }
        }

        Task StartAsync() => _runStore.StartRunAsync(
            triggerContext.Flow.Id,
            triggerContext.Flow.DisplayName(),
            triggerContext.RunId,
            triggerContext.Trigger.Key,
            triggerDataJson,
            triggerContext.JobId,
            triggerContext.SourceRunId);

        async Task<bool> IsThereAsync()
        {
            FlowRunRecord? run;
            var wasClosed = false;
            try
            {
                run = await _runStore.GetRunAsync(triggerContext.RunId).ConfigureAwait(false);
                wasClosed = run?.FlowId == triggerContext.Flow.Id && await WasClosedBeforeItBeganAsync(run).ConfigureAwait(false);
            }
            // Any failure, a driver's own cancellation included: no token was passed.
            catch (Exception ex) when (ex is not null)
            {
                EngineLog.RunStartTrackingFailed(_logger, ex);
                return false;
            }

            if (run is not null && run.FlowId != triggerContext.Flow.Id)
            {
                throw new InvalidOperationException($"Run {run.Id} exists already, and belongs to another flow. Nothing was started.");
            }

            return wasClosed ? throw ClosedBeforeItBegan(run!) : run is not null;
        }
    }

    /// <summary>
    /// Whether a run was closed when its trigger failed the first time. A runtime can deliver a trigger with a fixed id again, which is refused then: nobody would look after the steps of a closed run.
    /// </summary>
    /// <remarks>One or two reads, each of which can fail.</remarks>
    private async Task<bool> WasClosedBeforeItBeganAsync(FlowRunRecord run)
        // An abandoned run can still be Running, when it could be cancelled and not closed any more.
        => await IsAbandonedAsync(run.Id).ConfigureAwait(false)
            || (run.Status != nameof(StepStatus.Running) && !await HasStartedWorkAsync(run.Id).ConfigureAwait(false));

    private static InvalidOperationException ClosedBeforeItBegan(FlowRunRecord run)
        => new($"Run {run.Id} was closed as {run.Status} before it had begun. Nothing was started.");

    /// <summary>Creates the run with its pin. A failure here fails the trigger: without its row, the run would have lost its pin.</summary>
    /// <remarks>
    /// A write that reports a failure may have gone through, so it is made once more: the store tells whether the run is there already.
    /// </remarks>
    /// <param name="triggerContext">The trigger.</param>
    /// <param name="view">The version.</param>
    /// <param name="triggerDataJson">The payload.</param>
    /// <param name="closesOnFailure">Whether to close a run that is there although this fails.</param>
    /// <param name="isLeftOpen">Set when such a run could not be closed.</param>
    /// <exception cref="InvalidOperationException">The id belongs to another run.</exception>
    private async Task StartPinnedRunAsync(ITriggerContext triggerContext, PinnedFlowDefinition view, string? triggerDataJson, bool closesOnFailure, StrongBox<bool> isLeftOpen)
    {
        var run = new PinnedRunStart
        {
            FlowId = view.Id,
            FlowName = view.DisplayName(),
            RunId = triggerContext.RunId,
            TriggerKey = triggerContext.Trigger.Key,
            TriggerDataJson = triggerDataJson,
            JobId = triggerContext.JobId,
            SourceRunId = triggerContext.SourceRunId,
            ManifestHash = view.ManifestHash,
            FlowVersion = view.Version
        };
        PinnedRunStartResult result;
        try
        {
            result = await _pinStore!.StartPinnedRunAsync(run).ConfigureAwait(false);
        }
        catch (Exception first)
        {
            // Any failure, cancellation included: no token was passed.
            EngineLog.RunStartTrackingFailed(_logger, first);
            try
            {
                result = await _pinStore!.StartPinnedRunAsync(run).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Catch-and-rethrow: never swallowed.
                isLeftOpen.Value = closesOnFailure && !await CloseRunThatMayHaveStartedAsync(triggerContext, run.ManifestHash).ConfigureAwait(false);
                throw;
            }
        }

        if (result == PinnedRunStartResult.AlreadyStarted)
        {
            FlowRunRecord? existing;
            bool wasClosed;
            try
            {
                existing = await _runStore.GetRunAsync(run.RunId).ConfigureAwait(false);
                wasClosed = existing is not null && await WasClosedBeforeItBeganAsync(existing).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Catch-and-rethrow: never swallowed.
                isLeftOpen.Value = closesOnFailure && !await CloseRunThatMayHaveStartedAsync(triggerContext, run.ManifestHash).ConfigureAwait(false);
                throw;
            }

            if (wasClosed)
            {
                throw ClosedBeforeItBegan(existing!);
            }
        }

        if (result == PinnedRunStartResult.RunIdInUse)
        {
            throw new InvalidOperationException($"Run {run.RunId} exists already, and belongs to another flow or is on another manifest version. Nothing was started.");
        }
    }

    /// <summary>
    /// Cancels and fails the run of a trigger that failed, if the run is there and nobody has begun it. Otherwise startup recovery would start it later, although
    /// the caller has heard that the trigger failed. Best-effort.
    /// </summary>
    /// <param name="triggerContext">The trigger.</param>
    /// <param name="manifestHash">The version the run has to be pinned to; <see langword="null"/> for a run that is not pinned.</param>
    /// <param name="idempotencyKey">The key to release with the run; <see langword="null"/> when there is none, or the caller of this releases it.</param>
    /// <param name="hasTouchedSteps">Whether this trigger has come to the steps, so that a row of a step can be its own.</param>
    /// <param name="isLogged">Whether the log says that the run has started.</param>
    /// <returns><see langword="false"/> when the run may still be open, or goes on.</returns>
    /// <remarks>Tries for two seconds: what cut the connection is often a failover, which takes a moment.</remarks>
    private async Task<bool> CloseRunThatMayHaveStartedAsync(ITriggerContext triggerContext, string? manifestHash = null, string? idempotencyKey = null, bool hasTouchedSteps = false, bool isLogged = false)
    {
        var runId = triggerContext.RunId;
        var tries = 0;
        for (var isKnown = false; !isKnown; tries += isKnown ? 0 : 1)
        {
            try
            {
                if ((manifestHash is not null && (await _pinStore!.GetRunPinAsync(runId).ConfigureAwait(false)).ManifestHash != manifestHash)
                    || (await _runStore.GetRunAsync(runId).ConfigureAwait(false))?.FlowId != triggerContext.Flow.Id)
                {
                    // Not there, or another run.
                    return true;
                }

                if (hasTouchedSteps ? await HasStepAtWorkAsync(runId).ConfigureAwait(false) : await HasStartedWorkAsync(runId).ConfigureAwait(false))
                {
                    // A host that has started just now has begun it, or a worker got the step although the queue reported a failure. It goes on, and so its idempotency key stays: the repeated request is a duplicate of it.
                    return false;
                }

                isKnown = true;
            }
            // Any failure, a driver's own cancellation included: no token was passed, and it must not hide the failure of the trigger.
            catch (Exception ex) when (ex is not null)
            {
                if (tries == StorageRetry.Pauses.Length)
                {
                    EngineLog.UnstartedRunNotClosed(_logger, ex, runId);
                    return false;
                }

                await Pause(StorageRetry.Pauses[tries]).ConfigureAwait(false);
            }
        }

        // With the tries that are left. Closing it is not enough: a host that has started just now may have read it as open, and sends its first step.
        return await AbandonUnstartedRunAsync(triggerContext, idempotencyKey, isLogged, tries).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A schedule for a trigger key the current manifest does not declare as a
    /// <see cref="TriggerType.Cron"/> trigger is rejected: logged (EventId 1012) and answered with a
    /// <see cref="FlowTriggerResult"/> whose <see cref="FlowTriggerResult.RunId"/> is <see langword="null"/>,
    /// without starting a run. Recurring jobs outlive the code that created them — Hangfire keeps
    /// <c>flow-{flowId}-{triggerKey}</c> in its storage and a Service Bus tick can already be in the broker —
    /// and the trigger sync only walks the triggers the manifest still declares, so a renamed or deleted cron
    /// trigger left its job firing real runs for ever. Not thrown, so a runtime does not retry the orphaned job.
    /// </remarks>
    public async ValueTask<object?> TriggerByScheduleAsync(Guid flowId, string triggerKey, string? jobId = null, CancellationToken ct = default)
    {
        var flow = _flows.Find(flowId)
            ?? throw new InvalidOperationException($"Flow {flowId} not found.");

        // O(1) dictionary lookup per tick; the manifest is immutable after startup.
        if (!flow.Manifest.Triggers.TryGetValue(triggerKey, out var trigger) || trigger.Type != TriggerType.Cron)
        {
            EngineLog.StaleScheduleRejected(_logger, flowId, triggerKey, jobId);
            return new FlowTriggerResult(null);
        }

        // Without an id: each call is a run of its own.
        var ctx = new TriggerContext
        {
            Flow = flow,
            Trigger = new Trigger(triggerKey, ScheduleTriggerType, null),
            JobId = jobId
        };

        return await TriggerAsync(ctx, ct).ConfigureAwait(false);
    }

    /// <summary>The timeout that the payload asks for in <c>runTimeoutSeconds</c>.</summary>
    /// <param name="triggerData">The payload, as JSON or as a dictionary.</param>
    /// <returns>The timeout; <see langword="null"/> when there is none, or something else than a positive whole number of seconds.</returns>
    /// <remarks>Must not throw: the payload is the caller's, and the run is already recorded when this is asked.</remarks>
    private static TimeSpan? ResolveTimeoutFromTriggerData(object? triggerData)
    {
        var value = triggerData switch
        {
            JsonElement { ValueKind: JsonValueKind.Object } json when JsonHalves.Clean(json).TryGetProperty("runTimeoutSeconds", out var property) => property,
            IDictionary<string, object?> map when map.TryGetValue("runTimeoutSeconds", out var entry) => entry,
            _ => null,
        };
        int? seconds = value switch
        {
            int whole => whole,
            long whole when whole <= int.MaxValue => (int)Math.Max(whole, 0),
            string text => ParseSeconds(text),
            // The raw text: GetString() throws for a text that is no valid Unicode.
            JsonElement { ValueKind: JsonValueKind.Number } json when json.TryGetInt32(out var whole) => whole,
            JsonElement { ValueKind: JsonValueKind.String } json => ParseSeconds(json.GetRawText().AsSpan().Trim('"')),
            _ => null,
        };
        return seconds > 0 ? TimeSpan.FromSeconds(seconds.Value) : null;

        static int? ParseSeconds(ReadOnlySpan<char> text)
            => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    private DateTimeOffset? ResolveTimeoutAtUtc(object? triggerData)
    {
        var timeout = ResolveTimeoutFromTriggerData(triggerData) ?? _runControlOptions.DefaultRunTimeout;
        var now = DateTimeOffset.UtcNow;

        // TimeSpan.MaxValue as "no limit": there is no such date.
        return timeout is { } length && length > TimeSpan.Zero && length < DateTimeOffset.MaxValue - now ? now + length : null;
    }

    private string? TryGetIdempotencyKey(IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null || string.IsNullOrWhiteSpace(_runControlOptions.IdempotencyHeaderName))
        {
            return null;
        }

        if (!headers.TryGetValue(_runControlOptions.IdempotencyHeaderName, out var value))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
