using System.Collections.Concurrent;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.InMemory;

/// <summary>Manifest versions, pins and parked steps.</summary>
/// <remarks>Locks are taken in the order run gate, <c>_leaseGate</c>, <c>_parkGate</c>.</remarks>
internal sealed partial class InMemoryFlowRunStore : IFlowManifestPinStore
{
    /// <summary>What a dispatch-ledger row that was written for a park has for a job id, so that it does not read as unsent.</summary>
    private const string ParkedLedgerMarker = "(parked)";

    private readonly ConcurrentDictionary<(Guid FlowId, string Hash), FlowManifestVersion> _versions = new();
    private readonly ConcurrentDictionary<Guid, PinState> _pins = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, ParkState>> _parksByRun = new();
    private readonly Lock _parkGate = new();

    /// <inheritdoc/>
    public Task SaveVersionAsync(FlowManifestVersion version, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _versions.TryAdd((version.FlowId, version.ManifestHash), version with { CreatedAt = Clock.GetUtcNow() });
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<FlowManifestVersion?> GetVersionAsync(Guid flowId, string manifestHash, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_versions.TryGetValue((flowId, manifestHash), out var version) ? version : null);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<FlowVersionUsage>> GetVersionUsageAsync(Guid flowId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var active = PinnedRunningRuns().Where(run => run.Run.FlowId == flowId).CountBy(run => run.Hash).ToDictionary(StringComparer.Ordinal);
        return Task.FromResult<IReadOnlyList<FlowVersionUsage>>(
        [
            .. _versions.Values
                .Where(version => version.FlowId == flowId)
                .OrderByDescending(version => version.CreatedAt).ThenBy(version => version.ManifestHash, StringComparer.Ordinal)
                .Select(version => new FlowVersionUsage
                {
                    ManifestHash = version.ManifestHash,
                    FlowVersion = version.FlowVersion,
                    CreatedAt = version.CreatedAt,
                    ActiveRuns = active.GetValueOrDefault(version.ManifestHash)
                })
        ]);
    }

    /// <inheritdoc/>
    public Task<PinnedRunStartResult> StartPinnedRunAsync(PinnedRunStart run, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (RunGate(run.RunId))
        {
            if (_runs.TryGetValue(run.RunId, out var existing))
            {
                var isSame = existing.FlowId == run.FlowId && _pins.TryGetValue(run.RunId, out var pin) && pin.Hash == run.ManifestHash;
                return Task.FromResult(isSame ? PinnedRunStartResult.AlreadyStarted : PinnedRunStartResult.RunIdInUse);
            }

            // The pin first: nobody may see the run without it.
            _pins[run.RunId] = new PinState(run.ManifestHash, run.FlowVersion);
            _ = StartRunAsync(run.FlowId, run.FlowName, run.RunId, run.TriggerKey, run.TriggerDataJson, run.JobId, run.SourceRunId);
            return Task.FromResult(PinnedRunStartResult.Started);
        }
    }

    /// <inheritdoc/>
    public ValueTask<RunPin> GetRunPinAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _pins.TryGetValue(runId, out var pin);
        return ValueTask.FromResult(new RunPin
        {
            RunExists = _runs.ContainsKey(runId),
            ManifestHash = pin?.Hash,
            FlowVersion = pin?.FlowVersion,
            HasParks = _parksByRun.TryGetValue(runId, out var parks) && !parks.IsEmpty
        });
    }

    /// <inheritdoc/>
    public Task<UnpinRunResult> TryUnpinRunAsync(Guid runId, string expectedHash, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (RunGate(runId))
        {
            if (!_runs.TryGetValue(runId, out var run))
            {
                return Task.FromResult(UnpinRunResult.NotFound);
            }

            if (!IsRunning(run))
            {
                return Task.FromResult(UnpinRunResult.NotRunning);
            }

            var pinned = _pins.TryGetValue(runId, out var pin) && pin.Hash is not null;
            if (pinned && pin!.Hash != expectedHash)
            {
                return Task.FromResult(UnpinRunResult.Conflict);
            }

            if (pinned)
            {
                _pins[runId] = pin! with { Hash = null };
            }

            lock (_parkGate)
            {
                foreach (var park in ParksOf(runId))
                {
                    park.NextAttemptAt = Clock.GetUtcNow();
                }
            }

            return Task.FromResult(pinned ? UnpinRunResult.Unpinned : UnpinRunResult.AlreadyUnpinned);
        }
    }

    /// <inheritdoc/>
    public Task<PinnedRunCounts> CountPinnedRunsAsync(IReadOnlyCollection<Guid> registeredFlowIds, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var counts = PinnedRunningRuns().CountBy(run => registeredFlowIds.Contains(run.Run.FlowId)).ToDictionary();
        return Task.FromResult(new PinnedRunCounts { OfRegisteredFlows = counts.GetValueOrDefault(true), OfOtherFlows = counts.GetValueOrDefault(false) });
    }

