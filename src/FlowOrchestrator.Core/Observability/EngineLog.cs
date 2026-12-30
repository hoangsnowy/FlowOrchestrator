using FlowOrchestrator.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Core.Observability;

/// <summary>
/// Source-generated <see cref="LoggerMessage"/> methods for every <see cref="ILogger"/> call
/// emitted by <c>FlowOrchestratorEngine</c>. Generates allocation-free, AOT-friendly delegates
/// at build time and gives every call site a stable <see cref="EventId"/>.
/// </summary>
/// <remarks>
/// Event IDs are kept in numeric sync with <see cref="LogEvents"/> so consumers can choose either
/// API surface — programmatic filtering by <c>EventId.Id</c> on the structured-log sink, or the
/// strongly-typed methods here at the call site. Keep both files in lock-step when adding new
/// events: bump the numeric ID, add the <see cref="LogEvents"/> constant, and add the matching
/// <see cref="LoggerMessageAttribute"/> partial method below.
/// </remarks>
internal static partial class EngineLog
{
    [LoggerMessage(EventId = 1003, Level = LogLevel.Warning, Message = "Failed to record the start of a flow run. The trigger fails unless the run turns out to be there, or a second try records it.")]
    public static partial void RunStartTrackingFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 1000, Level = LogLevel.Information, Message = "Run {RunId} of flow {FlowId} started ('{TriggerKey}').")]
    public static partial void RunStarted(ILogger logger, Guid runId, Guid flowId, string triggerKey);

    [LoggerMessage(EventId = 1001, Message = "Run {RunId} ended: {Status}.")]
    public static partial void RunCompleted(ILogger logger, LogLevel level, Guid runId, string status);

    /// <summary>The level of <see cref="RunCompleted"/>: a run that did not get to its end is worth a look.</summary>
    public static LogLevel LevelOfEnd(string status) => status is "Failed" or "TimedOut" ? LogLevel.Warning : LogLevel.Information;

    [LoggerMessage(EventId = 2000, Level = LogLevel.Debug, Message = "Step {StepKey} started.")]
    public static partial void StepStarted(ILogger logger, string stepKey);

    [LoggerMessage(EventId = 2001, Level = LogLevel.Debug, Message = "Step {StepKey} ended: {Status}.")]
    public static partial void StepCompleted(ILogger logger, string stepKey, StepStatus status);

    [LoggerMessage(EventId = 2002, Level = LogLevel.Error, Message = "Step {StepKey} failed: {Reason}")]
    public static partial void StepReturnedFailure(ILogger logger, string stepKey, string? reason);

    [LoggerMessage(EventId = 2003, Level = LogLevel.Debug, Message = "Step {StepKey} skipped: {Reason}")]
    public static partial void StepSkipped(ILogger logger, string stepKey, string? reason);

    [LoggerMessage(EventId = 3000, Level = LogLevel.Debug, Message = "Step {StepKey} handed to the runtime.")]
    public static partial void DispatchEnqueued(ILogger logger, string stepKey);

    [LoggerMessage(EventId = 2002, Level = LogLevel.Error, Message = "Step execution failed for {StepKey}")]
    public static partial void StepExecutionFailed(ILogger logger, Exception ex, string stepKey);

    [LoggerMessage(EventId = 2005, Level = LogLevel.Error, Message = "The When clause of step {StepKey} could not be evaluated. The step is skipped.")]
    public static partial void WhenEvaluationFailed(ILogger logger, Exception ex, string stepKey);

    [LoggerMessage(EventId = 2006, Level = LogLevel.Warning, Message = "The storage failed before the handler of a step ran. The step is sent again.")]
    public static partial void StepStartTrackingFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 2007, Level = LogLevel.Warning, Message = "Failed to track step completion.")]
    public static partial void StepCompletionTrackingFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 2008, Level = LogLevel.Warning, Message = "Failed to mark step {StepKey} as skipped due to terminal run status.")]
    public static partial void StepSkipTrackingFailed(ILogger logger, Exception ex, string stepKey);

    [LoggerMessage(EventId = 3001, Level = LogLevel.Warning, Message = "Failed to annotate dispatch for step {StepKey}.")]
    public static partial void DispatchAnnotateFailed(ILogger logger, Exception ex, string stepKey);

    [LoggerMessage(EventId = 3011, Level = LogLevel.Error, Message = "Dispatching step {StepKey} failed and its dispatch-ledger row could not be released; the unsent-dispatch sweep re-delivers it once it is older than UnsentDispatchTimeout.")]
    public static partial void DispatchReleaseAfterFailureFailed(ILogger logger, Exception ex, string stepKey);

    // EventId 3002 (EventPersistenceFailed) is retired: persisted run events were removed in 2.0.
    // Do not reuse the number — log pipelines filtering on it would silently change meaning.

    [LoggerMessage(EventId = 3003, Level = LogLevel.Warning, Message = "Realtime event notifier threw while publishing {EventType}; engine continuing.")]
    public static partial void EventNotifierFailed(ILogger logger, Exception ex, string eventType);

    [LoggerMessage(EventId = 3004, Level = LogLevel.Warning, Message = "Failed to re-assert dispatch ledger for step {StepKey} after a failed pending reschedule.")]
    public static partial void DispatchReassertFailed(ILogger logger, Exception ex, string stepKey);

    [LoggerMessage(EventId = 3005, Level = LogLevel.Warning, Message = "Timeout enforcement failed for run {RunId}; continuing with next run.")]
    public static partial void TimeoutEnforcementRunFailed(ILogger logger, Exception ex, Guid runId);

    [LoggerMessage(EventId = 3006, Level = LogLevel.Debug, Message = "Loop {LoopKey}: admitted iteration {Index} — enqueued entry step {StepKey}.")]
    public static partial void LoopIterationAdmitted(ILogger logger, string loopKey, int index, string stepKey);

    [LoggerMessage(EventId = 3007, Level = LogLevel.Information, Message = "Pending reschedule for step {StepKey} found its dispatch-ledger row already recorded by another party; dispatching the next attempt anyway (the execution claim absorbs a duplicate).")]
    public static partial void PendingRescheduleLedgerTaken(ILogger logger, string stepKey);

    [LoggerMessage(EventId = 3008, Level = LogLevel.Information, Message = "Step {StepKey} received its signal while this invocation held the execution claim; it is sent again at once.")]
    public static partial void ResumedSignalDeliveredWhileClaimed(ILogger logger, string stepKey);

    [LoggerMessage(EventId = 3009, Level = LogLevel.Warning, Message = "Could not re-check the signal waiter for parked step {StepKey}; a signal may have been delivered while it held its claim. The step looks again in {DelaySeconds} s.")]
    public static partial void SignalRecheckFailed(ILogger logger, Exception ex, string stepKey, double delaySeconds);

    [LoggerMessage(EventId = 3010, Level = LogLevel.Warning, Message = "Could not release the execution claim on step {StepKey} after its Pending hand-off failed; the step stays claimed until the run timeout sweep closes the run.")]
    public static partial void ClaimReleaseAfterFailedHandOffFailed(ILogger logger, Exception ex, string stepKey);

    [LoggerMessage(EventId = 3012, Level = LogLevel.Warning, Message = "Could not release the execution claim or dispatch-ledger row on step {StepKey} after its start failed; startup recovery releases it once it is older than OrphanedClaimTimeout.")]
    public static partial void ReleaseAfterFailedStartFailed(ILogger logger, Exception ex, string stepKey);

    [LoggerMessage(EventId = 3013, Level = LogLevel.Warning, Message = "Released {Count} orphaned execution claim(s) with no step status for run {RunId}: {StepKeys}.")]
    public static partial void OrphanedClaimsReleased(ILogger logger, int count, Guid runId, string stepKeys);

    [LoggerMessage(EventId = 3014, Level = LogLevel.Error, Message = "A manual retry of step {StepKey} could not be dispatched, and putting the step back to Failed failed too; the step stays Running with nothing queued until the run timeout sweep or a restart closes the run.")]
    public static partial void RetryRestoreFailed(ILogger logger, Exception ex, string stepKey);

    [LoggerMessage(EventId = 3015, Level = LogLevel.Warning, Message = "Graph continuation for run {RunId} stopped after {Passes} passes without converging; the run is left open for recovery instead of being completed under unfinished work.")]
    public static partial void ContinuationPassLimitReached(ILogger logger, Guid runId, int passes);

    [LoggerMessage(EventId = 3020, Level = LogLevel.Information, Message = "Step {StepKey} is not in this worker's manifest of flow {FlowId}, and another manifest version is registered (rolling deploy); handed it back for redelivery in {DelaySeconds} s.")]
    public static partial void UnknownStepHandedBack(ILogger logger, string stepKey, Guid flowId, double delaySeconds);

    [LoggerMessage(EventId = 3021, Level = LogLevel.Warning, Message = "Step {StepKey} is not in the registered manifest of flow {FlowId}; it was removed from the flow and is recorded Skipped.")]
    public static partial void UnknownStepRemovedFromManifest(ILogger logger, string stepKey, Guid flowId);

    [LoggerMessage(EventId = 3022, Level = LogLevel.Warning, Message = "Could not read the registered manifest to decide step {StepKey}, which this worker's manifest does not contain; handed it back for redelivery instead of skipping it.")]
    public static partial void UnknownStepManifestCheckFailed(ILogger logger, Exception ex, string stepKey);

    [LoggerMessage(EventId = 3023, Level = LogLevel.Warning, Message = "Loop {LoopKey} was removed from the flow while run {RunId} was inside it; it is recorded Skipped.")]
    public static partial void RemovedLoopSkipped(ILogger logger, string loopKey, Guid runId);

    [LoggerMessage(EventId = 3024, Level = LogLevel.Information, Message = "The body of loop {LoopKey} changed while run {RunId} was inside it; its iterations get the steps they miss.")]
    public static partial void LoopBodyChanged(ILogger logger, string loopKey, Guid runId);

    [LoggerMessage(EventId = 3025, Level = LogLevel.Debug, Message = "Dispatched step {StepKey} of run {RunId} in a loop whose body changed while the run was inside it.")]
    public static partial void MissingLoopStepDispatched(ILogger logger, string stepKey, Guid runId);

    [LoggerMessage(EventId = 3026, Level = LogLevel.Debug, Message = "Step {StepKey} of run {RunId} was delivered again after it had finished; continuing the run from it in case the first delivery could not.")]
    public static partial void ContinuedAfterRedelivery(ILogger logger, string stepKey, Guid runId);

    [LoggerMessage(EventId = 3027, Level = LogLevel.Warning, Message = "Step {StepKey} of run {RunId} waits again, but what its earlier attempt left half done could not be finished yet; the step's next message tries again.")]
    public static partial void FinishEarlierAttemptFailed(ILogger logger, Exception ex, string stepKey, Guid runId);

    /// <summary>A retry was accepted, but the runtime could not take the step just now.</summary>
    [LoggerMessage(EventId = 3028, Level = LogLevel.Warning, Message = "Step {StepKey} of run {RunId} is to run again on an operator's request, but could not be handed to the runtime; the unsent-dispatch sweep sends it.")]
    public static partial void RetrySentLater(ILogger logger, Exception ex, string stepKey, Guid runId);

    [LoggerMessage(EventId = 3030, Level = LogLevel.Warning, Message = "Step {StepKey} runs again here (fence {Fence}): the attempt before this one did not end. Its worker died, stopped renewing the lease, or lost the storage before the handler ran.")]
    public static partial void StepLeaseTakenOver(ILogger logger, string stepKey, long fence);

    [LoggerMessage(EventId = 3031, Level = LogLevel.Warning, Message = "Step {StepKey} does not belong to this attempt any more (fence {Fence}): another worker has taken it over, or has finished it. This attempt's outcome is discarded.")]
    public static partial void StepLeaseLost(ILogger logger, string stepKey, long fence);

    [LoggerMessage(EventId = 3032, Level = LogLevel.Warning, Message = "Could not pin the execution lease of loop step {StepKey} parked on its barrier; if this process stops before the loop settles, the loop step can be run again by another worker.")]
    public static partial void StepLeasePinFailed(ILogger logger, Exception ex, string stepKey);

    [LoggerMessage(EventId = 1011, Level = LogLevel.Error, Message = "A trigger for run {RunId} failed before dispatching any step, and closing that run or releasing its idempotency key failed too. If the run is still open, it can be run later, at the latest by the next host that starts; a retry with the same key may be answered as its duplicate.")]
    public static partial void IdempotencyKeyReleaseFailed(ILogger logger, Exception ex, Guid runId);

    [LoggerMessage(EventId = 1012, Level = LogLevel.Warning, Message = "Schedule rejected: flow {FlowId} declares no cron trigger '{TriggerKey}' (job {JobId}); no run started. Remove the orphaned recurring job.")]
    public static partial void StaleScheduleRejected(ILogger logger, Guid flowId, string triggerKey, string? jobId);

    [LoggerMessage(EventId = 1013, Level = LogLevel.Warning, Message = "Idempotency key of flow {FlowId} ('{TriggerKey}') pointed at run {StaleRunId}, which never started work and was registered more than IdempotencyReservationTimeout ago; run {RunId} took the key over and the stale run is cancelled.")]
    public static partial void IdempotencyReservationTakenOver(ILogger logger, Guid flowId, string triggerKey, Guid staleRunId, Guid runId);

    [LoggerMessage(EventId = 1014, Level = LogLevel.Warning, Message = "Could not complete the abandoned run {StaleRunId} as Failed after its idempotency key was taken over; its cancel latch is set, so none of its steps can execute.")]
    public static partial void StaleReservationRunCompletionFailed(ILogger logger, Exception ex, Guid staleRunId);

    [LoggerMessage(EventId = 1010, Level = LogLevel.Warning, Message = "Trigger rejected: flow {FlowId} ('{TriggerKey}') is disabled.")]
    public static partial void TriggerRejectedDisabledFlow(ILogger logger, Guid flowId, string triggerKey);

    [LoggerMessage(EventId = 1027, Level = LogLevel.Warning, Message = "The trigger of run {RunId} failed, and it could not be found out whether the run was recorded or begun by another host. If it is open, it can be run later, at the latest by the next host that starts.")]
    public static partial void UnstartedRunNotClosed(ILogger logger, Exception ex, Guid runId);

    [LoggerMessage(EventId = 3040, Level = LogLevel.Warning, Message = "Could not find out which manifest version run {RunId} is pinned to, or park its step {StepKey}. The step is delivered again in a few seconds.")]
    public static partial void PinUnreadable(ILogger logger, Exception ex, string stepKey, Guid runId);

    [LoggerMessage(EventId = 3041, Level = LogLevel.Warning, Message = "Step {StepKey} of run {RunId} cannot run in this deployment ({Reason}: {Detail}). It is parked, and goes on by itself once it can.")]
    public static partial void StepParked(ILogger logger, string stepKey, Guid runId, Storage.RunBlockedReason reason, string? detail);

    [LoggerMessage(EventId = 3045, Level = LogLevel.Warning, Message = "Run {RunId} received step {StepKey}, which its manifest version {ManifestHash} does not have. The step is recorded as skipped. A host that does not honour pinned runs has sent it.")]
    public static partial void StepNotInPinnedVersion(ILogger logger, string stepKey, Guid runId, string manifestHash);

    [LoggerMessage(EventId = 3046, Level = LogLevel.Warning, Message = "Run {RunId} has to go on from step {StepKey}, but the manifest version it is pinned to is not available. Trying again in a minute.")]
    public static partial void ContinuationWaitsForVersion(ILogger logger, string stepKey, Guid runId);

    [LoggerMessage(EventId = 3047, Level = LogLevel.Debug, Message = "Step {StepKey} was delivered for run {RunId}, which retention has removed.")]
    public static partial void PurgedRunDelivered(ILogger logger, string stepKey, Guid runId);

    [LoggerMessage(EventId = 3048, Level = LogLevel.Warning, Message = "Could not make the parked steps of run {RunId} due at once. They are tried again later.")]
    public static partial void WakeParksFailed(ILogger logger, Exception ex, Guid runId);

    [LoggerMessage(EventId = 3042, Level = LogLevel.Error, Message = "The stored text of manifest version {ManifestHash} of flow {FlowId} does not match its hash. Runs that are pinned to it are parked and not executed.")]
    public static partial void ManifestIntegrityMismatch(ILogger logger, string manifestHash, Guid flowId);
}
