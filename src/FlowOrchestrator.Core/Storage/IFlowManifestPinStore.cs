namespace FlowOrchestrator.Core.Storage;

/// <summary>Stores manifest versions, which version each run is pinned to, and the steps that are parked.</summary>
/// <remarks>
/// <para>
/// Optional and separate from the run stores: a custom storage backend that does not implement it keeps working, but
/// <c>UseManifestPinning()</c> refuses to start on it. The SQL Server, PostgreSQL and in-memory backends implement it.
/// </para>
/// <para>
/// A run that is pinned finishes on the steps it started with, also when a new version of the flow is deployed. When a step of it needs
/// something the deployment does not have, the step is <b>parked</b>: its message is moved from the queue into a row, and a sweep sends
/// it again from time to time. All ages are measured with the store's clock.
/// </para>
/// </remarks>
public interface IFlowManifestPinStore
{
    /// <summary>Stores a version unless it is there already.</summary>
    /// <param name="version">The version.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes once the version is durable. Any number of callers may save the same one at once.</returns>
    Task SaveVersionAsync(FlowManifestVersion version, CancellationToken cancellationToken = default);

    /// <summary>Reads a version.</summary>
    /// <param name="flowId">The flow.</param>
    /// <param name="manifestHash">The name of the version.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The version, or <see langword="null"/> when it is not stored.</returns>
    Task<FlowManifestVersion?> GetVersionAsync(Guid flowId, string manifestHash, CancellationToken cancellationToken = default);

    /// <summary>Returns the stored versions of a flow, the newest first, with the number of runs still on each.</summary>
    /// <param name="flowId">The flow.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The versions; empty when none was stored.</returns>
    Task<IReadOnlyList<FlowVersionUsage>> GetVersionUsageAsync(Guid flowId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a run as <see cref="IFlowRunStore.StartRunAsync"/> does, pinned to a version in the same write.
    /// </summary>
    /// <param name="run">The run.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>Whether the run was created, or whose the id is. When the call fails, it can be made again with the same arguments.</returns>
    Task<PinnedRunStartResult> StartPinnedRunAsync(PinnedRunStart run, CancellationToken cancellationToken = default);

    /// <summary>Returns which version a run is pinned to.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The pin. A failure to read it is thrown, never reported as "not pinned".</returns>
    /// <remarks>Called once for each delivery of a step: a primary-key read whose cost does not grow with the run.</remarks>
    ValueTask<RunPin> GetRunPinAsync(Guid runId, CancellationToken cancellationToken = default);

    /// <summary>Lets a running run follow the latest manifest, and makes its parked steps due at once.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="expectedHash">The version the caller believes it is pinned to.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>What was found and done, in one transaction.</returns>
    Task<UnpinRunResult> TryUnpinRunAsync(Guid runId, string expectedHash, CancellationToken cancellationToken = default);

    /// <summary>Counts the running runs that are pinned.</summary>
    /// <param name="registeredFlowIds">The flows of this host.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The numbers for these flows and for all others.</returns>
    Task<PinnedRunCounts> CountPinnedRunsAsync(IReadOnlyCollection<Guid> registeredFlowIds, CancellationToken cancellationToken = default);

    /// <summary>Parks a step, unless it is running or over, or its run is.</summary>
    /// <param name="park">The step and its message.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>The first of the <see cref="ParkStepResult"/>s that holds. The step is parked for the last two only.</returns>
    /// <remarks>
    /// One transaction that serialises with completing the run, retrying the step, skipping it and claiming it. A step has at most one
    /// park. It gets a dispatch-ledger row if it has none: a run with a queued step is not completed. An operator's retry of the step deletes its park.
    /// </remarks>
    Task<ParkStepResult> ParkStepAsync(StepPark park, CancellationToken cancellationToken = default);

    /// <summary>Selects parked steps that are due, and sets when each is due next.</summary>
    /// <param name="registeredFlowIds">The flows of this host. Parks of other flows are left for a host that has them.</param>
    /// <param name="schedule">When steps are tried again and reported.</param>
    /// <param name="maxCount">The most rows to return.</param>
    /// <param name="cancellationToken">Cancels the selection.</param>
    /// <returns>The parks, each given to one caller. A step that is running is left out.</returns>
    /// <remarks>
    /// First deletes the due parks of steps that are over, and of runs that are, whatever their flow. When the run is over and the step has no
    /// status row, its dispatch-ledger row goes with the park: nothing would send the step any more, and the row would keep the run open
    /// if an operator reopened it by retrying another step. It stays when no step of the run has a status row: then there is nothing to retry, and a run
    /// without either would be taken for one that never started (<see cref="IFlowRunControlStore.TryTakeOverStaleIdempotencyKeyAsync"/>).
    /// </remarks>
    Task<IReadOnlyList<DuePark>> LeaseDueParksAsync(IReadOnlyCollection<Guid> registeredFlowIds, ParkSchedule schedule, int maxCount, CancellationToken cancellationToken = default);

    /// <summary>Returns the park of a step.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="stepKey">Runtime key of the step.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Its id, or <see langword="null"/> when the step is not parked.</returns>
    Task<Guid?> GetParkIdAsync(Guid runId, string stepKey, CancellationToken cancellationToken = default);

    /// <summary>Claims a step, provided its park is still the given one.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="stepKey">Runtime key of the step.</param>
    /// <param name="parkId">The park the message came from.</param>
    /// <param name="ownerId">Who claims it, for the lease.</param>
    /// <param name="leaseDuration">
    /// How long the lease lasts, as in <see cref="IFlowRunRuntimeStore.TryAcquireStepLeaseAsync"/>; <see langword="null"/> to claim the step without one, as
    /// <see cref="IFlowRunRuntimeStore.TryClaimStepAsync"/> does.
    /// </param>
    /// <param name="cancellationToken">Cancels the claim.</param>
    /// <returns>Whether the step was claimed, and its lease.</returns>
    /// <remarks>
    /// One transaction. Any number of messages of a park can be under way, and the first that starts the step ends it. A message that claimed
    /// the step first and looked at the park afterwards could end a worker's lease and leave the step with nobody to run it.
    /// </remarks>
    Task<ParkedStepClaim> TryClaimParkedStepAsync(Guid runId, string stepKey, Guid parkId, string ownerId, TimeSpan? leaseDuration, CancellationToken cancellationToken = default);

    /// <summary>Makes the parked steps of a run due at once, because the run is to end.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes once the write is durable.</returns>
    /// <remarks>Only once for each park: every replica calls this again and again until the run has ended.</remarks>
    Task WakeParksAsync(Guid runId, CancellationToken cancellationToken = default);

    /// <summary>Ends the park of a step that has started.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="stepKey">Runtime key of the step.</param>
    /// <param name="lease">The caller's lease on the step, or <see langword="null"/> when it was claimed without one.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes once the write is durable. Nothing happens when there is no park, or when the lease is not the step's current one any more.</returns>
    Task ClearParkAsync(Guid runId, string stepKey, StepLease? lease, CancellationToken cancellationToken = default);

    /// <summary>Returns parked steps of running runs, the oldest first.</summary>
    /// <param name="includeUnreported">Whether to include steps that have not been parked long enough to be reported.</param>
    /// <param name="take">The most items to return.</param>
    /// <param name="runId">Only the steps of this run, or <see langword="null"/> for those of all runs.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The items and how many there are in all.</returns>
    Task<BlockedRunPage> GetBlockedRunsAsync(bool includeUnreported, int take, Guid? runId = null, CancellationToken cancellationToken = default);
}