    /// <inheritdoc/>
    public Task<ParkStepResult> ParkStepAsync(StepPark park, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = (park.RunId, park.StepKey);
        lock (RunGate(park.RunId))
        {
            if (!_runs.TryGetValue(park.RunId, out var run) || !IsRunning(run))
            {
                return Task.FromResult(ParkStepResult.RunEnded);
            }

            lock (_leaseGate)
            {
                var now = Clock.GetUtcNow();
                if (_steps.TryGetValue(key, out var step) && IsTerminal(step.Status))
                {
                    return Task.FromResult(ParkStepResult.StepFinished);
                }

                if (IsHeld(key, now))
                {
                    return Task.FromResult(ParkStepResult.StepRunning);
                }

                if (park.ParkId is { } parkId && !IsParkedAs(key, parkId))
                {
                    return Task.FromResult(ParkStepResult.ParkEnded);
                }

                if (_runControls.TryGetValue(park.RunId, out var control)
                    && (control.CancelRequested || control.TimedOutAtUtc is not null || control.TimeoutAtUtc <= now))
                {
                    return Task.FromResult(ParkStepResult.RunTerminating);
                }

                lock (_parkGate)
                {
                    var parks = _parksByRun.GetOrAdd(park.RunId, static _ => new(StringComparer.Ordinal));
                    if (parks.TryGetValue(park.StepKey, out var existing))
                    {
                        existing.Park = existing.Park with { Reason = park.Reason, Detail = park.Detail };
                        return Task.FromResult(ParkStepResult.AlreadyParked);
                    }

                    parks[park.StepKey] = new ParkState { Id = Guid.NewGuid(), Park = park, FirstParkedAt = now, NextAttemptAt = now + park.FirstDelay };
                }

                if (_stepDispatches.TryAdd(key, new DispatchEntry(ParkedLedgerMarker, now, Token: Guid.Empty)))
                {
                    _dispatchesByRun.GetOrAdd(park.RunId, _newRunStringSet).TryAdd(park.StepKey, 0);
                }

                return Task.FromResult(ParkStepResult.Parked);
            }
        }
    }

    /// <inheritdoc/>
    /// <remarks>O(parked steps).</remarks>
    public Task<IReadOnlyList<DuePark>> LeaseDueParksAsync(IReadOnlyCollection<Guid> registeredFlowIds, ParkSchedule schedule, int maxCount, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var due = new List<DuePark>();
        foreach (var (runId, parks) in _parksByRun)
        {
            lock (RunGate(runId))
            {
                lock (_leaseGate)
                {
                    lock (_parkGate)
                    {
                        LeaseDueParksOf(runId, parks, registeredFlowIds, schedule, maxCount, due);
                    }
                }
            }
        }

        return Task.FromResult<IReadOnlyList<DuePark>>(due);
    }

    private void LeaseDueParksOf(
        Guid runId, ConcurrentDictionary<string, ParkState> parks, IReadOnlyCollection<Guid> registeredFlowIds, ParkSchedule schedule, int maxCount, List<DuePark> due)
    {
        var now = Clock.GetUtcNow();
        var isRunOver = !_runs.TryGetValue(runId, out var run) || !IsRunning(run);
        foreach (var (stepKey, state) in parks.Where(park => park.Value.NextAttemptAt <= now))
        {
            var key = (runId, stepKey);
            var hasRow = _steps.TryGetValue(key, out var step);
            if (isRunOver || (hasRow && IsTerminal(step!.Status)))
            {
                parks.TryRemove(stepKey, out _);
                if (isRunOver && !hasRow && _stepKeysByRun.TryGetValue(runId, out var rows) && !rows.IsEmpty)
                {
                    // Not by ReleaseDispatchAsync: it takes the run gate, which comes before the two locks held here, and is another one when the run has been removed.
                    RemoveDispatch(runId, stepKey);
                }

                continue;
            }

            if (due.Count >= maxCount || !registeredFlowIds.Contains(state.Park.FlowId) || IsHeld(key, now))
            {
                continue;
            }

            var age = now - state.FirstParkedAt;
            var delay = age / 4;
            delay = delay < schedule.MinDelay ? schedule.MinDelay : delay > schedule.MaxDelay ? schedule.MaxDelay : delay;
            state.NextAttemptAt = now + delay;
            var reportNow = !state.IsReported && age >= schedule.ReportAfter;
            state.IsReported |= reportNow;
            due.Add(new DuePark
            {
                ParkId = state.Id,
                RunId = runId,
                FlowId = state.Park.FlowId,
                StepKey = stepKey,
                StepType = state.Park.StepType,
                InputsJson = state.Park.InputsJson,
                PrincipalId = state.Park.PrincipalId,
                Reason = state.Park.Reason,
                Detail = state.Park.Detail,
                ParkedFor = age,
                ReportNow = reportNow
            });
        }
    }

