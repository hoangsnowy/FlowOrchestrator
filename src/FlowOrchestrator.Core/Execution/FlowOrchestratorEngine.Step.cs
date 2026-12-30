using System.Diagnostics;
using System.Runtime.ExceptionServices;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.Core.Execution;

/// <summary>
/// Per-step execution partial of <see cref="FlowOrchestratorEngine"/>:
/// <see cref="RunStepAsync"/>, <see cref="RetryStepAsync"/>, claim guards, control-store
/// termination check, handler dispatch, and dispatch-hint fan-out.
/// </summary>
internal sealed partial class FlowOrchestratorEngine
{
    /// <inheritdoc/>
    public async ValueTask<object?> RunStepAsync(IExecutionContext ctx, IFlowDefinition flow, IStepInstance step, CancellationToken ct = default)
    {
        using var activity = _observabilityOptions.EnableOpenTelemetry
            ? _telemetry.ActivitySource.StartActivity("flow.step", ActivityKind.Internal)
            : null;

        // Which manifest the run is executed from, and whether this process can run the step there. Everything below uses that flow.
        if (await AdmitAsync(ctx, flow, step).ConfigureAwait(false) is not { } message)
        {
            activity?.SetTag("flow.step.put_aside", true);
            return null;
        }

        (flow, step) = (message.Flow, message.Step);
        var (isRecheck, isRetry) = (message.IsRecheck, message.IsRetry);
        await EnsureTriggerDataAsync(ctx).ConfigureAwait(false);

        // IStepInstance is itself an IExecutionContext, so a handler can read the trigger payload off
        // the step. Runtimes that rebuild the step from a slim envelope (Service Bus, and the InMemory
        // runtime's delayed schedules, which no longer retain the payload for the whole delay — #189)
        // hand over a step without it; fill it from the context the engine just rehydrated so every
        // runtime presents the same step to the handler.
        step.TriggerData ??= ctx.TriggerData;
        step.TriggerHeaders ??= ctx.TriggerHeaders;
        _contextAccessor.CurrentContext = ctx;

        using var _scope = EngineLogScope.Begin(_logger, ctx.RunId, flow.Id, step.Key, attempt: null, flowName: flow.DisplayName(), stepType: step.Type);

        activity?.SetTag("flow.id", flow.Id.ToString());
        activity?.SetTag("flow.name", flow.DisplayName());
        activity?.SetTag("run.id", ctx.RunId.ToString());
        activity?.SetTag("step.key", step.Key);
        activity?.SetTag("step.type", step.Type);

        var queueDelayMs = Math.Max(0d, (DateTimeOffset.UtcNow - step.ScheduledTime).TotalMilliseconds);
        if (_observabilityOptions.EnableOpenTelemetry)
        {
            _telemetry.QueueDelayMs.Record(
                queueDelayMs,
                new KeyValuePair<string, object?>("flow_id", flow.Id.ToString()),
                new KeyValuePair<string, object?>("step_key", MetricStepKey.For(step.Key)));
        }

        try
        {
            // Mixed-version window (rolling deploy): a step dispatched by a replica running a newer
            // manifest can be delivered to a replica that has not restarted yet. Its manifest does not
            // contain the step, and before 2.0 the executor recorded it Skipped ("Step metadata not
            // found.") — a terminal row no later version could undo, which then cascade-skipped every
            // dependent and could close the run Skipped. Decide BEFORE the claim, so a hand-back leaves
            // nothing behind. Cost per step execution, independent of the run's size: one allocation-free
            // FindStep — a dictionary hit for a top-level key, O(key length) for a loop child — the same
            // lookup the executor repeats. The flow-store read happens only on the miss.
            if (message.Admission == Admission.Execute
                && flow.Manifest.Steps.FindStep(step.Key) is null
                && await TryHandBackStepUnknownToManifestAsync(ctx, flow, step, isRecheck, isRetry, message.ParkId).ConfigureAwait(false))
            {
                activity?.SetTag("flow.step.handed_back", true);
                return null;
            }

            if (message.Admission == Admission.ContinueOnly)
            {
                await ContinueAfterRedeliveryAsync(ctx, flow, step, isRecheck, isRetry).ConfigureAwait(false);
                return null;
            }

            // Execute-time claim guard (v1.22+). Atomic INSERT into FlowStepClaims; only the first
            // worker to call this for (runId, stepKey) wins, the rest exit silently. Critical for
            // at-least-once delivery models where one enqueued message can reach multiple
            // consumers (Service Bus topic-broadcast, redelivery after a worker timeout, etc.).
            // Pre-1.22 the claim was at schedule time which assumed 1:1 enqueue→execute — broken
            // under broadcast. Released by RetryStepAsync and the Pending re-schedule path so the
            // SAME step can claim again on a fresh attempt.
            //
            // 2.0 (RFC C1): with the lease keeper the claim is a lease that expires unless renewed, and a lease
            // whose worker died is taken over here — before, a worker killed mid-handler left a claim that made
            // every redelivery exit, and the run stayed Running for ever. Every write this attempt makes from
            // now on is fenced by the lease, so an attempt that lost it cannot overwrite its successor's work.
            // O(1) per step execution: one claim statement, one keeper insert.
            var (isClaimed, lease) = await ClaimAsync(ctx.RunId, step.Key, message.ParkId).ConfigureAwait(false);
            if (!isClaimed)
            {
                activity?.SetTag("flow.step.claim_lost", true);
                if (_observabilityOptions.EnableOpenTelemetry)
                {
                    _telemetry.StepClaimLostCounter.Add(
                        1,
                        new KeyValuePair<string, object?>("flow_id", flow.Id.ToString()),
                        new KeyValuePair<string, object?>("step_key", MetricStepKey.For(step.Key)));
                }

                await ContinueAfterRedeliveryAsync(ctx, flow, step, isRecheck, isRetry).ConfigureAwait(false);
                return null;
            }

            // Renewed until this attempt is over — the handler, its completion write and the continuation.
            using var leaseHandle = lease is null ? null : _leaseKeeper!.Track(lease);

            // From here until the start write succeeds the step is claimed with no status row. A failure
            // in that window must not leave it so: every later attempt would lose the claim and exit, and
            // the completion gate would count the key as in-flight work for ever (RFC 2.0 S1b). Release
            // the claim and the ledger row, then rethrow so the runtime retries the job — the step is back
            // to "ready, never dispatched", which recovery re-dispatches if the runtime gives up.
            string? controlStatus;
            try
            {
                if (isRetry && !isRecheck && message.Admission == Admission.Execute
                    && !await PrepareRetriedAttemptAsync(ctx, step.Key).ConfigureAwait(false))
                {
                    // The claim stays, as it does on every step that is over.
                    await ContinueAfterRedeliveryAsync(ctx, flow, step, isRecheck, isRetry).ConfigureAwait(false);
                    return null;
                }

                if (isRecheck && message.Admission == Admission.Execute && await IsRunningAsync(ctx.RunId, step.Key).ConfigureAwait(false))
                {
                    // Not waiting, as far as its row says. An operator may have retried it; then this message also finishes what the attempt before left undone, as
                    // that of the retry would, which comes too late or, when the queue refused it, not at all. But the step may as well be waiting still, when
                    // the worker of the last check died or could not write that down. So the attempt is not prepared like that of a retry, with a new deadline and wait.
                    (isRecheck, isRetry) = (false, true);
                }
                else if (lease is { Fence: > 1 } && !isRecheck && !isRetry && await IsRunningAsync(ctx.RunId, step.Key).ConfigureAwait(false))
                {
                    // The attempt before this one has not ended: its worker died, or an operator has retried the step and the message of the failed attempt comes first. A step that
                    // polls or waits has had an attempt before as well, but one that ended in good order. As above, this message finishes what the attempt before left undone, also
                    // when the step goes to sleep first: the mark goes with it. One point read, only for a message that a sweep, startup recovery or the queue has sent once more.
                    isRetry = true;
                    activity?.SetTag("flow.step.lease_taken_over", true);
                    EngineLog.StepLeaseTakenOver(_logger, step.Key, lease.Fence);
                }
                else if (isRecheck && !isRetry && lease is { Fence: > 2 } && string.Equals(step.Type, WaitForSignalHandler.StepTypeName, StringComparison.OrdinalIgnoreCase))
                {
                    // The message of a signal is made from the manifest and has no mark of a retry. A step that was not retried has had one attempt when its signal comes. More than that, and
                    // it may have been retried: whatever the attempt before left undone is finished with this one. Once too often does no harm. In a loop, that reads the rows of the
                    // iterations started so far, O(n) for each such end: after a retry, and for a wait that was looked at before its signal came, which is once in IndefiniteParkInterval.
                    isRetry = true;
                }

                controlStatus = await ResolveTerminationStatusAsync(ctx.RunId).ConfigureAwait(false);
                if (controlStatus is null && message.Admission == Admission.EndOnly)
                {
                    await ReleaseUnendedAsync(ctx, message, lease).ConfigureAwait(false);
                    return null;
                }
            }
            catch (Exception)
            {
                // Catch-all-and-rethrow: never swallowed, cancellation included.
                await ReleaseAfterFailedStartAsync(ctx.RunId, step.Key, lease, isToBeSentAgain: isRetry || isRecheck || IsSweptUpAfter(lease), isParked: message.ParkId is not null).ConfigureAwait(false);
                throw;
            }

            if (controlStatus is not null)
            {
                // The step may be over, and the run is to end all the same. But when this worker was held up, an operator's retry may have given the run a new deadline
                // since it looked; then the step, and the loop around it, belong to a run that goes on.
                if (!await RecordSkippedCurrentStepAsync(ctx, step, controlStatus, lease).ConfigureAwait(false)
                    && await ResolveTerminationStatusAsync(ctx.RunId).ConfigureAwait(false) is null)
                {
                    if (message.Admission == Admission.EndOnly)
                    {
                        // This host may lack the version that the run is pinned to, and must not go on with it on another one. The message comes again and is admitted anew.
                        // Only when the step is over: else the worker that has it now sees to it, and this would be a second message for a step that polls. One point read.
                        if (await IsRecordedTerminalAsync(ctx.RunId, step.Key).ConfigureAwait(false))
                        {
                            await HandBackAsync(ctx, message with { ParkId = null }, (message.Flow as PinnedFlowDefinition)?.ManifestHash, UnreadablePinDelay).ConfigureAwait(false);
                        }

                        return null;
                    }

                    await EndRefusedAttemptAsync(ctx, flow, step, lease!, isRetry, activity).ConfigureAwait(false);
                    return null;
                }

                await AbandonEnclosingLoopsAsync(ctx, step, controlStatus).ConfigureAwait(false);
                await TryCompleteRunAsync(ctx.RunId, controlStatus).ConfigureAwait(false);
                return null;
            }

            // No IOutputsRepository.SaveStepInputAsync here: DefaultStepExecutor writes the same
            // "{key}:input" row after resolving expressions, so this write only ever persisted the
            // unresolved inputs to be overwritten a moment later — one wasted MERGE and serialisation
            // per step (#189). The unresolved form is still recorded, on FlowSteps.InputJson below.
            //
            // Before 2.0 a failed start write was only logged and the handler ran anyway: the completion
            // UPDATE then matched no row, and the claim with no status row stranded the run (S1b).
            var hasStarted = false;
            var isRefused = false;
            try
            {
                var inputJson = SafeSerialize(step.Inputs);
                if (lease is null)
                {
                    await _runStore.RecordStepStartAsync(ctx.RunId, step.Key, step.Type, inputJson, ctx.JobId, _serverId).ConfigureAwait(false);
                }
                else
                {
                    // Refused when another worker has the step, or when it is over: this one was held up for longer than its lease lasts, a late message of a
                    // child settled the loop that is being retried, or a retry whose answer was lost has taken itself back.
                    isRefused = !await _runStore.TryRecordLeasedStepStartAsync(lease, step.Type, inputJson, ctx.JobId, _serverId).ConfigureAwait(false);
                }

                hasStarted = !isRefused;
                if (hasStarted && (message.ParkId is not null || message.HasParks))
                {
                    // Not before the row is there: until then the park is what brings the step back when this fails.
                    await _pinStore!.ClearParkAsync(ctx.RunId, step.Key, lease).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                // Catch-all-and-rethrow, as above: logged, released, never swallowed.
                EngineLog.StepStartTrackingFailed(_logger, ex);
                await ReleaseAfterFailedStartAsync(
                    ctx.RunId, step.Key, lease, isToBeSentAgain: hasStarted || isRetry || isRecheck || IsSweptUpAfter(lease), isParked: message.ParkId is not null && !hasStarted).ConfigureAwait(false);
                throw;
            }

            if (isRefused)
            {
                await EndRefusedAttemptAsync(ctx, flow, step, lease!, isRetry, activity).ConfigureAwait(false);
                return null;
            }

            EngineLog.StepStarted(_logger, step.Key);
            var stepExecutionStart = Stopwatch.GetTimestamp();
            IStepResult result;
            Exception? handlerException = null;
            try
            {
                result = await _stepExecutor.ExecuteAsync(ctx, flow, step).ConfigureAwait(false);

                // A renewal already found the lease taken over: the step's new owner writes its output. The
                // fenced completion below rejects this attempt in any case; skipping the output write keeps
                // it from overwriting the new owner's output in the window before that.
                if (leaseHandle is { IsLost: true })
                {
                    EngineLog.StepLeaseLost(_logger, step.Key, lease!.Fence);
                    activity?.SetTag("flow.step.lease_lost", true);
                    return null;
                }

                if (result.Status == StepStatus.Running && flow.Manifest.Steps.FindStep(step.Key) is not IScopedStep)
                {
                    // Only its iterations end a step that says so. Nothing would end this one, and neither a cancel nor a timeout could close the run.
                    result = new StepResult { Key = step.Key, Status = StepStatus.Failed, Result = result.Result, FailedReason = RunningIsForLoops };
                }

                if (!await TrySaveOutputAsync(ctx, flow, step, result, lease).ConfigureAwait(false))
                {
                    // The handler has done its work, and the storage is away: that is no reason to fail the step and skip what follows. As when the completion below cannot
                    // be recorded, the step runs again once its lease has expired.
                    return null;
                }
            }
            catch (StepNotRunException ex)
            {
                // As when the start could not be recorded, a moment ago: the runtime delivers the message again, or else the sweep of unsent dispatches sends the step.
                EngineLog.StepStartTrackingFailed(_logger, ex.Cause);
                var isSignalWait = string.Equals(step.Type, WaitForSignalHandler.StepTypeName, StringComparison.OrdinalIgnoreCase);
                await PutBackAsync(ctx.RunId, step.Key, lease, staysRunning: isRetry && !isRecheck && (message.IsRetry || message.IsRecheck || !isSignalWait)).ConfigureAwait(false);
                ExceptionDispatchInfo.Throw(ex.Cause);
                throw;
            }
            // Handler boundary: any exception (including OperationCanceledException) is captured
            // and converted to a Failed StepResult. Step execution must never propagate exceptions
            // out of RunStepAsync — the engine catches everything and persists the failure.
            catch (Exception ex)
            {
                handlerException = ex;
                EngineLog.StepExecutionFailed(_logger, ex, step.Key);
                result = new StepResult
                {
                    Key = step.Key,
                    Status = StepStatus.Failed,
                    FailedReason = ex.ToString(),
                    ReThrow = false
                };
            }

            // Mark the step activity as Error so APMs treat the span as a failure even when
            // the handler exception is swallowed and translated into a Failed StepResult.
            if (result.Status == StepStatus.Failed)
            {
                if (handlerException is not null)
                {
                    activity?.RecordError(handlerException);
                }
                else
                {
                    EngineLog.StepReturnedFailure(_logger, step.Key, result.FailedReason);
                    activity?.SetStatus(ActivityStatusCode.Error, result.FailedReason);
                }
            }

            // A Running result under the graph runtime is a scoped step parked on its LoopBarrier —
            // not a completion. RecordStepStartAsync already stamped the row Running, so skipping the
            // completion write keeps CompletedAt null until the barrier settles the step for real
            // (the settle pass writes Succeeded + the loop output). The barrier reads the iteration
            // count from IOutputsRepository (SaveStepOutputAsync above), not from this row.
            var isBarrierParked = result.Status == StepStatus.Running;
            if (!isBarrierParked)
            {
                var recorded = true;
                try
                {
                    recorded = await RecordCompletionAsync(ctx.RunId, step.Key, lease, result).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The completion is not durable. With a lease, the step stays Running under a lease that
                    // stops being renewed once this attempt is over, so the expired-lease sweep runs it again
                    // (RFC 2.0 S3) instead of the run waiting on it for ever.
                    EngineLog.StepCompletionTrackingFailed(_logger, ex);

                    // Nothing may follow from an outcome that is not recorded: the attempt that runs the step again would find
                    // loops settled and steps skipped on account of this one. Unless only the answer was lost: ask. When that
                    // fails as well, the message is delivered again and ContinueAfterRedeliveryAsync asks.
                    var isNoOutage = !StorageOutage.IsTransient(ex);
                    if ((lease is not null || isNoOutage) && !IsInFlight(result.Status) && !await IsRecordedTerminalAsync(ctx.RunId, step.Key).ConfigureAwait(false))
                    {
                        // No outage: the same write would be refused each time that the step runs again.
                        var instead = isNoOutage ? await RecordRefusedCompletionAsync(ctx.RunId, step.Key, lease, result, activity).ConfigureAwait(false) : null;
                        if (instead is not null)
                        {
                            (result, recorded) = instead.Value;
                        }
                        else if (lease is not null)
                        {
                            return null;
                        }
                    }
                }

                if (!recorded)
                {
                    // Another worker took the expired lease over and owns the step now: its attempt records the
                    // outcome and runs the continuation. Doing either here would race it.
                    EngineLog.StepLeaseLost(_logger, step.Key, lease!.Fence);
                    activity?.SetTag("flow.step.lease_lost", true);
                    return null;
                }
            }
            else if (lease is not null)
            {
                // Parked on its loop barrier: the handler has returned and nothing renews the lease any more, yet
                // the step must not be run again (that would fan the loop out a second time). Make it permanent;
                // the barrier settle records the step's terminal status.
                try
                {
                    if (!await _runtimeStore.PinStepLeaseAsync(lease).ConfigureAwait(false))
                    {
                        EngineLog.StepLeaseLost(_logger, step.Key, lease.Fence);
                        activity?.SetTag("flow.step.lease_lost", true);
                        return null;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    EngineLog.StepLeasePinFailed(_logger, ex, step.Key);
                }
            }

            if (result.Status is StepStatus.Succeeded or StepStatus.Skipped)
            {
                EngineLog.StepCompleted(_logger, step.Key, result.Status);
            }

            var stepExecutionMs = Stopwatch.GetElapsedTime(stepExecutionStart).TotalMilliseconds;
            if (_observabilityOptions.EnableOpenTelemetry)
            {
                _telemetry.StepDurationMs.Record(
                    stepExecutionMs,
                    new KeyValuePair<string, object?>("flow_id", flow.Id.ToString()),
                    new KeyValuePair<string, object?>("step_key", MetricStepKey.For(step.Key)),
                    new KeyValuePair<string, object?>("status", result.Status.ToString()));

                _telemetry.StepCompletedCounter.Add(
                    1,
                    new KeyValuePair<string, object?>("flow_id", flow.Id.ToString()),
                    new KeyValuePair<string, object?>("status", result.Status.ToString()));
            }

            // Pending / Running are non-terminal — only publish step.completed for terminal statuses.
            if (result.Status is not (StepStatus.Pending or StepStatus.Running))
            {
                await _announcer.PublishAsync(new StepCompletedEvent
                {
                    RunId = ctx.RunId,
                    StepKey = step.Key,
                    Status = result.Status.ToString(),
                    FailedReason = result.Status == StepStatus.Failed ? result.FailedReason : null
                }, ct).ConfigureAwait(false);
            }

            if (result.Status == StepStatus.Pending)
            {
                // A step returning Pending means a poll iteration completed without satisfying the
                // condition — count it so operators can see how aggressive a flow's polling is.
                if (_observabilityOptions.EnableOpenTelemetry)
                {
                    _telemetry.StepPollAttemptsCounter.Add(
                        1,
                        new KeyValuePair<string, object?>("flow_id", flow.Id.ToString()),
                        new KeyValuePair<string, object?>("step_key", MetricStepKey.For(step.Key)));
                }

                var controlAfterPending = await ResolveTerminationStatusAsync(ctx.RunId).ConfigureAwait(false);
                if (controlAfterPending is not null)
                {
                    // The run was terminated while this poll iteration was executing — i.e. the
                    // cancel/timeout landed after the entry gate but before the handler returned,
                    // which for a WaitForSignal or a polling step is the whole fetch duration.
                    // Returning here without a reschedule strands the step in Pending with a live
                    // dispatch row and nothing queued, and a Pending step keeps HasInFlightWorkAsync
                    // true forever, so neither TryCompleteRunAsync below nor the periodic timeout
                    // sweep could ever close the run again (only a host restart would). Record the
                    // same Skipped outcome the entry gate produces — the step row already exists, so
                    // this is a completion write rather than a start+complete pair.
                    try
                    {
                        if (lease is not null)
                        {
                            await _runtimeStore.TryRecordLeasedStepCompleteAsync(
                                lease,
                                StepStatus.Skipped.ToString(),
                                null,
                                $"Run is {controlAfterPending}.").ConfigureAwait(false);
                        }
                        else
                        {
                            await _runStore.RecordStepCompleteAsync(
                                ctx.RunId,
                                step.Key,
                                StepStatus.Skipped.ToString(),
                                null,
                                $"Run is {controlAfterPending}.").ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        EngineLog.StepSkipTrackingFailed(_logger, ex, step.Key);
                    }

                    await AbandonEnclosingLoopsAsync(ctx, step, controlAfterPending).ConfigureAwait(false);
                    await TryCompleteRunAsync(ctx.RunId, controlAfterPending).ConfigureAwait(false);
                    return result.Result;
                }

                var retryDelay = result.DelayNextStep ?? TimeSpan.FromSeconds(10);

                // Hand the step from "claimed by this invocation" to "queued for the next attempt"
                // with the dispatch ledger continuously covering it. Order matters (#190, race 2):
                //   1. RenewDispatchAsync    — this attempt's FlowStepDispatches row becomes that of the next one, claim still held
                //   2. ReleaseStepClaimAsync — the next attempt (safety net or signal resume) may claim
                //   3. dispatch              — hand the next attempt to the runtime
                // Pre-1.22 only the dispatch was released; the claim leaked across attempts and a
                // Pending poll silently no-op'd (the v2-runtime-claim-leak known issue). Up to v1.32
                // the claim was released BEFORE the ledger row was re-recorded, so for a moment the
                // step was neither claimed nor reserved. Reserving first means it never is. Up to 2.1 the row was
                // deleted and written anew: a loop that was still starting its iterations sent the step once more in between.
                // Releasing the claim last of all is NOT safe — a fast dispatcher can fire the scheduled
                // attempt before the release, and then it is that attempt that loses the claim.
                //
                // Step 1 runs while the claim is held, so a storage fault in it must not leave
                // it held: the runtime's retry of this job would lose TryClaimStepAsync and exit, recovery
                // skips a Pending step as in-flight, a signal nudge would lose the claim too — the step
                // would never run again. On failure, release the claim, re-assert the ledger, rethrow.
                bool reserved;
                var dispatchToken = Guid.NewGuid();
                try
                {
                    if (message.MayBeParked)
                    {
                        // A host that cannot run the step may have parked it between this delivery's look at the run and its claim. Nobody can
                        // while the claim is held, so after this no park is left that would start a second chain of polls.
                        await _pinStore!.ClearParkAsync(ctx.RunId, step.Key, lease).ConfigureAwait(false);
                    }

                    reserved = await _runStore.RenewDispatchAsync(ctx.RunId, step.Key, dispatchToken, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Catch-all-and-rethrow, as on the dispatch failure below: never swallowed.
                    await ReleaseClaimAfterFailedHandOffAsync(ctx.RunId, step.Key, lease).ConfigureAwait(false);
                    await ReassertDispatchAfterFailedRescheduleAsync(ctx.RunId, step.Key).ConfigureAwait(false);
                    throw;
                }

                if (!reserved)
                {
                    // Only with a store that renews the row in two calls: another party (recovery, a loop) recorded it in between.
                    // Its job may already have run and lost the claim this invocation still holds, so
                    // skipping the reschedule here could leave the step unclaimed with nothing queued —
                    // and recovery skips keys that already carry a dispatch row. Dispatch anyway: a
                    // duplicate attempt is absorbed by the execution claim, a missing one strands the step.
                    EngineLog.PendingRescheduleLedgerTaken(_logger, step.Key);
                }

                await ReleaseClaimAsync(ctx.RunId, step.Key, lease).ConfigureAwait(false);

                // Reschedule the poll. If the dispatcher throws (transient queue/broker error)
                // after the claim was released, the step must not be left status Pending, unclaimed
                // and unscheduled — stranded until a host restart, and even then the recovery service
                // treats a Pending step as in-flight and never re-enqueues it. The ledger row reserved
                // above normally survives the throw; ReassertDispatchAfterFailedRescheduleAsync is
                // idempotent and re-asserts it anyway, so the dispatch-ledger invariant (a non-terminal
                // step is always either claimed, dispatched, or has queued work) holds and the
                // runtime's own job-retry can drive the next attempt. The claim deliberately stays
                // released so that retried attempt can re-claim.
                try
                {
                    step.Inputs[RecheckInput] = true;
                    if (isRetry)
                    {
                        step.Inputs[RetryInput] = true;
                    }

                    // Refused, the step keeps its row for the sweep, which may be sending it already when the queue took minutes over it.
                    var (next, delay) = await NextLookAsync(ctx, flow, step, retryDelay).ConfigureAwait(false);
                    await DispatchReservedStepAsync(ctx, flow, next, delay, reserved ? dispatchToken : null, keepsReservation: true).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Catch-all-and-rethrow: every failure mode (including OperationCanceledException)
                    // must re-assert the ledger before propagating; the exception is never swallowed.
                    await ReassertDispatchAfterFailedRescheduleAsync(ctx.RunId, step.Key).ConfigureAwait(false);
                    throw;
                }

                if (isRetry && !isRecheck)
                {
                    try
                    {
                        await FinishEarlierAttemptAsync(ctx, flow, step, StepStatus.Pending).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Not worth another poll: the message just scheduled carries the mark, and does it when it arrives. Unless it has been and gone, and left it to this one.
                        EngineLog.FinishEarlierAttemptFailed(_logger, ex, step.Key, ctx.RunId);
                        if (await HasEndedSinceAsync(ctx.RunId, step.Key).ConfigureAwait(false))
                        {
                            if (message is not { IsRecheck: true, IsRetry: false })
                            {
                                throw;
                            }

                            // A check from before the retry. It would come back as one, with nothing to finish: another message has to say so. With the inputs of the
                            // manifest: when an operator has retried the step once more by then, it may be the one that runs it. Lost when the queue refuses it as well.
                            var toFinish = new StepInstance(step.Key, step.Type)
                            {
                                RunId = ctx.RunId,
                                ScheduledTime = DateTimeOffset.UtcNow,
                                Inputs = new Dictionary<string, object?>(flow.Manifest.Steps.FindStep(step.Key)?.Inputs ?? new Dictionary<string, object?>()) { [RetryInput] = true }
                            };
                            await HandOverAsync(ctx, flow, toFinish, delay: null).ConfigureAwait(false);
                        }
                    }
                }

                return result.Result;
            }

            // Dispatch dynamic child steps declared by the handler (e.g. ForEach iterations).
            // Validation: hints must NOT target static DAG steps — only dynamic fan-out is allowed.
            if (result.DispatchHint?.Spawn is { Count: > 0 } hintChildren)
            {
                foreach (var child in hintChildren)
                {
                    // Reject hints that target a STATIC DAG step (one the planner dispatches on
                    // its own) — but NOT loop fan-out children. A ForEach child key carries a
                    // runtime iteration index ("{loop}.{index}.{child}"); StepCollection.FindStep
                    // deliberately resolves such keys to the loop's template child, so without the
                    // IsDynamicFanOutKey exemption this guard threw on every legitimate iteration,
                    // leaving the loop step Succeeded while its children were never dispatched and
                    // the downstream step never ran (the run hung forever).
                    if (!IsDynamicFanOutKey(child.StepKey) && flow.Manifest.Steps.FindStep(child.StepKey) is not null)
                    {
                        throw new InvalidOperationException(
                            $"DispatchHint targeted static DAG step '{child.StepKey}'. " +
                            "Hints are reserved for dynamic fan-out. Use runAfter for static dependencies.");
                    }

                    var childStep = new StepInstance(child.StepKey, child.StepType)
                    {
                        RunId = ctx.RunId,
                        PrincipalId = ctx.PrincipalId,
                        TriggerData = ctx.TriggerData,
                        TriggerHeaders = ctx.TriggerHeaders,
                        ScheduledTime = DateTimeOffset.UtcNow + (child.Delay ?? TimeSpan.Zero),
                        Inputs = new Dictionary<string, object?>(child.Inputs)
                    };

                    await TryScheduleStepAsync(ctx, flow, childStep, child.Delay).ConfigureAwait(false);
                }
            }

            // Any other message can win the step that an operator retried, or whose worker died, also the one of the attempt before.
            // A poll or a signal runs the step again as well, and its message says so. O(1), no store call.
            if (isRetry || (lease is { Fence: > 1 } && !isRecheck))
            {
                // The attempt before this one may have stopped half way through starting iterations or recording skips, also while
                // an operator's retry was being accepted, and has nothing to finish any more. Here and not when the retry is
                // accepted: when this fails, the message is delivered again.
                await CompleteFanOutsAsync(ctx, flow, step.Key, includeStep: false).ConfigureAwait(false);
                var written = await CollectRowsWrittenFromAsync(flow, ctx.RunId, step.Key).ConfigureAwait(false);
                await RunGraphContinuationAsync(ctx, flow, step, result, written, redelivered: true, holdsSlot: true).ConfigureAwait(false);
            }
            else
            {
                await RunGraphContinuationAsync(ctx, flow, step, result).ConfigureAwait(false);
            }

            if (result.ReThrow)
            {
                throw new InvalidOperationException(result.FailedReason ?? "Step execution requested rethrow.");
            }

            return result.Result;
        }
        catch (Exception ex)
        {
            // Engine-level failure outside the handler (storage, dispatch, continuation). The
            // inner catch already recorded handler exceptions; this guards everything else.
            activity?.RecordError(ex);
            throw;
        }
        finally
        {
            _contextAccessor.CurrentContext = null;
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="stepKey"/> is a dynamic loop
    /// fan-out child — i.e. it carries a runtime iteration-index segment shaped
    /// <c>{loopKey}.{index}.{childKey}</c>. Such keys are produced by
    /// <see cref="ForEachStepHandler"/> and must NOT trip the static-DAG dispatch-hint guard,
    /// even though <see cref="Abstractions.StepCollection.FindStep"/> resolves them to the
    /// loop's template child. A key qualifies when any segment after the first parses as a
    /// non-negative integer; the first segment is always the loop step's own (non-numeric) key.
    /// </summary>
    private static bool IsDynamicFanOutKey(string stepKey)
    {
        var segments = stepKey.Split('.', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 1; i < segments.Length; i++)
        {
            if (int.TryParse(segments[i], out var index) && index >= 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc/>
    public async ValueTask<object?> RetryStepAsync(Guid flowId, Guid runId, string stepKey, CancellationToken ct = default)
    {
        using var _scope = EngineLogScope.Begin(_logger, runId, flowId, stepKey);

        // Span the retry dispatch separately from the eventual flow.step that runs the
        // re-executed handler. Tags help operators correlate retry storms with run state.
        using var activity = _observabilityOptions.EnableOpenTelemetry
            ? _telemetry.ActivitySource.StartActivity("flow.step.retry", ActivityKind.Internal)
            : null;
        activity?.SetTag("flow.id", flowId.ToString());
        activity?.SetTag("run.id", runId.ToString());
        activity?.SetTag("step.key", stepKey);

        var registered = _flows.Find(flowId)
            ?? throw new InvalidOperationException($"Flow {flowId} not found.");

        // The version the run is on: a step that a deploy removed can still be retried in a pinned run, with the inputs it had.
        if ((await ResolveManifestAsync(runId, registered).ConfigureAwait(false)).Flow is not { } flow)
        {
            activity?.SetTag("flow.step.retry.outcome", nameof(StepRetryOutcome.ManifestUnavailable));
            return new StepRetryResult(runId, stepKey, StepRetryOutcome.ManifestUnavailable);
        }

        var stepMeta = flow.Manifest.Steps.FindStep(stepKey)
            ?? throw new InvalidOperationException($"Step '{stepKey}' not found in flow manifest.");

        // Only a Failed step can be retried (RFC 2.0 S4). This read is a cheap early answer so a retry of a
        // step that is not Failed has no side effect at all (no deadline refresh, no event); it is stale by
        // nature, and the store's conditional reset below is what actually decides.
        var current = await _runStore.GetStepAsync(runId, stepKey).ConfigureAwait(false);
        if (!string.Equals(current?.Status, nameof(StepStatus.Failed), StringComparison.Ordinal))
        {
            activity?.SetTag("flow.step.retry.outcome", nameof(StepRetryOutcome.NotFailed));
            return new StepRetryResult(runId, stepKey, StepRetryOutcome.NotFailed);
        }

        // Cancellation is honoured up to the durable reset and never after it.
        ct.ThrowIfCancellationRequested();

        var ctx = new ExecutionContext { RunId = runId };
        ctx.TriggerData = await _outputsRepository.GetTriggerDataAsync(runId).ConfigureAwait(false);
        ctx.TriggerHeaders = await _outputsRepository.GetTriggerHeadersAsync(runId).ConfigureAwait(false);

        // Give the run a fresh execution window BEFORE anything else observes it as active again.
        // Without this, a step retried after the run's timeout deadline lapsed (or after the run was
        // latched TimedOut) would be immediately skipped by the termination gate in RunStepAsync — the
        // handler would never run. The refreshed deadline reuses trigger-time resolution so it still
        // honours the runaway-loop bound. Refreshing first also closes a window against the periodic
        // timeout sweep: RetryStepAsync below puts the run back into Running, and a sweep landing
        // between that write and this refresh would still see a latched terminal verdict.
        var refreshedDeadline = ResolveTimeoutAtUtc(ctx.TriggerData);
        await _runControlStore.ExtendDeadlineAsync(runId, refreshedDeadline).ConfigureAwait(false);

        // The compare-and-swap: Failed → Running, claim cleared, dispatch recorded, in one transaction. Of two
        // concurrent retries that both passed the read above, exactly one gets true here; the other
        // changes nothing. Before 2.0 the reset was unconditional, so the second retry deleted the first
        // one's claim and the handler ran twice at once.
        //
        // The same transaction clears the skips that followed from the failure (StepSkipReasons.PrerequisitesUnmet):
        // they would keep the planner from evaluating those steps again after the retry succeeds, and a worker that
        // saw the step reset but not them would complete the run without them.
        StepRetryReset reset;
        var dispatchToken = Guid.NewGuid();
        try
        {
            reset = await _runStore.TryRetryStepAsync(
                new StepRetry(runId, stepKey) { Dependents = ComputeTransitiveDescendants(flow, stepKey), DispatchToken = dispatchToken }).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Catch-all-and-rethrow: never swallowed.
            await UndoHalfDoneRetryAsync(ctx, flow, stepKey, current!).ConfigureAwait(false);
            throw;
        }

        if (reset == StepRetryReset.NotFailed)
        {
            activity?.SetTag("flow.step.retry.outcome", nameof(StepRetryOutcome.Conflict));
            return new StepRetryResult(runId, stepKey, StepRetryOutcome.Conflict);
        }

        // Durable from here on: nothing below takes the caller's token, so a caller that goes away (an HTTP
        // request whose client disconnected) cannot leave the step reset but never dispatched.
        activity?.SetTag("flow.step.retry.outcome", nameof(StepRetryOutcome.Accepted));
        if (_observabilityOptions.EnableOpenTelemetry)
        {
            _telemetry.StepRetriesCounter.Add(
                1,
                new KeyValuePair<string, object?>("flow_id", flowId.ToString()),
                new KeyValuePair<string, object?>("step_key", MetricStepKey.For(stepKey)));
        }

        await _announcer.PublishAsync(new StepRetriedEvent
        {
            RunId = runId,
            StepKey = stepKey
        }, CancellationToken.None).ConfigureAwait(false);

        var step = new StepInstance(stepKey, stepMeta.Type)
        {
            RunId = runId,
            TriggerData = ctx.TriggerData,
            TriggerHeaders = ctx.TriggerHeaders,
            ScheduledTime = DateTimeOffset.UtcNow,
            Inputs = new Dictionary<string, object?>(stepMeta.Inputs) { [RetryInput] = true }
        };

        // Dispatched through the runtime like every other attempt, never executed on the caller's thread:
        // before 2.0 the dashboard ran the handler inside the HTTP request while answering "retry enqueued".
        // The reset recorded the dispatch, so the retry is durable like any other step that is due: when the hand-off
        // fails, or this process dies right here, the unsent-dispatch sweep sends the step. It is not put back to
        // Failed then. The runtime may have accepted a message although it reported a failure, and a second retry
        // would run the step beside it.
        var isSweptUp = reset == StepRetryReset.ResetAndRecorded && _runControlOptions.UnsentDispatchTimeout > TimeSpan.Zero;
        try
        {
            await DisarmUndeliveredSignalWaiterAsync(runId, stepKey).ConfigureAwait(false);
            await DispatchReservedStepAsync(ctx, flow, step, delay: null, dispatchToken, keepsReservation: isSweptUp).ConfigureAwait(false);
        }
        catch (Exception ex) when (isSweptUp)
        {
            // Any failure, cancellation included: no token was passed, so it is the adapter's own.
            EngineLog.RetrySentLater(_logger, ex, stepKey, runId);
        }
        catch (Exception)
        {
            // Catch-all-and-rethrow: put the step back to Failed so the operator can retry it again, rather
            // than leave it Running with nothing queued. Never swallowed.
            await RestoreFailedAfterUndispatchedRetryAsync(ctx, flow, stepKey, current!).ConfigureAwait(false);
            throw;
        }

        return new StepRetryResult(runId, stepKey, StepRetryOutcome.Accepted);
    }

    /// <summary>
    /// Removes the signal waiter of a step being retried when no signal was ever delivered to it, so the
    /// retried <c>WaitForSignal</c> attempt registers a fresh wait instead of re-reading the expired one.
    /// </summary>
    /// <param name="runId">The run owning the retried step.</param>
    /// <param name="stepKey">Runtime key of the retried step.</param>
    /// <remarks>
    /// <para>
    /// <see cref="WaitForSignalHandler"/> leaves an expired waiter in place as a tombstone so a stale
    /// re-invocation fails again instead of re-parking. That is right for a stray delivery, but a manual
    /// retry IS a request to wait again: without this, the retried attempt hit the tombstone on its first
    /// invocation and failed with the same "not received within Ns", so a timed-out wait could never be
    /// retried. Only a step can be retried that is <see cref="StepStatus.Failed"/>, so its wait is over
    /// either way; a waiter that did receive its payload is kept, so a retry of a step that failed after
    /// delivery succeeds with that payload.
    /// </para>
    /// <para>
    /// Runs after the durable reset with <see cref="CancellationToken.None"/>. One point read (and at most
    /// one delete) per manual retry, for every step type: cheaper and more robust than recognising which
    /// handlers park on a signal. A no-op when no <see cref="IFlowSignalStore"/> is registered.
    /// </para>
    /// </remarks>
    private async Task DisarmUndeliveredSignalWaiterAsync(Guid runId, string stepKey)
    {
        if (_signalStore is null)
        {
            return;
        }

        var waiter = await _signalStore.GetWaiterAsync(runId, stepKey, CancellationToken.None).ConfigureAwait(false);
        if (waiter is { DeliveredAt: null })
        {
            await _signalStore.RemoveWaiterAsync(runId, stepKey, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Cleans up after the reset of a retry threw: puts the step back to <see cref="StepStatus.Failed"/> when it was left
    /// <see cref="StepStatus.Running"/> with nobody to run it, and continues the run from its failure.
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="flow">The flow owning the run.</param>
    /// <param name="stepKey">The step that was to be retried.</param>
    /// <param name="previous">The step row as read before the reset.</param>
    /// <remarks>
    /// With the built-in stores either nothing has changed, or everything has and only the answer was lost: then the step has a
    /// ledger row, and the unsent-dispatch sweep sends it. A store that uses the default
    /// <see cref="IFlowRunStore.TryRetryStepAsync"/> can stop half way, with the run open and the skips after the step cleared.
    /// A step that is still Failed is left to whoever is continuing the run from it: doing that here as well could take the next step
    /// from that worker, and nobody repeats this when it fails. Three point reads, on the failure path only.
    /// </remarks>
    private async Task UndoHalfDoneRetryAsync(IExecutionContext ctx, IFlowDefinition flow, string stepKey, FlowStepRecord previous)
    {
        try
        {
            var rows = await _runtimeStore.GetStepStatusesAsync(ctx.RunId, [stepKey]).ConfigureAwait(false);
            if (!rows.TryGetValue(stepKey, out var status) || status != StepStatus.Running
                || await _runStore.IsStepDispatchedAsync(ctx.RunId, stepKey).ConfigureAwait(false)
                || await _runtimeStore.IsStepClaimedAsync(ctx.RunId, stepKey).ConfigureAwait(false))
            {
                return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EngineLog.RetryRestoreFailed(_logger, ex, stepKey);
            return;
        }

        await RestoreFailedAfterUndispatchedRetryAsync(ctx, flow, stepKey, previous).ConfigureAwait(false);
    }

    /// <summary>
    /// Best-effort undo of an accepted retry whose dispatch threw: moves the step back from
    /// <see cref="StepStatus.Running"/> to <see cref="StepStatus.Failed"/> with its previous output and error,
    /// then continues the run from that failure, which skips the steps after it again and closes the run.
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="flow">The flow owning the run.</param>
    /// <param name="stepKey">The retried step.</param>
    /// <param name="previous">The step row as read before the reset.</param>
    /// <remarks>
    /// Runs on the failure path only and swallows its own failure (logged): the caller rethrows the dispatch
    /// exception. The conditional write means a step that a duplicate delivery already finished is left alone.
    /// </remarks>
    private async Task RestoreFailedAfterUndispatchedRetryAsync(IExecutionContext ctx, IFlowDefinition flow, string stepKey, FlowStepRecord previous)
    {
        try
        {
            if (!await _runStore.TryCompleteRunningStepAsync(
                    ctx.RunId, stepKey, nameof(StepStatus.Failed), previous.OutputJson, previous.ErrorMessage).ConfigureAwait(false))
            {
                return;
            }

            var step = new StepInstance(stepKey, previous.StepType) { RunId = ctx.RunId };
            await RunGraphContinuationAsync(
                ctx, flow, step, new StepResult { Key = stepKey, Status = StepStatus.Failed }, redelivered: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EngineLog.RetryRestoreFailed(_logger, ex, stepKey);
        }
    }

    /// <summary>
    /// Prepares the first execution of a step that an operator retried, when its message comes late: from the sweep, because it could
    /// not be sent at once, or after a long time in the queue.
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="stepKey">The step, claimed by this worker.</param>
    /// <remarks>
    /// <see cref="RetryStepAsync"/> gives the run a new deadline and removes the expired wait of a <c>WaitForSignal</c>, but the deadline
    /// may have passed again, and the process may have ended before the wait was removed. The step would be skipped as timed out, after
    /// which it can no longer be retried, or fail at once. A cancel is left alone. Only while the step is as the reset left it, Running
    /// and with the message of an earlier attempt on its row: an attempt whose worker died has used its time, and has a wait of its own.
    /// Two or three point reads, for the first message of a retry only.
    /// </remarks>
    /// <returns>
    /// <see langword="false"/> when the step is over and must not be started again: a retried loop whose iterations had all ended was settled by a late
    /// message of one of them, and the run may have ended with it.
    /// </returns>
    private async Task<bool> PrepareRetriedAttemptAsync(IExecutionContext ctx, string stepKey)
    {
        var row = await _runStore.GetStepAsync(ctx.RunId, stepKey).ConfigureAwait(false);
        if (Enum.TryParse<StepStatus>(row?.Status, out var status) && !IsInFlight(status))
        {
            return false;
        }

        if (!string.Equals(row?.Status, nameof(StepStatus.Running), StringComparison.Ordinal)
            || (ctx.JobId is not null && string.Equals(row!.JobId, ctx.JobId, StringComparison.Ordinal)))
        {
            return true;
        }

        await DisarmUndeliveredSignalWaiterAsync(ctx.RunId, stepKey).ConfigureAwait(false);
        var control = await _runControlStore.GetRunControlAsync(ctx.RunId).ConfigureAwait(false);
        if (control is null)
        {
            return true;
        }

        // The store sets CancelRequested for a timeout as well, and keeps a cancel by the user when the deadline is extended.
        var isTimeUp = control.TimedOutAtUtc is not null || (!control.CancelRequested && control.TimeoutAtUtc <= DateTimeOffset.UtcNow);
        if (isTimeUp)
        {
            await _runControlStore.ExtendDeadlineAsync(ctx.RunId, ResolveTimeoutAtUtc(ctx.TriggerData)).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Returns the transitive set of top-level step keys whose <c>RunAfter</c> chain
    /// (re)leads back to <paramref name="rootStepKey"/>. Used by <see cref="RetryStepAsync"/>
    /// to identify the dependents whose cascade-skip records must be cleared so the post-retry
    /// continuation can re-evaluate them. Scoped/loop child steps are intentionally
    /// ignored — only the top-level manifest is walked.
    /// </summary>
    private static IReadOnlyCollection<string> ComputeTransitiveDescendants(IFlowDefinition flow, string rootStepKey)
    {
        var descendants = new HashSet<string>(StringComparer.Ordinal);
        var frontier = new Queue<string>();
        frontier.Enqueue(rootStepKey);

        while (frontier.Count > 0)
        {
            var current = frontier.Dequeue();
            foreach (var kvp in flow.Manifest.Steps)
            {
                var key = kvp.Key;
                if (string.Equals(key, rootStepKey, StringComparison.Ordinal) || descendants.Contains(key))
                {
                    continue;
                }

                var meta = kvp.Value;
                if (meta is null || meta.RunAfter is null || meta.RunAfter.Count == 0)
                {
                    continue;
                }

                if (meta.RunAfter.ContainsKey(current))
                {
                    descendants.Add(key);
                    frontier.Enqueue(key);
                }
            }
        }

        return descendants;
    }

    /// <summary>
    /// Best-effort restore of the dispatch-ledger row for a <see cref="StepStatus.Pending"/>
    /// step whose reschedule threw, ensuring the step is never left simultaneously
    /// claim-released, dispatch-released, and unscheduled.
    /// </summary>
    /// <param name="runId">The run owning the step.</param>
    /// <param name="stepKey">The step whose reschedule failed.</param>
    /// <remarks>
    /// Idempotent: <see cref="IFlowRunStore.TryRecordDispatchAsync(Guid, string, CancellationToken)"/> is a no-op when the row
    /// already exists (the failure happened inside the dispatcher after the ledger was
    /// re-recorded), and re-inserts it when the failure happened before (the ledger was still
    /// released). Swallows its own exceptions — it runs on the failure path and must never
    /// mask the original reschedule exception, which the caller rethrows.
    /// </remarks>
    private async Task ReassertDispatchAfterFailedRescheduleAsync(Guid runId, string stepKey)
    {
        try
        {
            await _runStore.TryRecordDispatchAsync(runId, stepKey).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EngineLog.DispatchReassertFailed(_logger, ex, stepKey);
        }
    }

    /// <summary>
    /// Best-effort release of the execution claim after the Pending path's ledger hand-off threw while
    /// the claim was still held, so the runtime's retry of the job can claim the step again.
    /// </summary>
    /// <param name="runId">The run owning the step.</param>
    /// <param name="stepKey">The step whose hand-off failed.</param>
    /// <param name="lease">The attempt's lease; <see langword="null"/> when leases are off.</param>
    /// <remarks>
    /// Swallows its own failure (logged): it runs on the failure path and must never mask the
    /// original exception, which the caller rethrows. If the store is down hard enough that this fails
    /// too, the claim stays held and the run is closed by the timeout sweep — no worse than before.
    /// </remarks>
    private async Task ReleaseClaimAfterFailedHandOffAsync(Guid runId, string stepKey, StepLease? lease)
    {
        try
        {
            await ReleaseClaimAsync(runId, stepKey, lease).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EngineLog.ClaimReleaseAfterFailedHandOffFailed(_logger, ex, stepKey);
        }
    }

    /// <summary>
    /// Releases this attempt's execution claim: fenced when it holds a lease (a lease another worker took over
    /// is left alone), unconditional otherwise.
    /// </summary>
    /// <param name="runId">The run owning the step.</param>
    /// <param name="stepKey">The claimed step.</param>
    /// <param name="lease">The attempt's lease; <see langword="null"/> when leases are off.</param>
    /// <returns>A task that completes once the release is durable.</returns>
    private Task ReleaseClaimAsync(Guid runId, string stepKey, StepLease? lease)
        => lease is null ? _runtimeStore.ReleaseStepClaimAsync(runId, stepKey) : _runtimeStore.ReleaseStepLeaseAsync(lease);

    /// <summary>
    /// Whether a step that somebody had before is left to the sweep of unsent dispatches when it cannot start. It may have a status row, and startup recovery only sends steps without one. With the
    /// sweep turned off it is left to startup recovery all the same, which takes a step in the ledger for one that is on its way.
    /// </summary>
    private bool IsSweptUpAfter(StepLease? lease)
        => lease is { Fence: > 1 } && _runControlOptions.UnsentDispatchTimeout > TimeSpan.Zero;

    /// <summary>Why a step fails whose handler has returned <see cref="StepStatus.Running"/>.</summary>
    private const string RunningIsForLoops =
        "The handler returned StepStatus.Running, which only a ForEach may: nothing would end the step. Return StepStatus.Pending with DelayNextStep when the work is not finished yet.";

    /// <summary>Writes the end of a step, or of one attempt of it.</summary>
    /// <returns><see langword="false"/> when another worker has taken the step over.</returns>
    private Task<bool> RecordCompletionAsync(Guid runId, string stepKey, StepLease? lease, IStepResult result)
    {
        // Runs once for each step: with a lease, the task of the store is passed on as it is.
        var outputJson = SafeSerialize(result.Result);
        return lease is not null
            ? _runtimeStore.TryRecordLeasedStepCompleteAsync(lease, result.Status.ToString(), outputJson, result.FailedReason)
            : WithoutLeaseAsync();

        async Task<bool> WithoutLeaseAsync()
        {
            await _runStore.RecordStepCompleteAsync(runId, stepKey, result.Status.ToString(), outputJson, result.FailedReason).ConfigureAwait(false);
            return true;
        }
    }

    /// <summary>
    /// Goes on after the end of a step could not be written although the storage did not report an outage: a value that it refuses, or an output that cannot be written as JSON.
    /// </summary>
    /// <returns>
    /// What is recorded now, and whether this worker still had the step: the result, when a later try went through, or else a failure that says why.
    /// <see langword="null"/> when nothing can be recorded.
    /// </returns>
    /// <remarks>
    /// A store of the host may report an outage with an exception of its own, so the write is tried again for two seconds first, and the step only fails when the storage answers a read after
    /// that. On this failure path only.
    /// </remarks>
    private async Task<(IStepResult Result, bool IsRecorded)?> RecordRefusedCompletionAsync(Guid runId, string stepKey, StepLease? lease, IStepResult result, Activity? activity)
    {
        foreach (var length in StorageRetry.Pauses)
        {
            await Pause(length).ConfigureAwait(false);
            try
            {
                return (result, await RecordCompletionAsync(runId, stepKey, lease, result).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Tried again below. The first failure has been logged.
            }
        }

        try
        {
            if (await IsRecordedTerminalAsync(runId, stepKey).ConfigureAwait(false))
            {
                return (result, true);
            }

            Exception refusal;
            try
            {
                // The storage answers, but perhaps only since a moment ago: the work of the step is not given up without a last try.
                return (result, await RecordCompletionAsync(runId, stepKey, lease, result).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !StorageOutage.IsTransient(ex))
            {
                refusal = ex;
            }

            // That write may have gone through as well, and only its answer have been lost. A failure must not replace it.
            if (await IsRecordedTerminalAsync(runId, stepKey).ConfigureAwait(false))
            {
                return (result, true);
            }

            EngineLog.StepCompletionTrackingFailed(_logger, refusal);
            // Whoever retries the step has to know that its work may be done.
            var reason = $"The storage refused the result of the step, which had ended as {result.Status}: ";
            try
            {
                return await RecordFailureAsync(reason + refusal.Message).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !StorageOutage.IsTransient(ex))
            {
                // The message may quote the very text that the storage does not take.
                return await RecordFailureAsync(reason + "see the log for its answer.").ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EngineLog.StepCompletionTrackingFailed(_logger, ex);
            return null;
        }

        async Task<(IStepResult, bool)> RecordFailureAsync(string reason)
        {
            var failure = new StepResult { Key = stepKey, Status = StepStatus.Failed, FailedReason = reason };
            var isRecorded = await RecordCompletionAsync(runId, stepKey, lease, failure).ConfigureAwait(false);
            EngineLog.StepReturnedFailure(_logger, stepKey, reason);
            activity?.SetStatus(ActivityStatusCode.Error, reason);
            return (failure, isRecorded);
        }
    }

    /// <summary>Stores what the handler returned, and again when the storage fails for the moment.</summary>
    /// <returns>
    /// <see langword="false"/> when the storage is away and the step is to run again, once <paramref name="lease"/> has expired. Without leases nobody would run it: the
    /// failure is thrown then, and the step recorded as failed.
    /// </returns>
    /// <exception cref="StepNotRunException">The same, for a step that is to be looked at again anyway: a poll keeps its count and its timeout, which are in its message.</exception>
    private async ValueTask<bool> TrySaveOutputAsync(IExecutionContext ctx, IFlowDefinition flow, IStepInstance step, IStepResult result, StepLease? lease)
    {
        IStepResult? output = null;
        try
        {
            await SaveAsync().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (StorageOutage.IsTransient(ex))
        {
            EngineLog.StepCompletionTrackingFailed(_logger, ex);
        }

        var away = await StorageRetry.RepeatAsync(SaveAsync, () => _outputsRepository.GetStepOutputAsync(ctx.RunId, StorageRetry.ProbeKey), Pause).ConfigureAwait(false);
        if (away is null)
        {
            return true;
        }

        if (IsInFlight(result.Status))
        {
            throw new StepNotRunException(away);
        }

        if (lease is null)
        {
            ExceptionDispatchInfo.Throw(away);
        }

        return false;

        async ValueTask SaveAsync()
        {
            // Once: when a save went through and only the answer was lost, the loop would find its own output and take it for that of another version.
            output ??= result.Status == StepStatus.Running
                ? await KeepMixedLoopVersionAsync(ctx.RunId, step.Key, result).ConfigureAwait(false)
                : result;
            await _outputsRepository.SaveStepOutputAsync(ctx, flow, step, output).ConfigureAwait(false);
        }
    }

    /// <summary>Puts a step back that has been started and has done nothing, so that the next message for it starts it.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="stepKey">The step.</param>
    /// <param name="lease">The lease of this attempt; <see langword="null"/> without leases.</param>
    /// <param name="staysRunning">
    /// Whether the step has to stay <c>Running</c>, because its message finishes what a failed attempt left undone and could not tell so any more: that of an operator's retry, which the sweep sends
    /// anew, an old check that came in its place, or one for a step whose worker has died. For the last of these a step that waits for a signal needs no such mark, as its lease says the same at each
    /// message, and it would lose its wait.
    /// </param>
    /// <remarks>
    /// The step waits from now on, like one that polls. Left <c>Running</c> without a worker, it would look like a step that an operator has retried and nobody has sent, and the sweep would have it treated
    /// as one: with a new deadline for the run, and a new wait for a signal.
    /// </remarks>
    private async Task PutBackAsync(Guid runId, string stepKey, StepLease? lease, bool staysRunning)
    {
        if (!staysRunning)
        {
            try
            {
                const string waiting = nameof(StepStatus.Pending);
                if (lease is null)
                {
                    await _runStore.RecordStepCompleteAsync(runId, stepKey, waiting, null, null).ConfigureAwait(false);
                }
                else if (!await _runtimeStore.TryRecordLeasedStepCompleteAsync(lease, waiting, null, null).ConfigureAwait(false))
                {
                    // Another worker has taken the step over, and sees to it.
                    EngineLog.StepLeaseLost(_logger, stepKey, lease.Fence);
                    return;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                EngineLog.StepCompletionTrackingFailed(_logger, ex);
            }
        }

        await ReleaseAfterFailedStartAsync(runId, stepKey, lease, isToBeSentAgain: true, isParked: false).ConfigureAwait(false);
    }

    /// <summary>
    /// Best-effort release of the execution claim and the dispatch-ledger row of a step whose start
    /// (run-control read or start write) threw after the claim was won, so the step is neither claimed
    /// nor reserved while it has no status row. O(1): two or three point calls, on the failure path only.
    /// </summary>
    /// <param name="runId">The run owning the step.</param>
    /// <param name="stepKey">The step whose start failed.</param>
    /// <param name="lease">The attempt's lease; <see langword="null"/> when leases are off.</param>
    /// <param name="isToBeSentAgain">Whether the unsent-dispatch sweep has to find the step, because it has, or may have, a status row: it was retried, waits, or somebody had it before.</param>
    /// <param name="isParked">
    /// Whether the step is still parked. Its park brings it back then, and its ledger row keeps the run open until it does.
    /// </param>
    /// <remarks>
    /// <para>
    /// The claim goes first. The runtime's retry of the job then claims the step again and runs it; the
    /// released ledger row only means "no attempt is queued", which is true when the runtime gives up, and
    /// lets startup recovery dispatch the ready step in that case. A duplicate dispatch, while the
    /// runtime's own retry is still pending, is absorbed by the claim. The other way round, a step sent between the two
    /// would find the claim held, and its message would be gone. Another copy of the message may have run the step by the time
    /// the row's turn comes; <see cref="ReleaseDispatchUnlessStartedAsync"/> leaves it alone then.
    /// </para>
    /// <para>
    /// A step that has a row is never "ready", so nobody would find it without a ledger row. Its ledger row is written anew instead,
    /// without a job id, for the unsent-dispatch sweep. That goes first: when it fails, the lease stays and the sweep of
    /// expired leases sends the step.
    /// </para>
    /// <para>
    /// Swallows its own failure (logged): it must never mask the original exception, which the caller
    /// rethrows. If the store is down hard enough that the claim release fails too, the claim is orphaned
    /// and <see cref="IFlowRunRuntimeStore.ReleaseOrphanedClaimsAsync"/> releases it once it is older than
    /// <c>FlowRunControlOptions.OrphanedClaimTimeout</c>.
    /// </para>
    /// </remarks>
    private async Task ReleaseAfterFailedStartAsync(Guid runId, string stepKey, StepLease? lease, bool isToBeSentAgain, bool isParked)
    {
        try
        {
            if (isParked)
            {
                await ReleaseClaimAsync(runId, stepKey, lease).ConfigureAwait(false);
                return;
            }

            if (isToBeSentAgain && lease is not null)
            {
                _ = await _runStore.RenewDispatchAsync(runId, stepKey, Guid.NewGuid(), CancellationToken.None).ConfigureAwait(false);
                await ReleaseClaimAsync(runId, stepKey, lease).ConfigureAwait(false);
                return;
            }

            await ReleaseClaimAsync(runId, stepKey, lease).ConfigureAwait(false);
            if (isToBeSentAgain)
            {
                _ = await _runStore.RenewDispatchAsync(runId, stepKey, Guid.NewGuid(), CancellationToken.None).ConfigureAwait(false);
                return;
            }

            await ReleaseDispatchUnlessStartedAsync(runId, stepKey).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EngineLog.ReleaseAfterFailedStartFailed(_logger, ex, stepKey);
        }
    }

    /// <summary>
    /// What to hand to the runtime for the next look at a step that goes on waiting, and when: a <c>WaitForSignal</c> whose signal has come while this invocation had the step is
    /// sent again at once. O(1): one point read for each time such a step goes to sleep.
    /// </summary>
    /// <param name="ctx">Execution context of the invocation that parks the step.</param>
    /// <param name="flow">Flow definition owning the step.</param>
    /// <param name="step">The step, with the marks of the message.</param>
    /// <param name="delay">When the handler wants to look again.</param>
    /// <returns>The step to send, and its delay; <see langword="null"/> for at once.</returns>
    /// <remarks>
    /// <para>
    /// Closes #190 race 1 by construction. <c>FlowSignalDispatcher</c> wakes a parked step with a
    /// resume nudge, but a delivery that lands while this invocation still holds the claim can only
    /// produce a nudge that loses <see cref="IFlowRunRuntimeStore.TryClaimStepAsync"/> — its short
    /// delay was a guess at how long the claim is held, and on a loaded backend the guess is wrong.
    /// Any delivery that saw the claim held committed <em>before</em> the release, so this read,
    /// issued <em>after</em> the release, observes it: whichever side goes second wakes the step, and
    /// the stranding window is gone rather than narrowed.
    /// </para>
    /// <para>
    /// The read comes <em>before</em> the hand-off because of what the step's dispatch record says. Until this invocation notes its message there, the record is "not sent yet", and the sweep of
    /// unsent dispatches sends the step when the process ends here. A delivery that comes after the read has marked the record as its own, and this invocation's note does not
    /// touch it. Up to 2.1 the step was put to sleep first, and noted as sent; a process that ended just then left it asleep although its signal had come.
    /// </para>
    /// <para>
    /// A duplicate resume (both this and the dispatcher's nudge) is harmless: the claim admits one,
    /// and <c>WaitForSignalHandler</c> returns the same result for a delivered waiter every time. When the waiter cannot be read, the step looks again shortly: the
    /// signal may have come.
    /// </para>
    /// <para>
    /// Gated to the built-in <c>WaitForSignal</c> step type: a custom handler that parks while a
    /// delivered waiter exists for its key would be resumed on every attempt — an unbounded hot loop —
    /// whereas the built-in handler completes as soon as it sees a delivered waiter. The gate also
    /// spares every polling step the point read.
    /// </para>
    /// </remarks>
    private async Task<(IStepInstance Step, TimeSpan? Delay)> NextLookAsync(IExecutionContext ctx, IFlowDefinition flow, IStepInstance step, TimeSpan delay)
    {
        if (_signalStore is null
            || !string.Equals(step.Type, WaitForSignalHandler.StepTypeName, StringComparison.OrdinalIgnoreCase))
        {
            return (step, delay);
        }

        try
        {
            var waiter = await _signalStore.GetWaiterAsync(ctx.RunId, step.Key).ConfigureAwait(false);
            if (waiter is null)
            {
                // The handler has found one, or registered it. An operator's retry has removed it since, together with the deadline of the attempt before, and no signal is accepted
                // without one. The next look registers it again.
                return (step, delay < SignalRecheckDelay ? delay : SignalRecheckDelay);
            }

            if (waiter.DeliveredAt is null)
            {
                return (step, delay);
            }
        }
        catch (Exception ex) when (ex is not null)
        {
            // Any failure. No token was passed, so a cancellation is the store's own timeout.
            var soon = delay < SignalRecheckDelay ? delay : SignalRecheckDelay;
            EngineLog.SignalRecheckFailed(_logger, ex, step.Key, soon.TotalSeconds);
            return (step, soon);
        }

        // A fresh instance rather than the parked one. Inputs come from the manifest
        // template, as FlowSignalDispatcher and RetryStepAsync build theirs: the parked instance
        // carries inputs DefaultStepExecutor already resolved, and resolving those a second time
        // would turn a payload string that merely looks like an expression into a live one.
        var template = flow.Manifest.Steps.FindStep(step.Key);
        var resume = new StepInstance(step.Key, step.Type)
        {
            RunId = ctx.RunId,
            PrincipalId = ctx.PrincipalId,
            TriggerData = ctx.TriggerData,
            TriggerHeaders = ctx.TriggerHeaders,
            ScheduledTime = DateTimeOffset.UtcNow,
            Index = step.Index,
            Inputs = new Dictionary<string, object?>(template?.Inputs ?? step.Inputs) { [RecheckInput] = true }
        };
        if (step.Inputs.ContainsKey(RetryInput))
        {
            resume.Inputs[RetryInput] = true;
        }

        EngineLog.ResumedSignalDeliveredWhileClaimed(_logger, step.Key);
        return (resume, null);
    }

    /// <summary>When a step looks again whose signal may have come but could not be read, or whose waiter is gone.</summary>
    private static readonly TimeSpan SignalRecheckDelay = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Marks every loop step enclosing <paramref name="step"/> that is still parked on its
    /// completion barrier as <see cref="StepStatus.Skipped"/>, because the run is being terminated
    /// by run control and its iterations will never finish.
    /// </summary>
    /// <param name="ctx">Execution context of the step the termination gate just skipped.</param>
    /// <param name="step">The step the termination gate just skipped.</param>
    /// <param name="terminalStatus">The run-control status forcing termination (Cancelled / TimedOut).</param>
    /// <remarks>
    /// <para>
    /// The termination gate returns before the graph continuation runs, so neither the loop barrier
    /// settle pass nor the blocked-step cascade executes on this path. A parked loop step therefore
    /// stays <see cref="StepStatus.Running"/> forever; <c>HasInFlightWorkAsync</c> keeps reporting
    /// in-flight work, and the run can be closed by neither <c>TryCompleteRunAsync</c> nor the
    /// periodic timeout sweep — only by a host restart, via <c>FlowRunRecoveryHostedService</c>.
    /// </para>
    /// <para>
    /// Settling the barrier instead of abandoning it is not sufficient: a loop body with more than
    /// one step (the shape in issue #169 — <c>wait</c> then <c>consume</c>) only ever fans out its
    /// entry child, so the dependent children never get a status row on this path and "all
    /// iterations terminal" can never become true. <see cref="StepStatus.Skipped"/> also matches
    /// what the gate records for the step itself, and leaves steps downstream of the loop with no
    /// row at all — the same shape a cancelled linear flow already produces.
    /// </para>
    /// </remarks>
    private async Task AbandonEnclosingLoopsAsync(
        IExecutionContext ctx,
        IStepInstance step,
        string terminalStatus)
    {
        var enclosing = LoopBarrier.EnclosingLoopKeys(step.Key);
        if (enclosing.Count == 0)
        {
            return;
        }

        IReadOnlyDictionary<string, StepStatus> statuses;
        try
        {
            // Keyed: only the enclosing loops' rows matter. Every step a cancelled run still drains takes this
            // path, so reading the whole run here was O(steps in the run) per drained step (#189 P0-1).
            statuses = await _runtimeStore.GetStepStatusesAsync(ctx.RunId, enclosing).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EngineLog.StepSkipTrackingFailed(_logger, ex, step.Key);
            return;
        }

        foreach (var loopKey in enclosing)
        {
            // Recognised by the key's shape alone: a loop the manifest no longer has must be closed too, or its open
            // row keeps the cancelled run Running for ever.
            if (!statuses.TryGetValue(loopKey, out var loopStatus) || loopStatus != StepStatus.Running)
            {
                continue;
            }

            try
            {
                // Conditional on Running, like the barrier settle: a loop a concurrent continuation
                // settled a moment ago keeps its Succeeded row instead of being overwritten.
                await _runStore.TryCompleteRunningStepAsync(
                    ctx.RunId,
                    loopKey,
                    StepStatus.Skipped.ToString(),
                    null,
                    $"Run is {terminalStatus}.").ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                EngineLog.StepSkipTrackingFailed(_logger, ex, loopKey);
            }
        }
    }

    /// <summary>
    /// Delay before a step handed back by a worker whose manifest does not contain it is redelivered.
    /// </summary>
    /// <remarks>
    /// Long enough that a rolling deploy is not flooded by redeliveries bouncing between stale replicas,
    /// short enough that the step is not noticeably late once a current replica picks it up.
    /// </remarks>
    internal static readonly TimeSpan UnknownStepRedeliveryDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Handles a step whose key the executing worker's manifest does not contain: hands it back to the
    /// runtime when another manifest version is registered for the flow, so a worker that knows the step
    /// runs it; otherwise lets the caller record it as removed.
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="flow">The flow definition this worker holds.</param>
    /// <param name="step">The step this worker was handed.</param>
    /// <param name="isRecheck">Whether the message carries <see cref="RecheckInput"/>.</param>
    /// <param name="isRetry">Whether the message carries <see cref="RetryInput"/>.</param>
    /// <param name="parkId">The park the message was sent for. It sends the next one, so nothing is redelivered then.</param>
    /// <returns>
    /// <see langword="true"/> when the step was redelivered and the caller must exit without claiming it;
    /// <see langword="false"/> when this worker holds the registered manifest (the step was removed from the
    /// flow) or no manifest is registered, and the step is recorded <see cref="StepStatus.Skipped"/> by the
    /// ordinary path.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The worker cannot tell from its own manifest whether the step was added in a version it has not
    /// loaded yet, or removed in the version it has. The flow store can: every host syncs its manifest there
    /// at startup (<c>FlowSyncHostedService</c>), so a stored manifest that differs from this worker's means
    /// another version is live. Only a worker that holds the registered manifest takes the terminal decision.
    /// When the deploy converges — every replica restarted, or rolled back — the stored manifest matches
    /// every worker again and the step is decided on its next delivery, so a hand-back cannot loop for ever.
    /// </para>
    /// <para>
    /// The dispatch-ledger row this delivery was queued under is kept, so the run never reads as finished
    /// while the step is in transit; the redelivery reuses it. A store read that fails hands the step back
    /// too: a Skipped row cannot be undone, a redelivery can be repeated.
    /// </para>
    /// </remarks>
    private async Task<bool> TryHandBackStepUnknownToManifestAsync(IExecutionContext ctx, IFlowDefinition flow, IStepInstance step, bool isRecheck, bool isRetry, Guid? parkId = null)
    {
        if (flow is PinnedFlowDefinition)
        {
            // The version of the run is known, so a step it does not have is not for another replica either.
            return false;
        }

        bool anotherVersionRegistered;
        try
        {
            var record = await _flowStore.GetByIdAsync(flow.Id).ConfigureAwait(false);
            anotherVersionRegistered = record?.ManifestJson is { } stored && !RegisteredManifest.Matches(stored, flow);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EngineLog.UnknownStepManifestCheckFailed(_logger, ex, step.Key);
            anotherVersionRegistered = true;
        }

        if (!anotherVersionRegistered)
        {
            EngineLog.UnknownStepRemovedFromManifest(_logger, step.Key, flow.Id);
            return false;
        }

        EngineLog.UnknownStepHandedBack(_logger, step.Key, flow.Id, UnknownStepRedeliveryDelay.TotalSeconds);
        if (parkId is not null)
        {
            return true;
        }

        // The message goes back under a new id, by which nobody can tell any more that it is the one that executed the step.
        if (isRecheck && !await MayHaveExecutedAsync(ctx, step.Key).ConfigureAwait(false))
        {
            step.Inputs[RecheckInput] = true;
        }

        if (isRetry)
        {
            step.Inputs[RetryInput] = true;
        }

        await PutBackAsync(ctx, flow, step, UnknownStepRedeliveryDelay).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// The type of a step that a sweep delivered on a replica whose manifest does not contain it, so its real type and inputs
    /// were not known there.
    /// </summary>
    internal const string UnresolvedStepType = "Unknown";

    /// <summary>
    /// Input that marks a message for a step that waits: the one scheduled for its next check (a poll, or the timeout of a
    /// <c>WaitForSignal</c>), and the ones a signal wakes it with. Several of them can be under way for one step. Removed before
    /// the inputs are used; see <see cref="ContinueAfterRedeliveryAsync"/>.
    /// </summary>
    internal const string RecheckInput = "__recheck";

    /// <summary>
    /// Input that marks the messages of an attempt that an operator asked for. Such a message finishes what the attempt before left
    /// half done, whether it gets to execute the step or not. A signal wakes the step with a message that has no mark; the one with
    /// the mark arrives later. Removed before the inputs are used.
    /// </summary>
    internal const string RetryInput = "__retry";

    /// <summary>
    /// Returns <paramref name="step"/> with the type and inputs of this replica's manifest when it was delivered without them;
    /// otherwise <paramref name="step"/> itself.
    /// </summary>
    /// <param name="flow">The flow being executed.</param>
    /// <param name="step">The delivered step.</param>
    /// <remarks>
    /// During a rolling deploy a replica of the older version can sweep up a step only the newer one has. The older one hands it
    /// back, and the newer one would run it without inputs. One string comparison per delivery.
    /// </remarks>
    private static IStepInstance ResolveStep(IFlowDefinition flow, IStepInstance step)
        => step.Type != UnresolvedStepType || flow.Manifest.Steps.FindStep(step.Key) is not { } metadata || metadata.Type == UnresolvedStepType
            ? step
            : new StepInstance(step.Key, metadata.Type)
            {
                RunId = step.RunId,
                PrincipalId = step.PrincipalId,
                TriggerData = step.TriggerData,
                TriggerHeaders = step.TriggerHeaders,
                JobId = step.JobId,
                ScheduledTime = step.ScheduledTime,
                Index = step.Index,
                Inputs = new Dictionary<string, object?>(metadata.Inputs)
            };

    /// <summary>
    /// <see cref="IsRecordedTerminalAsync"/> after a failure that the next message of the step makes good as long as the step is not over. When the store does not answer either, that is taken
    /// for granted: a message that came back to a step that waits would start a second chain of checks.
    /// </summary>
    private async Task<bool> HasEndedSinceAsync(Guid runId, string stepKey)
    {
        try
        {
            return await IsRecordedTerminalAsync(runId, stepKey).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not null)
        {
            // Any failure. The one before it has been logged.
            return false;
        }
    }

    /// <summary>Whether the store has a terminal status for a step. One keyed read of one row, after a failed or refused write only.</summary>
    private async Task<bool> IsRecordedTerminalAsync(Guid runId, string stepKey)
        => (await _runtimeStore.GetStepStatusesAsync(runId, [stepKey]).ConfigureAwait(false)).TryGetValue(stepKey, out var status) && !IsInFlight(status);

    /// <summary>
    /// Whether the row of a step that this worker has just claimed says <see cref="StepStatus.Running"/>. One keyed read of one row, for each scheduled check of a
    /// step.
    /// </summary>
    private async Task<bool> IsRunningAsync(Guid runId, string stepKey)
        => (await _runtimeStore.GetStepStatusesAsync(runId, [stepKey]).ConfigureAwait(false)).TryGetValue(stepKey, out var status) && status == StepStatus.Running;

    /// <summary>Records that a step was not executed because its run is to end.</summary>
    /// <returns><see langword="false"/> when the step is over, or belongs to another worker by now; nothing was recorded then.</returns>
    private async Task<bool> RecordSkippedCurrentStepAsync(IExecutionContext ctx, IStepInstance step, string terminalStatus, StepLease? lease)
    {
        var skipped = StepStatus.Skipped.ToString();
        var reason = $"Run is {terminalStatus}.";
        try
        {
            if (lease is not null)
            {
                return await _runStore.TryRecordLeasedStepStartAsync(lease, step.Type, null, null, null).ConfigureAwait(false)
                    && await _runtimeStore.TryRecordLeasedStepCompleteAsync(lease, skipped, null, reason).ConfigureAwait(false);
            }

            await _runStore.RecordStepStartAsync(ctx.RunId, step.Key, step.Type, null, null).ConfigureAwait(false);
            await _runStore.RecordStepCompleteAsync(ctx.RunId, step.Key, skipped, null, reason).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EngineLog.StepSkipTrackingFailed(_logger, ex, step.Key);
        }

        return true;
    }

    /// <summary>
    /// Ends an attempt that was not allowed to start, because its step belongs to another worker now or is over. It must not write to the step any more; but when
    /// the step is over, it goes on with the run as any late message does: whoever ended the step may have failed before that, and rely on this message.
    /// </summary>
    /// <remarks>Also when the message is a re-check: this one won the claim, so it is not one of the late ones that have nothing left to do.</remarks>
    private Task EndRefusedAttemptAsync(
        IExecutionContext ctx, IFlowDefinition flow, IStepInstance step, StepLease lease, bool isRetry, Activity? activity)
    {
        EngineLog.StepLeaseLost(_logger, step.Key, lease.Fence);
        activity?.SetTag("flow.step.lease_lost", true);
        return ContinueAfterRedeliveryAsync(ctx, flow, step, isRecheck: false, isRetry);
    }
}