    /// <inheritdoc/>
    public Task<Guid?> GetParkIdAsync(Guid runId, string stepKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_parksByRun.TryGetValue(runId, out var parks) && parks.TryGetValue(stepKey, out var park) ? park.Id : (Guid?)null);
    }

    /// <inheritdoc/>
    public async Task<ParkedStepClaim> TryClaimParkedStepAsync(
        Guid runId, string stepKey, Guid parkId, string ownerId, TimeSpan? leaseDuration, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<StepLease?>? leased = null;
        Task<bool>? claimed = null;
        lock (_leaseGate)
        {
            lock (_parkGate)
            {
                if (IsParkedAs((runId, stepKey), parkId))
                {
                    leased = leaseDuration is { } duration ? TryAcquireStepLeaseAsync(runId, stepKey, ownerId, duration) : null;
                    claimed = leaseDuration is null ? TryClaimStepAsync(runId, stepKey) : null;
                }
            }
        }

        var lease = leased is null ? null : await leased.ConfigureAwait(false);
        return new ParkedStepClaim { Claimed = lease is not null || (claimed is not null && await claimed.ConfigureAwait(false)), Lease = lease };
    }

    /// <inheritdoc/>
    public Task WakeParksAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_parkGate)
        {
            foreach (var park in ParksOf(runId).Where(park => !park.IsWoken))
            {
                park.IsWoken = true;
                park.NextAttemptAt = Clock.GetUtcNow();
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task ClearParkAsync(Guid runId, string stepKey, StepLease? lease, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_leaseGate)
        {
            if (lease is null || (_leases.TryGetValue((runId, stepKey), out var current) && current.ExpiresAt is not null && current.Fence == lease.Fence))
            {
                DeletePark(runId, stepKey);
            }
        }

        return Task.CompletedTask;
    }

    private void DeletePark(Guid runId, string stepKey)
    {
        lock (_parkGate)
        {
            if (_parksByRun.TryGetValue(runId, out var parks))
            {
                parks.TryRemove(stepKey, out _);
            }
        }
    }

    /// <inheritdoc/>
    public Task<BlockedRunPage> GetBlockedRunsAsync(bool includeUnreported, int take, Guid? runId = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_parkGate)
        {
            var parks = _parksByRun
                .Where(entry => _runs.TryGetValue(entry.Key, out var run) && IsRunning(run))
                .SelectMany(entry => entry.Value.Values)
                .Where(park => (includeUnreported || park.IsReported) && (runId is null || park.Park.RunId == runId))
                .OrderBy(park => park.FirstParkedAt).ThenBy(park => park.Park.RunId).ThenBy(park => park.Park.StepKey, StringComparer.Ordinal)
                .ToList();
            return Task.FromResult(new BlockedRunPage
            {
                TotalCount = parks.Count,
                Items =
                [
                    .. parks.Take(take).Select(park => new BlockedStep
                    {
                        RunId = park.Park.RunId,
                        FlowId = park.Park.FlowId,
                        StepKey = park.Park.StepKey,
                        Reason = park.Park.Reason,
                        Detail = park.Park.Detail,
                        FirstParkedAt = park.FirstParkedAt,
                        IsReported = park.IsReported
                    })
                ]
            });
        }
    }

    private static bool IsRunning(FlowRunRecord run) => string.Equals(run.Status, nameof(StepStatus.Running), StringComparison.Ordinal);

    /// <summary>Whether a worker holds the step. A claim without a lease, or whose lease does not expire, is held.</summary>
    private bool IsHeld((Guid RunId, string StepKey) key, DateTimeOffset now)
        => _stepClaims.ContainsKey(key) && !(_leases.TryGetValue(key, out var lease) && lease.ExpiresAt < now);

    private bool IsParked((Guid RunId, string StepKey) key)
        => _parksByRun.TryGetValue(key.RunId, out var parks) && parks.ContainsKey(key.StepKey);

    private bool IsParkedAs((Guid RunId, string StepKey) key, Guid parkId)
        => _parksByRun.TryGetValue(key.RunId, out var parks) && parks.TryGetValue(key.StepKey, out var park) && park.Id == parkId;

    private IEnumerable<ParkState> ParksOf(Guid runId) => _parksByRun.TryGetValue(runId, out var parks) ? parks.Values : [];

    private IEnumerable<(FlowRunRecord Run, string Hash)> PinnedRunningRuns()
    {
        foreach (var (runId, pin) in _pins)
        {
            if (pin.Hash is { } hash && _runs.TryGetValue(runId, out var run) && IsRunning(run))
            {
                yield return (run, hash);
            }
        }
    }

    private sealed record PinState(string? Hash, string FlowVersion);

    /// <summary>A parked step; changed only under <c>_parkGate</c>.</summary>
    private sealed class ParkState
    {
        public required Guid Id { get; init; }

        public required StepPark Park { get; set; }

        public required DateTimeOffset FirstParkedAt { get; init; }

        public DateTimeOffset NextAttemptAt { get; set; }

        public bool IsWoken { get; set; }

        public bool IsReported { get; set; }
    }
}
