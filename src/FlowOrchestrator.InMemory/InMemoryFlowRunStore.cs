using System.Buffers;
using System.Collections.Concurrent;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.Storage.Internal;

namespace FlowOrchestrator.InMemory;

/// <summary>
/// Thread-safe in-memory implementation of all run storage interfaces.
/// Uses <see cref="System.Collections.Concurrent.ConcurrentDictionary{TKey,TValue}"/> for concurrent access.
/// All data is held in process memory and lost on restart.
/// </summary>
internal sealed partial class InMemoryFlowRunStore :
    IFlowRunStore,
    IFlowRunRuntimeStore,
    IFlowRunControlStore,
    IFlowRetentionStore
{
    private readonly IFlowStore? _flowStore;

    /// <summary>Creates a standalone store; <see cref="GetStatisticsAsync"/> derives its flow count from runs.</summary>
    public InMemoryFlowRunStore()
    {
    }

    /// <summary>Creates a store whose <see cref="DashboardStatistics.TotalFlows"/> counts enabled definitions in <paramref name="flowStore"/>.</summary>
    /// <param name="flowStore">The flow definition store registered alongside this run store.</param>
    public InMemoryFlowRunStore(IFlowStore flowStore)
    {
        _flowStore = flowStore;
    }

    /// <summary>
    /// Clock that stamps claims and judges their age in <see cref="ReleaseOrphanedClaimsAsync"/>; a seam for
    /// tests, the system clock otherwise.
    /// </summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    private readonly ConcurrentDictionary<Guid, FlowRunRecord> _runs = new();
    private readonly ConcurrentDictionary<(Guid RunId, string StepKey), FlowStepRecord> _steps = new();
    private readonly ConcurrentDictionary<(Guid RunId, string StepKey, int Attempt), FlowStepAttemptRecord> _stepAttempts = new();
    private readonly ConcurrentDictionary<(Guid RunId, string StepKey), int> _stepAttemptCounters = new();
    // Value: when the claim was taken (UTC), read by ReleaseOrphanedClaimsAsync.
    private readonly ConcurrentDictionary<(Guid RunId, string StepKey), DateTimeOffset> _stepClaims = new();
    // Execution leases (2.0, RFC C1), next to the claim they qualify: a claim without an entry is permanent.
    // Every lease transition (acquire, takeover, renew, release, pin, fenced completion, sweep) runs under
    // _leaseGate, so a takeover and a fenced completion of one step serialise. ExpiresAt is null once the lease
    // is no longer live; the entry is kept so the fence keeps rising across attempts.
    private readonly ConcurrentDictionary<(Guid RunId, string StepKey), LeaseState> _leases = new();
    private readonly Lock _leaseGate = new();
    // Value: the runtime job id (null until annotated) and when the row was recorded or last leased.
    private readonly ConcurrentDictionary<(Guid RunId, string StepKey), DispatchEntry> _stepDispatches = new();
    private readonly ConcurrentDictionary<Guid, FlowRunControlRecord> _runControls = new();

    // Cached completed tasks for the point-lookup reads, which run on the engine's per-step-completion
    // path: Task.FromResult(bool) allocates a fresh Task on every call.
    private static readonly Task<bool> TrueTask = Task.FromResult(true);
    private static readonly Task<bool> FalseTask = Task.FromResult(false);
    // Value: the run the key maps to and when it was registered on Clock, read by TryTakeOverStaleIdempotencyKeyAsync.
    private readonly ConcurrentDictionary<(Guid FlowId, string TriggerKey, string IdempotencyKey), IdempotencyReservation> _idempotency = new();

    // ── Secondary per-run indexes ─────────────────────────────────────────────
    //
    // Engine hot-path methods (GetStepStatusesAsync / GetClaimedStepKeysAsync /
    // GetDispatchedStepKeysAsync / GetRunDetailAsync) used to scan the global
    // ConcurrentDictionaries above with a `Where(k => k.RunId == runId)` filter.
    // That's O(total_steps_in_history) per call — fine for the unit-test scale,
    // but throughput degrades linearly as run history grows in long-lived
    // processes. The engine calls these methods 2x per step completion, so the
    // cost compounds.
    //
    // The secondary indexes below are (Guid runId) → set of step keys for that
    // run. They are maintained alongside the flat dictionaries on every write,
    // and read by the hot-path methods to enumerate just one run's keys in
    // O(steps_in_run). Concurrency: each per-run inner dictionary is its own
    // ConcurrentDictionary, so concurrent step starts / claims / dispatches on
    // the SAME run are race-safe; eventual consistency between the flat dict
    // and the index is acceptable because the engine reads after writing on
    // the same logical thread.
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, byte>> _stepKeysByRun = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, byte>> _claimsByRun = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, byte>> _dispatchesByRun = new();

    // Keys that were written with a Running or Pending status, per run: the index behind
    // HasRunningOrPendingStepAsync. Pruned lazily by that reader — a key whose row is no longer open is
    // removed when it is next looked at — so the set tracks the open steps plus the few closed since the last
    // check, not the run's length. A writer that forgets to add a key can only make the reader answer false
    // too early, which costs the engine a full status read and nothing else.
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, byte>> _openStepsByRun = new();

    private static readonly Func<Guid, ConcurrentDictionary<string, byte>> _newRunStringSet =
        static _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

    // Per-run, per-loop low-water mark behind CountSettledIterationsAsync (#302): every iteration below
    // SettledPrefix is settled. Keyed by run first so RetryStepAsync / ResetCascadeSkippedDependentsAsync can
    // invalidate one run's loops, and CleanupAsync drop them, without scanning other runs.
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, LoopProgress>> _loopProgressByRun = new();

    private static readonly Func<Guid, ConcurrentDictionary<string, LoopProgress>> _newRunLoopProgress =
        static _ => new ConcurrentDictionary<string, LoopProgress>(StringComparer.Ordinal);

    private static readonly Func<string, LoopProgress> _newLoopProgress = static _ => new LoopProgress();

    public Task<FlowRunRecord> StartRunAsync(Guid flowId, string flowName, Guid runId, string triggerKey, string? triggerData, string? jobId, Guid? sourceRunId = null)
    {
        var record = new FlowRunRecord
        {
            Id = runId,
            FlowId = flowId,
            FlowName = flowName,
            Status = "Running",
            TriggerKey = triggerKey,
            TriggerDataJson = triggerData,
            BackgroundJobId = jobId,
            StartedAt = DateTimeOffset.UtcNow,
            SourceRunId = sourceRunId
        };
        _runs[runId] = record;
        return Task.FromResult(record);
    }

    public Task<IReadOnlyList<FlowRunRecord>> GetDerivedRunsAsync(Guid sourceRunId)
    {
        IReadOnlyList<FlowRunRecord> result = _runs.Values
            .Where(r => r.SourceRunId == sourceRunId)
            .OrderByDescending(r => r.StartedAt)
            .ToList();
        return Task.FromResult(result);
    }

    public Task RecordStepStartAsync(Guid runId, string stepKey, string stepType, string? inputJson, string? jobId)
        => RecordStepStartAsync(runId, stepKey, stepType, inputJson, jobId, serverId: null);

    /// <inheritdoc/>
    public Task RecordStepStartAsync(Guid runId, string stepKey, string stepType, string? inputJson, string? jobId, string? serverId)
    {
        var key = (runId, stepKey);
        var attempt = _stepAttemptCounters.AddOrUpdate(key, 1, static (_, current) => current + 1);
        var startedAt = DateTimeOffset.UtcNow;

        _stepAttempts[(runId, stepKey, attempt)] = new FlowStepAttemptRecord
        {
            RunId = runId,
            StepKey = stepKey,
            Attempt = attempt,
            StepType = stepType,
            Status = "Running",
            InputJson = inputJson,
            JobId = jobId,
            ServerId = serverId,
            StartedAt = startedAt
        };

        // The SQL Server / PostgreSQL upserts leave EvaluationTraceJson untouched on a restart (and
        // RecordSkippedStepAsync COALESCEs a null trace into the existing one), so carry it over instead
        // of dropping it with the replaced record.
        _steps.TryGetValue(key, out var previous);
        _steps[key] = new FlowStepRecord
        {
            RunId = runId,
            StepKey = stepKey,
            StepType = stepType,
            InputJson = inputJson,
            OutputJson = null,
            ErrorMessage = null,
            JobId = jobId,
            Status = "Running",
            StartedAt = startedAt,
            CompletedAt = null,
            AttemptCount = attempt,
            EvaluationTraceJson = previous?.EvaluationTraceJson
        };

        // Maintain the per-run secondary index so GetStepStatusesAsync and
        // GetRunDetailAsync can enumerate without scanning _steps globally.
        _stepKeysByRun.GetOrAdd(runId, _newRunStringSet).TryAdd(stepKey, 0);
        NoteOpen(runId, stepKey);

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The start puts a new record in the place of the old one. It does so under the old one's lock, so that <see cref="TryCompleteRunningStepAsync"/>, which does not
    /// hold the lease, ends the step either before, and it stays ended, or after. The record's lock comes before that of the leases, as in <see cref="RetryStepAsync"/>.
    /// </remarks>
    public Task<bool> TryRecordLeasedStepStartAsync(StepLease lease, string stepType, string? inputJson, string? jobId, string? serverId)
    {
        var key = (lease.RunId, lease.StepKey);
        while (_steps.TryGetValue(key, out var step))
        {
            lock (step)
            {
                if (_steps.TryGetValue(key, out var current) && ReferenceEquals(current, step))
                {
                    return IsTerminal(step.Status) ? FalseTask : StartUnderLease();
                }
            }
        }

        return StartUnderLease();

        Task<bool> StartUnderLease()
        {
            lock (_leaseGate)
            {
                if (!_leases.TryGetValue(key, out var state) || state.Fence != lease.Fence || !_stepClaims.ContainsKey(key))
                {
                    return FalseTask;
                }

                RecordStepStartAsync(lease.RunId, lease.StepKey, stepType, inputJson, jobId, serverId);
                return TrueTask;
            }
        }
    }

    public Task RecordStepCompleteAsync(Guid runId, string stepKey, string status, string? outputJson, string? errorMessage)
    {
        var completedAt = DateTimeOffset.UtcNow;

        if (_steps.TryGetValue((runId, stepKey), out var step))
        {
            step.Status = status;
            step.OutputJson = outputJson;
            step.ErrorMessage = errorMessage;
            step.CompletedAt = completedAt;
            if (IsOpenStatus(status))
            {
                NoteOpen(runId, stepKey);
            }
        }

        // The latest attempt number is already tracked in _stepAttemptCounters
        // by RecordStepStartAsync — no need to scan _stepAttempts.Values to
        // find it. O(1) lookup vs O(total_attempts_in_history).
        if (_stepAttemptCounters.TryGetValue((runId, stepKey), out var latestAttemptNum)
            && _stepAttempts.TryGetValue((runId, stepKey, latestAttemptNum), out var latestAttempt))
        {
            latestAttempt.Status = status;
            latestAttempt.OutputJson = outputJson;
            latestAttempt.ErrorMessage = errorMessage;
            latestAttempt.CompletedAt = completedAt;
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<bool> TryCompleteRunningStepAsync(Guid runId, string stepKey, string status, string? outputJson, string? errorMessage)
    {
        while (_steps.TryGetValue((runId, stepKey), out var step))
        {
            // The record lock serialises every conditional transition of this step (this method, RetryStepAsync and
            // TryRecordLeasedStepStartAsync), so two concurrent settles can never both observe Running.
            lock (step)
            {
                // Another one when the step has been started again since; then look at that.
                if (_steps.TryGetValue((runId, stepKey), out var current) && ReferenceEquals(current, step))
                {
                    return CompleteRunningStep(step, status, outputJson, errorMessage);
                }
            }
        }

        return FalseTask;
    }

    /// <summary>Ends a step that is Running. The caller holds the record's lock.</summary>
    private Task<bool> CompleteRunningStep(FlowStepRecord step, string status, string? outputJson, string? errorMessage)
    {
        if (!string.Equals(step.Status, "Running", StringComparison.Ordinal))
        {
            return FalseTask;
        }

        var completedAt = DateTimeOffset.UtcNow;
        step.Status = status;
        step.OutputJson = outputJson;
        step.ErrorMessage = errorMessage;
        step.CompletedAt = completedAt;

        var key = (step.RunId, step.StepKey);
        if (_stepAttemptCounters.TryGetValue(key, out var latestAttemptNum)
            && _stepAttempts.TryGetValue((step.RunId, step.StepKey, latestAttemptNum), out var latestAttempt))
        {
            latestAttempt.Status = status;
            latestAttempt.OutputJson = outputJson;
            latestAttempt.ErrorMessage = errorMessage;
            latestAttempt.CompletedAt = completedAt;
        }

        return TrueTask;
    }

    public Task CompleteRunAsync(Guid runId, string status)
    {
        if (_runs.TryGetValue(runId, out var run))
        {
            run.Status = status;
            run.CompletedAt = DateTimeOffset.UtcNow;
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<bool> CompleteRunIfActiveAsync(Guid runId, string status)
    {
        // Serialise the check-then-set on the run record so two concurrent completers (graph
        // continuation + timeout sweep) can never both observe Running and both transition it.
        if (!_runs.TryGetValue(runId, out var run))
        {
            return Task.FromResult(false);
        }

        lock (run)
        {
            if (!string.Equals(run.Status, "Running", StringComparison.Ordinal))
            {
                return Task.FromResult(false);
            }

            run.Status = status;
            run.CompletedAt = DateTimeOffset.UtcNow;
            return Task.FromResult(true);
        }
    }

    /// <summary>
    /// The lock that serialises completing a run with the writes that reopen or skip its steps: the run's record, or one object
    /// for all runs that have none.
    /// </summary>
    /// <remarks>Taken before a step's record and before <c>_leaseGate</c>, never after them.</remarks>
    private object RunGate(Guid runId) => _runs.TryGetValue(runId, out var run) ? run : _gateOfUnknownRuns;

    private readonly object _gateOfUnknownRuns = new();

    /// <inheritdoc/>
    /// <remarks>
    /// O(steps in the run), once per completed run. A step's start and end are not serialised with this: a step that has started has
    /// a ledger row, so it reads either as not started or as open, and both refuse.
    /// </remarks>
    public Task<bool> TryCompleteRunAsync(RunCompletion completion)
    {
        var runId = completion.RunId;
        lock (RunGate(runId))
        {
            if (!_runs.TryGetValue(runId, out var run)
                || !string.Equals(run.Status, "Running", StringComparison.Ordinal)
                || HasUnfinishedStep(_dispatchesByRun, runId, completion.IgnoresUnstartedSteps)
                || HasUnfinishedStep(_claimsByRun, runId, completion.IgnoresUnstartedSteps)
                || HasUnfinishedStep(_stepKeysByRun, runId, ignoreUnstarted: true)
                || (completion.DecidedOn is { } decidedOn && !HasExactlySteps(runId, decidedOn)))
            {
                return FalseTask;
            }

            run.Status = completion.Status;
            run.CompletedAt = DateTimeOffset.UtcNow;
            return TrueTask;
        }
    }

    /// <summary>Whether one of the run's keys in <paramref name="index"/> has an open row, or none at all.</summary>
    private bool HasUnfinishedStep(ConcurrentDictionary<Guid, ConcurrentDictionary<string, byte>> index, Guid runId, bool ignoreUnstarted)
        => index.TryGetValue(runId, out var keys)
            && keys.Any(key => _steps.TryGetValue((runId, key.Key), out var step) ? IsOpenStatus(step.Status) : !ignoreUnstarted);

    private bool HasExactlySteps(Guid runId, IReadOnlyDictionary<string, StepStatus> expected)
    {
        var rows = 0;
        if (_stepKeysByRun.TryGetValue(runId, out var keys))
        {
            foreach (var key in keys)
            {
                if (!_steps.TryGetValue((runId, key.Key), out var step))
                {
                    continue;
                }

                if (!expected.TryGetValue(key.Key, out var status) || ParseStepStatus(step.Status) != status)
                {
                    return false;
                }

                rows++;
            }
        }

        return rows == expected.Count;
    }

    public Task<IReadOnlyList<FlowRunRecord>> GetRunsAsync(Guid? flowId = null, int skip = 0, int take = 50)
    {
        IReadOnlyList<FlowRunRecord> result = ApplyRunsFilter(flowId, null, null, null, null, deepSearch: true)
            .OrderByDescending(r => r.StartedAt)
            .Skip(skip).Take(take)
            .ToList();
        return Task.FromResult(result);
    }

    public Task<(IReadOnlyList<FlowRunRecord> Runs, int TotalCount)> GetRunsPageAsync(
        Guid? flowId = null,
        string? status = null,
        int skip = 0,
        int take = 50,
        string? search = null)
        => GetRunsPageAsync(flowId, status, skip, take, search, deepSearch: true);

    public Task<(IReadOnlyList<FlowRunRecord> Runs, int TotalCount)> GetRunsPageAsync(
        Guid? flowId,
        string? status,
        int skip,
        int take,
        string? search,
        bool deepSearch,
        DateTimeOffset? startedFrom = null,
        DateTimeOffset? startedTo = null)
    {
        var filtered = ApplyRunsFilter(flowId, status, search, startedFrom, startedTo, deepSearch).OrderByDescending(r => r.StartedAt).ToList();
        var totalCount = filtered.Count;
        IReadOnlyList<FlowRunRecord> runs = filtered.Skip(skip).Take(take).ToList();
        return Task.FromResult((runs, totalCount));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Mirrors the SQL providers' semantics so dashboard behaviour does not depend on the backend: a
    /// run id is an exact lookup, a GUID-shaped text term matches the id by equality, text matches only
    /// the run's own columns unless <see cref="RunSearchQuery.IncludeStepPayloads"/> is set, and the
    /// total is counted only for queries without a text or run-id term.
    /// </remarks>
    public Task<RunSearchPage> SearchRunsAsync(RunSearchQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();

        // A run id is a direct dictionary hit, mirroring the SQL providers' key seek.
        IEnumerable<FlowRunRecord> candidates = query.RunId is { } runId
            ? (_runs.TryGetValue(runId, out var single) ? [single] : [])
            : _runs.Values;

        var text = query.HasText ? query.Text!.Trim() : null;
        Guid? textId = text is not null && Guid.TryParse(text, out var parsed) ? parsed : null;
        // An id prefix matches at any age, like the SQL providers' separate IdText seek.
        var idPrefix = text is not null && textId is null && RunSearchQuery.IsRunIdPrefix(text) ? text : null;

        var matches = new List<FlowRunRecord>();
        // foreach, not .Where(): the predicate captures text/textId/idPrefix/query, so a lambda allocates a
        // closure per search over every stored run; CLAUDE.md hot-path rule (no LINQ with a closure in a loop).
        foreach (var run in candidates)
        {
            if (!MatchesNonWindowFilters(run, query))
                continue;
            var inWindow = MatchesWindow(run, query);
            if (text is null ? inWindow
                : (inWindow && MatchesRunText(run, text, textId, query.IncludeStepPayloads))
                  || (idPrefix is not null && IdStartsWithIgnoreCase(run.Id, idPrefix)))
            {
                matches.Add(run);
            }
        }

        // StartedAt descending, then Id ascending: the same total order RunSearchCursor.Precedes uses, so
        // a cursor taken from one page continues exactly after its last row.
        matches.Sort(static (a, b) => b.StartedAt != a.StartedAt ? b.StartedAt.CompareTo(a.StartedAt) : a.Id.CompareTo(b.Id));

        // The total covers the plain filters, not the cursor: it is the size of the whole list.
        int? total = query.CountsTotal ? matches.Count : null;
        var start = 0;
        if (query.After is { } after)
        {
            // Binary search for the first row after the cursor: the list is sorted in cursor order.
            int lo = 0, hi = matches.Count;
            while (lo < hi)
            {
                var mid = (lo + hi) >>> 1;
                if (after.Precedes(matches[mid])) hi = mid;
                else lo = mid + 1;
            }

            start = lo;
        }

        var skip = Math.Max(0, query.Skip);
        var take = Math.Clamp(query.Take, 0, int.MaxValue - 1);
        start = (int)Math.Min((long)start + skip, matches.Count);
        var rows = matches.GetRange(start, (int)Math.Min((long)take + 1, matches.Count - start));
        var cap = query.EffectiveTotalCountCap;
        if (total is { } exact && cap is { } limit && exact > limit)
            total = limit + 1;   // what a capped COUNT over TOP (cap + 1) reports
        return Task.FromResult(RunSearchPage.FromRows(rows, take, total, cap));
    }

    private static bool MatchesNonWindowFilters(FlowRunRecord run, RunSearchQuery query)
    {
        if (query.FlowId.HasValue && run.FlowId != query.FlowId.Value)
            return false;
        if (!string.IsNullOrWhiteSpace(query.Status) && !string.Equals(run.Status, query.Status, StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private static bool MatchesWindow(FlowRunRecord run, RunSearchQuery query)
    {
        if (query.StartedFrom.HasValue && run.StartedAt < query.StartedFrom.Value)
            return false;
        if (query.StartedTo.HasValue && run.StartedAt > query.StartedTo.Value)
            return false;
        return true;
    }

    /// <summary>
    /// Returns whether the canonical <c>D</c> form of <paramref name="id"/> starts with
    /// <paramref name="prefix"/>, ignoring case, without allocating the formatted id.
    /// </summary>
    private static bool IdStartsWithIgnoreCase(Guid id, string prefix)
    {
        Span<char> buffer = stackalloc char[GuidDFormatLength];
        return id.TryFormat(buffer, out var written, "D")
            && buffer[..written].StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private bool MatchesRunText(FlowRunRecord run, string text, Guid? textId, bool includeStepPayloads)
    {
        var idMatches = textId.HasValue ? run.Id == textId.Value : IdContainsIgnoreCase(run.Id, text);
        if (idMatches
            || ContainsIgnoreCase(run.FlowName, text)
            || ContainsIgnoreCase(run.TriggerKey, text)
            || ContainsIgnoreCase(run.Status, text)
            || ContainsIgnoreCase(run.BackgroundJobId, text))
        {
            return true;
        }

        return includeStepPayloads && MatchesStepRows(run.Id, text);
    }

    /// <inheritdoc/>
    public Task<FlowRunRecord?> GetRunAsync(Guid runId)
        // Header only: no step enumeration, no attempt materialisation. Cloned for the same reason
        // as GetRunDetailAsync — the write path mutates the stored record in place, so a caller
        // holding the live instance sees Status and CompletedAt change under it.
        => Task.FromResult(_runs.TryGetValue(runId, out var run) ? CloneRunRecord(run) : null);

    /// <summary>
    /// Test seam: applies <paramref name="mutate"/> to the stored run header in place.
    /// </summary>
    /// <param name="runId">The run to mutate.</param>
    /// <param name="mutate">Mutation applied to the live record (e.g. back-dating <c>CompletedAt</c>).</param>
    /// <returns><see langword="true"/> when the run exists and was mutated.</returns>
    /// <remarks>
    /// Retention and time-series tests need timestamps the public API cannot produce (a run that
    /// completed 30 days ago). They used to arrange that by mutating the record a read returned,
    /// which only worked while the reads leaked the live instance; they no longer do.
    /// </remarks>
    internal bool TryMutateRunForTests(Guid runId, Action<FlowRunRecord> mutate)
    {
        if (!_runs.TryGetValue(runId, out var run))
        {
            return false;
        }

        mutate(run);
        return true;
    }

    /// <summary>Returns <see langword="true"/> while the store still holds a run with <paramref name="runId"/>.</summary>
    /// <remarks>Lets <see cref="InMemoryFlowSignalStore"/> follow this store's retention sweep.</remarks>
    internal bool ContainsRun(Guid runId) => _runs.ContainsKey(runId);

    /// <inheritdoc/>
    public Task<FlowStepRecord?> GetStepAsync(Guid runId, string stepKey)
        // Point lookup, cloned for the same reason as every other read: the write path mutates the
        // stored record in place.
        => Task.FromResult(_steps.TryGetValue((runId, stepKey), out var step) ? CloneStepRecord(step) : null);

    public Task<FlowRunRecord?> GetRunDetailAsync(Guid runId)
    {
        if (!_runs.TryGetValue(runId, out var live))
            return Task.FromResult<FlowRunRecord?>(null);

        // Snapshot the header BEFORE enumerating steps, and hand back the copy — never the live
        // record. Returning the live instance made this a torn read: Status/CompletedAt are mutated
        // in place by CompleteRunAsync, so a caller that read run.Status after this method returned
        // could observe a terminal run paired with the step list as it stood at enumeration time.
        // That is the CI-only "Expected 3 steps, Actual 2" failure in
        // HappyPathTests.LinearFlow_runs_to_completion: the poll captured two step rows while the
        // run was still Running, and the engine completed the run in the window before the caller
        // read Status off the same object. Header-first ordering mirrors the SQL backends (run row,
        // then steps, then attempts) and makes the pairing safe in the only direction that matters —
        // the steps are never older than the status. Cloning also stops this read path from writing
        // Steps onto shared state, which leaked a stale step list into later list-view reads.
        var run = CloneRunRecord(live);

        // Enumerate step keys for this run via the secondary index, then
        // direct-look-up each step record. O(steps_in_run) vs the prior
        // O(total_steps_in_history) global scan.
        var stepKeys = _stepKeysByRun.TryGetValue(runId, out var keySet)
            ? keySet.Keys.ToList()
            : new List<string>();

        var steps = stepKeys
            .Select(stepKey => _steps.TryGetValue((runId, stepKey), out var record) ? record : null)
            .Where(record => record is not null)
            .Select(record => CloneStepRecord(record!))
            .ToList();
        steps.Sort(static (a, b) => a.StartedAt.CompareTo(b.StartedAt));

        // Attempts: use _stepAttemptCounters for the per-step attempt count,
        // then iterate attempts 1..count for each step. Replaces the prior
        // global scan + GroupBy.
        foreach (var step in steps)
        {
            var attempts = new List<FlowStepAttemptRecord>();
            if (_stepAttemptCounters.TryGetValue((runId, step.StepKey), out var maxAttempt))
            {
                for (var i = 1; i <= maxAttempt; i++)
                {
                    if (_stepAttempts.TryGetValue((runId, step.StepKey, i), out var attempt))
                    {
                        attempts.Add(CloneStepAttemptRecord(attempt));
                    }
                }
            }

            if (attempts.Count == 0)
            {
                attempts.Add(CreateSyntheticAttempt(step));
            }

            step.Attempts = attempts;
            step.AttemptCount = attempts.Count;
        }

        run.Steps = steps;
        return Task.FromResult<FlowRunRecord?>(run);
    }

    public async Task<DashboardStatistics> GetStatisticsAsync()
    {
        // "Today" is bucketed in UTC (via UtcDateTime) so the count matches the SQL backends
        // regardless of the offset carried on a stored CompletedAt.
        var today = DateTimeOffset.UtcNow.UtcDateTime.Date;

        // TotalFlows is documented as the number of enabled flow definitions, and the SQL backends
        // now count exactly that. Counting distinct FlowIds over every run grew with run history on
        // a 5 s dashboard poll (#189). Without a paired flow store (a standalone test instance) the
        // old run-derived count is the only information available.
        // Off the step hot path (one call per dashboard poll, bounded by registered flows), so the
        // LINQ predicate is fine here.
        var totalFlows = _flowStore is not null
            ? (await _flowStore.GetAllAsync().ConfigureAwait(false)).Count(flow => flow.IsEnabled)
            : _runs.Values.Select(r => r.FlowId).Distinct().Count();

        var stats = new DashboardStatistics
        {
            TotalFlows = totalFlows,
            ActiveRuns = _runs.Values.Count(r => r.Status == "Running"),
            CompletedToday = _runs.Values.Count(r => r.CompletedAt?.UtcDateTime.Date == today && r.Status == "Succeeded"),
            FailedToday = _runs.Values.Count(r => r.CompletedAt?.UtcDateTime.Date == today && r.Status == "Failed")
        };
        return stats;
    }

    public Task<IReadOnlyList<RunTimeseriesBucket>> GetRunTimeseriesAsync(
        RunTimeseriesGranularity granularity,
        DateTimeOffset since,
        DateTimeOffset until,
        Guid? flowId = null)
    {
        var bucketSize = granularity == RunTimeseriesGranularity.Hour ? TimeSpan.FromHours(1) : TimeSpan.FromDays(1);
        // Floor `since` to the bucket boundary so the rendered axis is aligned.
        var anchor = granularity == RunTimeseriesGranularity.Hour
            ? new DateTimeOffset(since.UtcDateTime.Year, since.UtcDateTime.Month, since.UtcDateTime.Day, since.UtcDateTime.Hour, 0, 0, TimeSpan.Zero)
            : new DateTimeOffset(since.UtcDateTime.Date, TimeSpan.Zero);
        if (anchor > since) anchor -= bucketSize;

        var totalBuckets = (int)Math.Ceiling((until - anchor).TotalMilliseconds / bucketSize.TotalMilliseconds);
        if (totalBuckets <= 0) return Task.FromResult<IReadOnlyList<RunTimeseriesBucket>>(Array.Empty<RunTimeseriesBucket>());
        if (totalBuckets > 10_000) totalBuckets = 10_000; // hard cap, defensive

        // Pre-allocate empty buckets so gaps in run history still appear in the timeline.
        var buckets = new RunTimeseriesBucket[totalBuckets];
        var durations = new List<double>[totalBuckets];
        for (int i = 0; i < totalBuckets; i++)
        {
            buckets[i] = new RunTimeseriesBucket { Timestamp = anchor + bucketSize * i };
            durations[i] = new List<double>(capacity: 4);
        }

        foreach (var r in _runs.Values
            .Where(x => x.StartedAt >= anchor && x.StartedAt < until)
            .Where(x => !flowId.HasValue || x.FlowId == flowId.Value))
        {
            var idx = (int)((r.StartedAt - anchor).TotalMilliseconds / bucketSize.TotalMilliseconds);
            if (idx < 0 || idx >= totalBuckets) continue;

            var b = buckets[idx];
            b.Total++;
            switch (r.Status)
            {
                case "Succeeded": b.Succeeded++; break;
                case "Failed": b.Failed++; break;
                case "Cancelled": b.Cancelled++; break;
                default: b.Running++; break;
            }
            if (r.CompletedAt.HasValue && r.Status != "Running")
            {
                durations[idx].Add((r.CompletedAt.Value - r.StartedAt).TotalMilliseconds);
            }
        }

        for (int i = 0; i < totalBuckets; i++)
        {
            var d = durations[i];
            if (d.Count == 0) continue;
            d.Sort();
            buckets[i].P50DurationMs = Percentile(d, 0.50);
            buckets[i].P95DurationMs = Percentile(d, 0.95);
        }

        return Task.FromResult<IReadOnlyList<RunTimeseriesBucket>>(buckets);

        static double Percentile(List<double> sorted, double p)
        {
            // Linear-interpolation percentile (NIST type 7) — same as numpy default.
            if (sorted.Count == 1) return sorted[0];
            var rank = (sorted.Count - 1) * p;
            var lo = (int)Math.Floor(rank);
            var hi = (int)Math.Ceiling(rank);
            if (lo == hi) return sorted[lo];
            return sorted[lo] + (sorted[hi] - sorted[lo]) * (rank - lo);
        }
    }

    public Task<IReadOnlyList<FlowRunRecord>> GetActiveRunsAsync()
    {
        IReadOnlyList<FlowRunRecord> result = _runs.Values
            .Where(r => r.Status == "Running")
            .OrderByDescending(r => r.StartedAt)
            .ToList();
        return Task.FromResult(result);
    }

    /// <inheritdoc/>
    public Task<bool> RetryStepAsync(Guid runId, string stepKey)
    {
        lock (RunGate(runId))
        {
            return RetryStep(runId, stepKey) ? TrueTask : FalseTask;
        }
    }

    /// <inheritdoc/>
    public Task<StepRetryReset> TryRetryStepAsync(StepRetry retry)
    {
        var (runId, stepKey) = retry;
        lock (RunGate(runId))
        {
            if (!RetryStep(runId, stepKey))
            {
                return Task.FromResult(StepRetryReset.NotFailed);
            }

            ResetCascadeSkippedDependents(runId, retry.Dependents);
            _stepDispatches[(runId, stepKey)] = new DispatchEntry(null, Clock.GetUtcNow(), retry.DispatchToken);
            _dispatchesByRun.GetOrAdd(runId, _newRunStringSet).TryAdd(stepKey, 0);
            return Task.FromResult(StepRetryReset.ResetAndRecorded);
        }
    }

    private bool RetryStep(Guid runId, string stepKey)
    {
        if (!_steps.TryGetValue((runId, stepKey), out var step))
        {
            return false;
        }

        // The record lock serialises the Failed check with the reset (and with TryCompleteRunningStepAsync),
        // so of two concurrent retries only one resets the step; the other changes nothing, and in particular
        // does not delete the winner's claim (RFC 2.0 S4).
        lock (step)
        {
            if (!string.Equals(step.Status, StepStatus.Failed.ToString(), StringComparison.Ordinal))
            {
                return false;
            }

            step.Status = "Running";
            step.OutputJson = null;
            step.ErrorMessage = null;
            step.CompletedAt = null;
            step.StartedAt = DateTimeOffset.UtcNow;
            NoteOpen(runId, stepKey);

            if (_runs.TryGetValue(runId, out var run))
            {
                run.Status = "Running";
                run.CompletedAt = null;
            }

            // Release any prior execute-time claim so the retried RunStepAsync can re-claim.
            // Mirrored in SqlFlowRunStore + PostgreSqlFlowRunStore. Pre-v1.22 the schedule-time
            // claim was orphaned across retries; the engine now treats the claim as exclusive to
            // a single attempt, so retry must clear it.
            _stepClaims.TryRemove((runId, stepKey), out _);
            ClearLease((runId, stepKey));
            if (_claimsByRun.TryGetValue(runId, out var set))
            {
                set.TryRemove(stepKey, out _);
            }

            // Also clear the dispatch ledger entry so the engine's TryRecordDispatchAsync gate
            // accepts the re-dispatch. Without this, retry would silent-skip enqueue.
            _stepDispatches.TryRemove((runId, stepKey), out _);
            if (_dispatchesByRun.TryGetValue(runId, out var dset))
            {
                dset.TryRemove(stepKey, out _);
            }

            // One left from before the step started would send the message of the attempt that failed.
            DeletePark(runId, stepKey);

            // After the row is reopened, never before: see InvalidateLoopProgress.
            InvalidateLoopProgress(runId);
            return true;
        }
    }

    public Task ResetCascadeSkippedDependentsAsync(Guid runId, IReadOnlyCollection<string> stepKeys)
    {
        if (stepKeys is null || stepKeys.Count == 0)
        {
            return Task.CompletedTask;
        }

        lock (RunGate(runId))
        {
            ResetCascadeSkippedDependents(runId, stepKeys);
        }

        return Task.CompletedTask;
    }

    private void ResetCascadeSkippedDependents(Guid runId, IReadOnlyCollection<string> stepKeys)
    {
        var reset = false;
        foreach (var stepKey in stepKeys)
        {
            // Only clear rows that were skipped specifically because an upstream final
            // status didn't match — When-clause skips and manual cancellations carry a
            // different reason and stay intact.
            if (!_steps.TryGetValue((runId, stepKey), out var step))
            {
                continue;
            }
            if (!string.Equals(step.Status, StepStatus.Skipped.ToString(), StringComparison.Ordinal))
            {
                continue;
            }
            if (!string.Equals(step.ErrorMessage, StepSkipReasons.PrerequisitesUnmet, StringComparison.Ordinal))
            {
                continue;
            }

            _steps.TryRemove((runId, stepKey), out _);
            reset = true;
            if (_stepKeysByRun.TryGetValue(runId, out var keySet))
            {
                keySet.TryRemove(stepKey, out _);
            }

            _stepClaims.TryRemove((runId, stepKey), out _);
            ClearLease((runId, stepKey));
            if (_claimsByRun.TryGetValue(runId, out var claimSet))
            {
                claimSet.TryRemove(stepKey, out _);
            }

            _stepDispatches.TryRemove((runId, stepKey), out _);
            if (_dispatchesByRun.TryGetValue(runId, out var dispatchSet))
            {
                dispatchSet.TryRemove(stepKey, out _);
            }
            // FlowStepAttempts entries are preserved so the dashboard still surfaces the
            // prior cascade-skipped attempt as an audit trail; only the latest-status row
            // is cleared so the planner re-evaluates.
        }

        if (reset)
        {
            // After the rows are gone, never before: see InvalidateLoopProgress.
            InvalidateLoopProgress(runId);
        }
    }

    /// <summary>
    /// Resets every loop low-water mark of <paramref name="runId"/> and bumps its epoch, after a write that turned
    /// a settled iteration back into an open one (#302).
    /// </summary>
    /// <remarks>
    /// Runs after the reopening write. A walk that read its epoch before this bump and its rows before the
    /// reopening holds a stale view; its epoch no longer matches, so it cannot store the stale mark. Bumping first
    /// would let a walk read the new epoch, then the not-yet-reopened rows, and store a mark that is already wrong.
    /// RecordStepStartAsync / RecordStepCompleteAsync do not invalidate: the claim guard never lets a terminal row
    /// be reopened through them, and a stale mark could only over-admit, never settle the loop early, because the
    /// settle is always verified by the exact count.
    /// </remarks>
    private void InvalidateLoopProgress(Guid runId)
    {
        if (!_loopProgressByRun.TryGetValue(runId, out var loops))
        {
            return;
        }

        // Values snapshots the loops of one run; only a step retry or cascade reset gets here, never a hot path.
        foreach (var progress in loops.Values)
        {
            lock (progress)
            {
                progress.SettledPrefix = 0;
                progress.Epoch++;
            }
        }
    }

    public Task<bool> TryRecordDispatchAsync(Guid runId, string stepKey, CancellationToken ct = default)
        => TryRecordDispatchAsync(runId, stepKey, token: Guid.Empty, ct);

    /// <inheritdoc/>
    public Task<bool> TryRecordDispatchAsync(Guid runId, string stepKey, Guid token, CancellationToken ct)
    {
        // The run gate, here, in the renewal and in the two releases: the entry and the per-run index change together.
        lock (RunGate(runId))
        {
            var added = _stepDispatches.TryAdd((runId, stepKey), new DispatchEntry(null, Clock.GetUtcNow(), token));
            if (added)
            {
                _dispatchesByRun.GetOrAdd(runId, _newRunStringSet).TryAdd(stepKey, 0);
            }

            return Task.FromResult(added);
        }
    }

    /// <inheritdoc/>
    public Task<bool> RenewDispatchAsync(Guid runId, string stepKey, Guid token, CancellationToken ct)
    {
        lock (RunGate(runId))
        {
            _stepDispatches[(runId, stepKey)] = new DispatchEntry(null, Clock.GetUtcNow(), token);
            _dispatchesByRun.GetOrAdd(runId, _newRunStringSet).TryAdd(stepKey, 0);
            return TrueTask;
        }
    }

    public Task AnnotateDispatchAsync(Guid runId, string stepKey, string jobId, CancellationToken ct = default)
    {
        AnnotateDispatch(runId, stepKey, token: null, jobId);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task AnnotateDispatchAsync(Guid runId, string stepKey, Guid token, string jobId, CancellationToken ct)
    {
        AnnotateDispatch(runId, stepKey, token, jobId);
        return Task.CompletedTask;
    }

    private void AnnotateDispatch(Guid runId, string stepKey, Guid? token, string jobId)
    {
        // Only a row that is there, as the UPDATE of the SQL stores: a fast step can have released it already, before the worker that sent it gets here. A row
        // put back now would be missing from the per-run index, and would look like a reservation to the step's next attempt.
        var key = (runId, stepKey);
        while (_stepDispatches.TryGetValue(key, out var entry) && (token is null || entry.IsOf(token.Value))
            && !_stepDispatches.TryUpdate(key, entry with { JobId = jobId }, entry))
        {
            // Changed in between; look again.
        }
    }

    /// <inheritdoc/>
    public Task ReleaseDispatchAsync(Guid runId, string stepKey, Guid token, CancellationToken ct)
    {
        var key = (runId, stepKey);
        lock (RunGate(runId))
        {
            // Compared with the entry as it was read: a note takes no gate.
            if (_stepDispatches.TryGetValue(key, out var entry) && entry.IsOf(token) && entry.JobId is null
                && _stepDispatches.TryRemove(KeyValuePair.Create(key, entry))
                && _dispatchesByRun.TryGetValue(runId, out var set))
            {
                set.TryRemove(stepKey, out _);
            }
        }

        return Task.CompletedTask;
    }

    public Task ReleaseDispatchAsync(Guid runId, string stepKey, CancellationToken ct = default)
    {
        lock (RunGate(runId))
        {
            RemoveDispatch(runId, stepKey);
        }

        return Task.CompletedTask;
    }

    /// <summary>Removes a ledger entry and its key in the per-run index. The caller holds the run gate.</summary>
    private void RemoveDispatch(Guid runId, string stepKey)
    {
        if (_stepDispatches.TryRemove((runId, stepKey), out _) && _dispatchesByRun.TryGetValue(runId, out var set))
        {
            set.TryRemove(stepKey, out _);
        }
    }

    public Task<IReadOnlySet<string>> GetDispatchedStepKeysAsync(Guid runId)
    {
        // O(steps_in_run) via the secondary index instead of O(total_steps_in_history).
        IReadOnlySet<string> keys = _dispatchesByRun.TryGetValue(runId, out var set)
            ? set.Keys.ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        return Task.FromResult(keys);
    }

    /// <inheritdoc/>
    public Task<bool> IsStepDispatchedAsync(Guid runId, string stepKey)
        // O(1) on the flat dispatch dictionary. The interface default would copy the run's whole
        // ledger into a HashSet to test one key.
        => _stepDispatches.ContainsKey((runId, stepKey)) ? TrueTask : FalseTask;

    /// <inheritdoc/>
    /// <remarks>
    /// O(dispatch rows of the active runs) per call — walks each <c>Running</c> run's ledger index; the
    /// sweep that calls it runs at most every 30 s, never on the step-completion path. Each row is leased with
    /// a compare-and-swap on its entry, so two concurrent callers never lease the same row.
    /// </remarks>
    public Task<IReadOnlyList<UnsentDispatch>> LeaseUnsentDispatchesAsync(TimeSpan minimumAge, int maxCount, CancellationToken ct = default)
        => LeaseUnsentDispatches(flowIds: null, minimumAge, maxCount, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<UnsentDispatch>> LeaseUnsentDispatchesAsync(IReadOnlyCollection<Guid> registeredFlowIds, TimeSpan minimumAge, int maxCount, CancellationToken ct)
        => LeaseUnsentDispatches([.. registeredFlowIds], minimumAge, maxCount, ct);

    private Task<IReadOnlyList<UnsentDispatch>> LeaseUnsentDispatches(HashSet<Guid>? flowIds, TimeSpan minimumAge, int maxCount, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (maxCount <= 0)
        {
            return Task.FromResult<IReadOnlyList<UnsentDispatch>>([]);
        }

        var now = Clock.GetUtcNow();
        var cutoff = now - (minimumAge < TimeSpan.Zero ? TimeSpan.Zero : minimumAge);
        List<UnsentDispatch>? leased = null;

        foreach (var run in _runs.Values)
        {
            if (run.Status != "Running" || flowIds?.Contains(run.FlowId) == false || !_dispatchesByRun.TryGetValue(run.Id, out var dispatchSet))
            {
                continue;
            }

            foreach (var stepKey in dispatchSet.Keys)
            {
                if (leased is not null && leased.Count >= maxCount)
                {
                    return Task.FromResult<IReadOnlyList<UnsentDispatch>>(leased);
                }

                var key = (run.Id, stepKey);
                if (!_stepDispatches.TryGetValue(key, out var entry)
                    || entry.JobId is not null
                    || entry.At > cutoff
                    || _stepClaims.ContainsKey(key)
                    || IsParked(key)
                    || (_steps.TryGetValue(key, out var step) && !IsOpenStatus(step.Status)))
                {
                    continue;
                }

                var token = entry.Token == Guid.Empty ? Guid.NewGuid() : entry.Token;
                if (_stepDispatches.TryUpdate(key, entry with { At = now, Token = token }, entry))
                {
                    (leased ??= []).Add(new UnsentDispatch(run.Id, run.FlowId, stepKey) { DispatchToken = token });
                }
            }
        }

        return Task.FromResult<IReadOnlyList<UnsentDispatch>>(leased ?? []);
    }

    public Task<IReadOnlyDictionary<string, StepStatus>> GetStepStatusesAsync(Guid runId)
    {
        // O(steps_in_run) via the secondary index. Each step key is unique per
        // (runId, stepKey) so the prior GroupBy + OrderByDescending(StartedAt)
        // pattern collapses to a direct dictionary lookup.
        if (!_stepKeysByRun.TryGetValue(runId, out var stepKeys))
        {
            return Task.FromResult<IReadOnlyDictionary<string, StepStatus>>(
                new Dictionary<string, StepStatus>(StringComparer.Ordinal));
        }

        var map = stepKeys.Keys
            .Select(stepKey => (stepKey, record: _steps.TryGetValue((runId, stepKey), out var r) ? r : null))
            .Where(pair => pair.record is not null)
            .ToDictionary(pair => pair.stepKey, pair => ParseStepStatus(pair.record!.Status), StringComparer.Ordinal);
        return Task.FromResult<IReadOnlyDictionary<string, StepStatus>>(map);
    }

    /// <inheritdoc/>
    /// <remarks>O(keys): one dictionary probe per key, independent of the run's length.</remarks>
    public Task<IReadOnlyDictionary<string, StepStatus>> GetStepStatusesAsync(Guid runId, IReadOnlyCollection<string> stepKeys)
    {
        var map = new Dictionary<string, StepStatus>(stepKeys.Count, StringComparer.Ordinal);
        // foreach on purpose (CLAUDE.md hot-path rule): per step completion, no closure; CodeQL cs/linq/missed-where dismissed.
        foreach (var stepKey in stepKeys)
        {
            if (_steps.TryGetValue((runId, stepKey), out var record))
            {
                map[stepKey] = ParseStepStatus(record.Status);
            }
        }

        return Task.FromResult<IReadOnlyDictionary<string, StepStatus>>(map);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// O(open steps + steps closed since the last call) through the per-run open-step index, which this
    /// reader prunes as it goes; the answer is decided on each row's current status, never on the index alone.
    /// </remarks>
    public Task<bool> HasRunningOrPendingStepAsync(Guid runId)
    {
        if (!_openStepsByRun.TryGetValue(runId, out var open))
        {
            return FalseTask;
        }

        // foreach on purpose (CLAUDE.md hot-path rule): per step completion, and the scan prunes closed keys as it
        // goes; a Select would allocate a closure and hide the pruning. CodeQL cs/linq/missed-select dismissed.
        foreach (var pair in open)
        {
            var stepKey = pair.Key;
            if (_steps.TryGetValue((runId, stepKey), out var record) && IsOpenStatus(record.Status))
            {
                return TrueTask;
            }

            // Closed (or purged) since it was noted. A writer re-opening the key concurrently may lose its
            // entry to this removal; that only makes a later call answer false, which the engine treats as
            // "read the full map", never as "close the run".
            open.TryRemove(stepKey, out _);
        }

        return FalseTask;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// The low-water-mark walk (#302, <c>LoopSettlementWalk</c>): from the loop's stored settled prefix <c>W</c>,
    /// point lookups of each iteration's body rows (and its dispatch-ledger rows, for an iteration that is
    /// dispatched but has no row yet) until the first iteration that has not started.
    /// <b>Complexity per call:</b> O(|body| · (A − W)), about O(limit · |body|) in steady state, independent of
    /// the run's length. Past the walk's key budget, and whenever the walk would report every iteration settled,
    /// the count is taken by the exact pass over the run's step keys instead, so the loop never settles on the
    /// cached mark alone.
    /// </para>
    /// <para>
    /// The mark is guarded by an epoch: <see cref="RetryStepAsync"/> and <see cref="ResetCascadeSkippedDependentsAsync"/>
    /// reset it and bump the epoch <i>after</i> reopening a row, and a walk only stores a new mark if the epoch it
    /// read before its lookups is still current. The progress entry is created before the lookups for the same
    /// reason: a reset that runs between a walk's lookups and its write must find an entry to bump.
    /// </para>
    /// </remarks>
    public Task<int> CountSettledIterationsAsync(Guid runId, string loopStepKey, int iterations, IReadOnlyCollection<string> bodyStepKeys)
    {
        if (iterations <= 0 || bodyStepKeys.Count == 0 || !_stepKeysByRun.ContainsKey(runId))
        {
            return Task.FromResult(0);
        }

        var body = bodyStepKeys.Distinct(StringComparer.Ordinal).ToArray();
        var signature = LoopSettlementWalk.BodySignature(body);
        var progress = _loopProgressByRun.GetOrAdd(runId, _newRunLoopProgress).GetOrAdd(loopStepKey, _newLoopProgress);
        int settledPrefix, epoch;
        lock (progress)
        {
            if (progress.BodySignature != signature)
            {
                progress.BodySignature = signature;
                progress.SettledPrefix = 0;
                progress.Epoch++;
            }

            settledPrefix = progress.SettledPrefix;
            epoch = progress.Epoch;
        }

        var walk = new LoopSettlementWalk(settledPrefix, iterations, body.Length);
        while (walk.CanVisit)
        {
            var prefix = LoopSettlementWalk.IterationPrefix(loopStepKey, walk.Next);
            var started = false;
            var settled = true;
            // foreach on purpose (CLAUDE.md hot-path rule): per iteration settle, no closure. The key is composed
            // inside the lookup; only a child with no row (the unstarted frontier) composes it a second time, for
            // the ledger probe, and only while the iteration has not yet shown it started.
            foreach (var child in body)
            {
                if (_steps.TryGetValue((runId, string.Concat(prefix, child)), out var record))
                {
                    started = true;
                    settled &= !LoopSettlementWalk.IsOpenStatus(record.Status);
                }
                else
                {
                    settled = false;
                    started = started || _stepDispatches.ContainsKey((runId, string.Concat(prefix, child)));
                }
            }

            walk.Visit(started, settled);
        }

        if (walk.SettledPrefix > settledPrefix)
        {
            lock (progress)
            {
                if (progress.Epoch == epoch && progress.SettledPrefix < walk.SettledPrefix)
                {
                    progress.SettledPrefix = walk.SettledPrefix;
                }
            }
        }

        return Task.FromResult(walk.IsConclusive && walk.Settled < iterations
            ? walk.Settled
            : CountSettledIterationsExact(runId, loopStepKey, iterations, body));
    }

    /// <summary>
    /// Counts settled iterations exactly: one pass over the run's step keys through the per-run index, parsed as
    /// spans, tallying terminal body rows per iteration in a pooled array. O(rows of the run) — the fallback of
    /// <see cref="CountSettledIterationsAsync"/> and the verification before it reports a loop settled.
    /// </summary>
    /// <param name="runId">The run owning the loop.</param>
    /// <param name="loopStepKey">Runtime key of the loop step.</param>
    /// <param name="iterations">The loop's iteration count.</param>
    /// <param name="bodyStepKeys">The loop body's direct child keys.</param>
    /// <returns>The number of settled iterations.</returns>
    private int CountSettledIterationsExact(Guid runId, string loopStepKey, int iterations, IReadOnlyCollection<string> bodyStepKeys)
    {
        if (iterations <= 0 || bodyStepKeys.Count == 0 || !_stepKeysByRun.TryGetValue(runId, out var stepKeys))
        {
            return 0;
        }

        var body = new HashSet<string>(bodyStepKeys, StringComparer.Ordinal);
        var bodyLookup = body.GetAlternateLookup<ReadOnlySpan<char>>();
        var tally = ArrayPool<int>.Shared.Rent(iterations);
        try
        {
            Array.Clear(tally, 0, iterations);

            // The ConcurrentDictionary enumerator walks the live buckets; .Keys would copy every key first, and a
            // Select would add a closure on a per-iteration path. CodeQL cs/linq/missed-select dismissed.
            foreach (var pair in stepKeys)
            {
                var stepKey = pair.Key;
                if (stepKey.Length <= loopStepKey.Length + 1
                    || stepKey[loopStepKey.Length] != '.'
                    || !stepKey.StartsWith(loopStepKey, StringComparison.Ordinal))
                {
                    continue;
                }

                var rest = stepKey.AsSpan(loopStepKey.Length + 1);
                var dot = rest.IndexOf('.');
                if (dot <= 0
                    || !TryParseCanonicalIndex(rest[..dot], out var index)
                    || index >= iterations
                    || !bodyLookup.Contains(rest[(dot + 1)..])
                    || !_steps.TryGetValue((runId, stepKey), out var record)
                    || !IsTerminalStatus(record.Status))
                {
                    continue;
                }

                tally[index]++;
            }

            var settled = 0;
            for (var index = 0; index < iterations; index++)
            {
                if (tally[index] == body.Count)
                {
                    settled++;
                }
            }

            return settled;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(tally);
        }
    }

    public Task<IReadOnlyCollection<string>> GetClaimedStepKeysAsync(Guid runId)
    {
        // O(claimed_steps_in_run) via the secondary index.
        IReadOnlyCollection<string> claimed = _claimsByRun.TryGetValue(runId, out var set)
            ? set.Keys.ToArray()
            : Array.Empty<string>();
        return Task.FromResult(claimed);
    }

    /// <inheritdoc/>
    public Task<bool> IsStepClaimedAsync(Guid runId, string stepKey)
        // O(1) on the flat claim dictionary. The interface default would materialise every claimed
        // key in the run — claims are never released on terminal statuses — to test one key.
        => Task.FromResult(_stepClaims.ContainsKey((runId, stepKey)));

    public Task<bool> TryClaimStepAsync(Guid runId, string stepKey)
    {
        var claimed = _stepClaims.TryAdd((runId, stepKey), Clock.GetUtcNow());
        if (claimed)
        {
            _claimsByRun.GetOrAdd(runId, _newRunStringSet).TryAdd(stepKey, 0);
        }
        return Task.FromResult(claimed);
    }

    public Task ReleaseStepClaimAsync(Guid runId, string stepKey)
    {
        _stepClaims.TryRemove((runId, stepKey), out _);
        ClearLease((runId, stepKey));
        if (_claimsByRun.TryGetValue(runId, out var set))
        {
            set.TryRemove(stepKey, out _);
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<StepLease?> TryAcquireStepLeaseAsync(Guid runId, string stepKey, string ownerId, TimeSpan duration)
    {
        var key = (runId, stepKey);
        lock (_leaseGate)
        {
            var now = Clock.GetUtcNow();
            if (_stepClaims.TryAdd(key, now))
            {
                _claimsByRun.GetOrAdd(runId, _newRunStringSet).TryAdd(stepKey, 0);
                var fresh = _leases.GetOrAdd(key, static _ => new LeaseState());
                return Task.FromResult<StepLease?>(Stamp(fresh, key, ownerId, now + duration));
            }

            if (!_leases.TryGetValue(key, out var state)
                || state.ExpiresAt is not { } expiresAt
                || expiresAt >= now
                || (_steps.TryGetValue(key, out var step) && IsTerminal(step.Status)))
            {
                return Task.FromResult<StepLease?>(null);
            }

            return Task.FromResult<StepLease?>(Stamp(state, key, ownerId, now + duration));
        }

        static StepLease Stamp(LeaseState state, (Guid RunId, string StepKey) key, string ownerId, DateTimeOffset expiresAt)
        {
            state.Fence++;
            state.Owner = ownerId;
            state.ExpiresAt = expiresAt;
            state.RedeliveredAt = null;
            return new StepLease(key.RunId, key.StepKey, state.Fence);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<StepLease>> RenewStepLeasesAsync(IReadOnlyList<StepLease> leases, TimeSpan duration)
    {
        var renewed = new List<StepLease>(leases.Count);
        lock (_leaseGate)
        {
            var expiresAt = Clock.GetUtcNow() + duration;
            // Renewal cadence (every RenewInterval), not a step-completion path: the Where reads clearer here.
            foreach (var (lease, state) in leases
                .Select(l => (Lease: l, State: _leases.GetValueOrDefault((l.RunId, l.StepKey))))
                .Where(x => x.State is { ExpiresAt: not null } s && s.Fence == x.Lease.Fence))
            {
                state!.ExpiresAt = expiresAt;
                renewed.Add(lease);
            }
        }

        return Task.FromResult<IReadOnlyList<StepLease>>(renewed);
    }

    /// <inheritdoc/>
    public Task<bool> ReleaseStepLeaseAsync(StepLease lease)
    {
        var key = (lease.RunId, lease.StepKey);
        lock (_leaseGate)
        {
            if (!_leases.TryGetValue(key, out var state) || state.Fence != lease.Fence)
            {
                return FalseTask;
            }

            state.ExpiresAt = null;
            _stepClaims.TryRemove(key, out _);
            if (_claimsByRun.TryGetValue(lease.RunId, out var set))
            {
                set.TryRemove(lease.StepKey, out _);
            }

            return TrueTask;
        }
    }

    /// <inheritdoc/>
    public Task<bool> PinStepLeaseAsync(StepLease lease)
    {
        lock (_leaseGate)
        {
            if (!_leases.TryGetValue((lease.RunId, lease.StepKey), out var state) || state.Fence != lease.Fence)
            {
                return FalseTask;
            }

            state.ExpiresAt = null;
            return TrueTask;
        }
    }

    /// <inheritdoc/>
    public Task<bool> TryRecordLeasedStepCompleteAsync(StepLease lease, string status, string? outputJson, string? errorMessage)
    {
        var key = (lease.RunId, lease.StepKey);
        lock (_leaseGate)
        {
            if (!_leases.TryGetValue(key, out var state) || state.Fence != lease.Fence || !_stepClaims.ContainsKey(key))
            {
                return FalseTask;
            }

            RecordStepCompleteAsync(lease.RunId, lease.StepKey, status, outputJson, errorMessage);
            if (IsTerminal(status))
            {
                state.ExpiresAt = null;
            }

            return TrueTask;
        }
    }

    /// <inheritdoc/>
    /// <remarks>O(leases ever taken in live runs): a scan of the lease map under the gate, at sweep cadence only.</remarks>
    public Task<IReadOnlyList<ExpiredStepLease>> LeaseExpiredStepLeasesAsync(TimeSpan redeliveryBackoff, int maxCount)
        => LeaseExpiredStepLeases(flowIds: null, redeliveryBackoff, maxCount);

    /// <inheritdoc/>
    public Task<IReadOnlyList<ExpiredStepLease>> LeaseExpiredStepLeasesAsync(IReadOnlyCollection<Guid> registeredFlowIds, TimeSpan redeliveryBackoff, int maxCount)
        => LeaseExpiredStepLeases([.. registeredFlowIds], redeliveryBackoff, maxCount);

    private Task<IReadOnlyList<ExpiredStepLease>> LeaseExpiredStepLeases(HashSet<Guid>? flowIds, TimeSpan redeliveryBackoff, int maxCount)
    {
        List<ExpiredStepLease>? expired = null;
        lock (_leaseGate)
        {
            var now = Clock.GetUtcNow();
            var backoffCutoff = now - (redeliveryBackoff < TimeSpan.Zero ? TimeSpan.Zero : redeliveryBackoff);
            foreach (var (key, state) in _leases)
            {
                if (expired is not null && expired.Count >= maxCount)
                {
                    break;
                }

                if (state.ExpiresAt is not { } expiresAt
                    || expiresAt >= now
                    || (state.RedeliveredAt is { } at && at > backoffCutoff)
                    || !_stepClaims.ContainsKey(key)
                    || IsParked(key)
                    || !_runs.TryGetValue(key.RunId, out var run)
                    || run.Status != "Running"
                    || flowIds?.Contains(run.FlowId) == false
                    || (_steps.TryGetValue(key, out var step) && IsTerminal(step.Status)))
                {
                    continue;
                }

                state.RedeliveredAt = now;
                (expired ??= []).Add(new ExpiredStepLease(key.RunId, run.FlowId, key.StepKey));
            }
        }

        return Task.FromResult<IReadOnlyList<ExpiredStepLease>>(expired ?? []);
    }

    private void ClearLease((Guid RunId, string StepKey) key)
    {
        lock (_leaseGate)
        {
            if (_leases.TryGetValue(key, out var state))
            {
                state.ExpiresAt = null;
            }
        }
    }

    private static bool IsTerminal(string status)
        => !string.Equals(status, nameof(StepStatus.Running), StringComparison.Ordinal)
           && !string.Equals(status, nameof(StepStatus.Pending), StringComparison.Ordinal);

    /// <summary>One step's execution lease; mutated only under <c>_leaseGate</c>.</summary>
    /// <summary>One loop's low-water mark (#302); every field is read and written under the instance lock.</summary>
    private sealed class LoopProgress
    {
        /// <summary>Every iteration below this index is settled.</summary>
        public int SettledPrefix;

        /// <summary>Bumped by every invalidation; a walk stores its mark only if the epoch it read is still current.</summary>
        public int Epoch;

        /// <summary>Signature of the body the mark was computed for; a different body starts the mark over.</summary>
        public int BodySignature;
    }

    private sealed class LeaseState
    {
        public long Fence;
        public string Owner = string.Empty;
        public DateTimeOffset? ExpiresAt;
        public DateTimeOffset? RedeliveredAt;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// O(claims in the run) via the per-run claim index. A claim is removed only if its timestamp is still
    /// the one that was judged old enough, so a claim re-taken in between is kept.
    /// </remarks>
    public Task<IReadOnlyList<string>> ReleaseOrphanedClaimsAsync(Guid runId, TimeSpan minimumAge)
    {
        if (!_claimsByRun.TryGetValue(runId, out var claimSet))
        {
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        var cutoff = Clock.GetUtcNow() - (minimumAge < TimeSpan.Zero ? TimeSpan.Zero : minimumAge);
        List<string>? released = null;
        foreach (var stepKey in claimSet.Keys)
        {
            var key = (runId, stepKey);
            if (_steps.ContainsKey(key)
                || !_stepClaims.TryGetValue(key, out var claimedAt)
                || claimedAt > cutoff
                || !_stepClaims.TryRemove(new KeyValuePair<(Guid RunId, string StepKey), DateTimeOffset>(key, claimedAt)))
            {
                continue;
            }

            claimSet.TryRemove(stepKey, out _);
            ClearLease(key);
            if (!IsParked(key) && _stepDispatches.TryRemove(key, out _) && _dispatchesByRun.TryGetValue(runId, out var dispatchSet))
            {
                dispatchSet.TryRemove(stepKey, out _);
            }

            (released ??= []).Add(stepKey);
        }

        return Task.FromResult<IReadOnlyList<string>>(released is null ? [] : released);
    }

    public async Task RecordSkippedStepAsync(Guid runId, string stepKey, string stepType, string? reason)
    {
        await RecordSkippedStepAsync(runId, stepKey, stepType, reason, evaluationTraceJson: null).ConfigureAwait(false);
    }

    public async Task RecordSkippedStepAsync(Guid runId, string stepKey, string stepType, string? reason, string? evaluationTraceJson)
    {
        await RecordStepStartAsync(runId, stepKey, stepType, null, null).ConfigureAwait(false);
        await RecordStepCompleteAsync(runId, stepKey, StepStatus.Skipped.ToString(), null, reason).ConfigureAwait(false);

        if (string.IsNullOrEmpty(evaluationTraceJson))
        {
            return;
        }

        if (_steps.TryGetValue((runId, stepKey), out var step))
        {
            step.EvaluationTraceJson = evaluationTraceJson;
        }

        // O(1) latest-attempt lookup via the per-(runId, stepKey) counter.
        if (_stepAttemptCounters.TryGetValue((runId, stepKey), out var latestAttemptNum)
            && _stepAttempts.TryGetValue((runId, stepKey, latestAttemptNum), out var latestAttempt))
        {
            latestAttempt.EvaluationTraceJson = evaluationTraceJson;
        }
    }

    /// <inheritdoc/>
    public Task<bool> TryRecordSkippedStepAsync(StepSkip skip)
    {
        var key = (skip.RunId, skip.StepKey);
        lock (RunGate(skip.RunId))
        {
            if (_steps.ContainsKey(key)
                || (skip.RuledOutBy is { } prerequisite
                    && !(_steps.TryGetValue((skip.RunId, prerequisite.StepKey), out var row)
                        && string.Equals(row.Status, prerequisite.Status.ToString(), StringComparison.Ordinal)))
                || !TryClaimForSkip(key, skip.TakesOverAbandonedClaim))
            {
                return FalseTask;
            }

            // Born Skipped, so that no reader sees it Running.
            var now = DateTimeOffset.UtcNow;
            var attempt = _stepAttemptCounters.AddOrUpdate(key, 1, static (_, current) => current + 1);
            var trace = string.IsNullOrEmpty(skip.EvaluationTraceJson) ? null : skip.EvaluationTraceJson;
            _stepAttempts[(skip.RunId, skip.StepKey, attempt)] = new FlowStepAttemptRecord
            {
                RunId = skip.RunId,
                StepKey = skip.StepKey,
                Attempt = attempt,
                StepType = skip.StepType,
                Status = StepStatus.Skipped.ToString(),
                ErrorMessage = skip.Reason,
                EvaluationTraceJson = trace,
                StartedAt = now,
                CompletedAt = now
            };
            _steps[key] = new FlowStepRecord
            {
                RunId = skip.RunId,
                StepKey = skip.StepKey,
                StepType = skip.StepType,
                Status = StepStatus.Skipped.ToString(),
                ErrorMessage = skip.Reason,
                EvaluationTraceJson = trace,
                StartedAt = now,
                CompletedAt = now,
                AttemptCount = attempt
            };
            _stepKeysByRun.GetOrAdd(skip.RunId, _newRunStringSet).TryAdd(skip.StepKey, 0);
            return TrueTask;
        }
    }

    /// <summary>Claims a step without a row for its skip; with <paramref name="takeOver"/> also one whose claim is left behind.</summary>
    private bool TryClaimForSkip((Guid RunId, string StepKey) key, bool takeOver)
    {
        lock (_leaseGate)
        {
            if (_stepClaims.TryAdd(key, Clock.GetUtcNow()))
            {
                _claimsByRun.GetOrAdd(key.RunId, _newRunStringSet).TryAdd(key.StepKey, 0);
                return true;
            }

            if (!takeOver || _stepDispatches.ContainsKey(key))
            {
                return false;
            }

            if (_leases.TryGetValue(key, out var lease) && lease.ExpiresAt is { } expiresAt)
            {
                if (expiresAt >= Clock.GetUtcNow())
                {
                    return false;
                }

                // The worker that held it may only be slow: it must not record an outcome over the skip.
                lease.Fence++;
                lease.ExpiresAt = null;
            }

            return true;
        }
    }

    public Task<string?> GetRunStatusAsync(Guid runId)
    {
        _runs.TryGetValue(runId, out var run);
        return Task.FromResult(run?.Status);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// An upsert like the SQL Server MERGE / PostgreSQL <c>ON CONFLICT</c>: configuring an existing record
    /// rewrites the flow, trigger, idempotency key and deadline but keeps its cancel and timeout latches,
    /// so a cancel recorded before a late configure is not silently dropped.
    /// </remarks>
    public Task ConfigureRunAsync(Guid runId, Guid flowId, string triggerKey, string? idempotencyKey, DateTimeOffset? timeoutAtUtc)
    {
        var storedKey = IdempotencyKeyStorage.ToStorageForm(idempotencyKey);
        _runControls.AddOrUpdate(
            runId,
            static (id, args) => new FlowRunControlRecord
            {
                RunId = id,
                FlowId = args.flowId,
                TriggerKey = args.triggerKey,
                IdempotencyKey = args.storedKey,
                TimeoutAtUtc = args.timeoutAtUtc
            },
            static (_, existing, args) =>
            {
                existing.FlowId = args.flowId;
                existing.TriggerKey = args.triggerKey;
                existing.IdempotencyKey = args.storedKey;
                existing.TimeoutAtUtc = args.timeoutAtUtc;
                return existing;
            },
            (flowId, triggerKey, storedKey, timeoutAtUtc));

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<DueRun>?> GetRunsDueToEndAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var due = new List<DueRun>();
        foreach (var (runId, control) in _runControls)
        {
            if ((control.CancelRequested || control.TimedOutAtUtc is not null || control.TimeoutAtUtc <= now)
                && _runs.TryGetValue(runId, out var run) && run.Status == "Running")
            {
                due.Add(new DueRun(runId, run.FlowId));
            }
        }

        return Task.FromResult<IReadOnlyList<DueRun>?>(due);
    }

    public Task<FlowRunControlRecord?> GetRunControlAsync(Guid runId)
    {
        _runControls.TryGetValue(runId, out var control);
        return Task.FromResult<FlowRunControlRecord?>(control);
    }

    public Task<bool> RequestCancelAsync(Guid runId, string? reason)
    {
        // Mirror the SQL backends' UPDATE ... WHERE RunId=@RunId semantics: return false when
        // no control record exists (do NOT fabricate a phantom record). The IFlowRunControlStore
        // contract specifies true only when an existing record was found AND updated.
        if (!_runControls.TryGetValue(runId, out var control))
        {
            return Task.FromResult(false);
        }

        if (control.CancelRequested)
        {
            return Task.FromResult(false);
        }

        control.CancelRequested = true;
        control.CancelReason = reason;
        control.CancelRequestedAtUtc = DateTimeOffset.UtcNow;
        return Task.FromResult(true);
    }

    public Task<bool> MarkTimedOutAsync(Guid runId, string? reason)
    {
        // Mirror the SQL backends: return false when no control record exists rather than
        // creating one. See RequestCancelAsync for the contract rationale.
        if (!_runControls.TryGetValue(runId, out var control))
        {
            return Task.FromResult(false);
        }

        // A user cancel that landed first wins: latching the timeout over it would relabel the run
        // TimedOut and let a later retry's ExtendDeadlineAsync clear the user's cancel. Same guard as
        // the SQL backends' "AND CancelRequested = 0".
        if (control.TimedOutAtUtc is not null || control.CancelRequested)
        {
            return Task.FromResult(false);
        }

        control.TimedOutAtUtc = DateTimeOffset.UtcNow;
        control.CancelRequested = true;
        control.CancelReason = reason ?? control.CancelReason ?? "Run timed out.";
        control.CancelRequestedAtUtc ??= DateTimeOffset.UtcNow;

        return Task.FromResult(true);
    }

    /// <inheritdoc/>
    public Task<bool> ExtendDeadlineAsync(Guid runId, DateTimeOffset? newTimeoutAtUtc)
    {
        // Mirror the SQL backends: return false when no control record exists rather than
        // creating one. See RequestCancelAsync for the contract rationale.
        if (!_runControls.TryGetValue(runId, out var control))
        {
            return Task.FromResult(false);
        }

        control.TimeoutAtUtc = newTimeoutAtUtc;

        // Only un-latch a timeout-induced termination. A genuine user cancellation
        // (CancelRequested set while TimedOutAtUtc was null) must survive a retry.
        if (control.TimedOutAtUtc is not null)
        {
            control.TimedOutAtUtc = null;
            control.CancelRequested = false;
            control.CancelReason = null;
            control.CancelRequestedAtUtc = null;
        }

        return Task.FromResult(true);
    }

    public Task<Guid?> FindRunIdByIdempotencyKeyAsync(Guid flowId, string triggerKey, string idempotencyKey)
    {
        var key = NormalizeIdempotencyKey(flowId, triggerKey, idempotencyKey);
        if (_idempotency.TryGetValue(key, out var reservation))
        {
            return Task.FromResult<Guid?>(reservation.RunId);
        }

        return Task.FromResult<Guid?>(null);
    }

    public Task<bool> TryRegisterIdempotencyKeyAsync(Guid flowId, string triggerKey, string idempotencyKey, Guid runId)
    {
        var key = NormalizeIdempotencyKey(flowId, triggerKey, idempotencyKey);
        var added = _idempotency.TryAdd(key, new IdempotencyReservation(runId, Clock.GetUtcNow()));
        return Task.FromResult(added);
    }

    /// <inheritdoc/>
    public Task<bool> ReleaseIdempotencyKeyAsync(Guid flowId, string triggerKey, string idempotencyKey, Guid runId)
    {
        var key = NormalizeIdempotencyKey(flowId, triggerKey, idempotencyKey);

        // Conditional on the value: a registration that already points at another run is not ours to drop.
        // TryRemove(KeyValuePair) compares the whole value, so a takeover landing in between makes it miss.
        var removed = _idempotency.TryGetValue(key, out var current)
            && current.RunId == runId
            && _idempotency.TryRemove(new KeyValuePair<(Guid FlowId, string TriggerKey, string IdempotencyKey), IdempotencyReservation>(key, current));
        return Task.FromResult(removed);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// Age is judged on <see cref="Clock"/>, the clock that stamped the registration. Concurrent takeovers are
    /// decided by one compare-and-swap on the whole reservation value (run id and registration time), so
    /// exactly one wins; the losers return the winner's run id.
    /// </para>
    /// <para>
    /// The started-work probe reads the per-run step and dispatch indexes without excluding a concurrent
    /// first write, unlike the SQL stores' locked probe: taking a lock on the engine's dispatch path for a
    /// case that needs a trigger stalled in-process for longer than the timeout is not worth its cost. A
    /// process crash, the case the takeover exists for, also loses this store, so it cannot leave a stale
    /// reservation behind; the cancel latch set after the swap still skips every step the stalled trigger
    /// dispatches after it.
    /// </para>
    /// </remarks>
    public Task<Guid?> TryTakeOverStaleIdempotencyKeyAsync(
        Guid flowId,
        string triggerKey,
        string idempotencyKey,
        Guid staleRunId,
        Guid newRunId,
        TimeSpan reservationTimeout)
    {
        var key = NormalizeIdempotencyKey(flowId, triggerKey, idempotencyKey);
        if (!_idempotency.TryGetValue(key, out var current))
        {
            return Task.FromResult<Guid?>(null);
        }

        if (current.RunId != staleRunId
            || Clock.GetUtcNow() - current.RegisteredAt < reservationTimeout
            || HasStartedWork(staleRunId))
        {
            return Task.FromResult<Guid?>(current.RunId);
        }

        if (!_idempotency.TryUpdate(key, new IdempotencyReservation(newRunId, Clock.GetUtcNow()), current))
        {
            // A concurrent takeover (or a release) changed the value first: answer whoever holds the key now.
            return Task.FromResult<Guid?>(_idempotency.TryGetValue(key, out var winner) ? winner.RunId : null);
        }

        LatchTakenOverRun(staleRunId, flowId, triggerKey, idempotencyKey, newRunId);
        return Task.FromResult<Guid?>(newRunId);
    }

    /// <summary>Whether <paramref name="runId"/> has a dispatch-ledger row or a step status row.</summary>
    private bool HasStartedWork(Guid runId)
        => (_dispatchesByRun.TryGetValue(runId, out var dispatched) && !dispatched.IsEmpty)
           || (_stepKeysByRun.TryGetValue(runId, out var steps) && !steps.IsEmpty);

    /// <summary>
    /// Sets the cancel latch of a run whose reservation was taken over, creating its control record when the
    /// trigger died before <see cref="ConfigureRunAsync"/>; a cancel already recorded keeps its reason.
    /// </summary>
    private void LatchTakenOverRun(Guid staleRunId, Guid flowId, string triggerKey, string idempotencyKey, Guid newRunId)
    {
        var now = Clock.GetUtcNow();
        var reason = IdempotencyKeyStorage.TakenOverCancelReason(newRunId);
        _runControls.AddOrUpdate(
            staleRunId,
            static (id, args) => new FlowRunControlRecord
            {
                RunId = id,
                FlowId = args.flowId,
                TriggerKey = args.triggerKey,
                IdempotencyKey = IdempotencyKeyStorage.ToStorageForm(args.idempotencyKey),
                CancelRequested = true,
                CancelReason = args.reason,
                CancelRequestedAtUtc = args.now
            },
            static (_, existing, args) =>
            {
                if (!existing.CancelRequested)
                {
                    existing.CancelRequested = true;
                    existing.CancelReason = args.reason;
                }

                existing.CancelRequestedAtUtc ??= args.now;
                return existing;
            },
            (flowId, triggerKey, idempotencyKey, reason, now));
    }

    public Task CleanupAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken)
    {
        // Strictly-less-than the cutoff, matching both SQL backends (`completed_at < @CutoffUtc`).
        // A run completed exactly AT the cutoff is retained.
        var obsoleteRunIds = _runs.Values
            .Where(r => r.CompletedAt is not null && r.CompletedAt < cutoffUtc)
            .Select(r => r.Id)
            .ToArray();

        if (obsoleteRunIds.Length == 0)
        {
            return Task.CompletedTask;
        }

        var obsolete = obsoleteRunIds.ToHashSet();

        foreach (var runId in obsoleteRunIds)
        {
            _runs.TryRemove(runId, out _);
            _runControls.TryRemove(runId, out _);

            // Drop the per-run secondary indexes too. They are keyed by run id, so a purged run
            // leaves a whole nested dictionary behind if they are not cleared here — and because
            // the hot-path readers (GetStepStatusesAsync / GetClaimedStepKeysAsync /
            // GetDispatchedStepKeysAsync) read THESE rather than the flat dictionaries, a purged
            // run would otherwise keep reporting steps, claims and dispatches that no longer exist.
            _stepKeysByRun.TryRemove(runId, out _);
            _claimsByRun.TryRemove(runId, out _);
            _dispatchesByRun.TryRemove(runId, out _);
            _openStepsByRun.TryRemove(runId, out _);
            _loopProgressByRun.TryRemove(runId, out _);
            _pins.TryRemove(runId, out _);
            _parksByRun.TryRemove(runId, out _);
        }

        foreach (var key in _steps.Keys.Where(k => obsolete.Contains(k.RunId)).ToArray())
        {
            _steps.TryRemove(key, out _);
            _stepAttemptCounters.TryRemove(key, out _);
            _stepClaims.TryRemove(key, out _);
        }

        foreach (var key in _leases.Keys.Where(k => obsolete.Contains(k.RunId)).ToArray())
        {
            _leases.TryRemove(key, out _);
        }

        // The dispatch ledger is keyed independently of _steps: TryRecordDispatchAsync can record a
        // key that never produced a step row (dispatched, then the run was cancelled before the
        // worker picked it up), so it cannot be folded into the loop above without leaking exactly
        // those entries. In a long-lived host this is the entry that grows without bound, since
        // every dispatched step in every completed run contributes one.
        foreach (var key in _stepDispatches.Keys.Where(k => obsolete.Contains(k.RunId)).ToArray())
        {
            _stepDispatches.TryRemove(key, out _);
        }

        foreach (var key in _stepAttempts.Keys.Where(k => obsolete.Contains(k.RunId)).ToArray())
        {
            _stepAttempts.TryRemove(key, out _);
        }

        foreach (var key in _idempotency.Where(kvp => obsolete.Contains(kvp.Value.RunId)).Select(kvp => kvp.Key).ToArray())
        {
            _idempotency.TryRemove(key, out _);
        }

        return Task.CompletedTask;
    }

    private IEnumerable<FlowRunRecord> ApplyRunsFilter(Guid? flowId, string? status, string? search, DateTimeOffset? startedFrom, DateTimeOffset? startedTo, bool deepSearch)
    {
        var query = _runs.Values.AsEnumerable();

        if (flowId.HasValue)
            query = query.Where(r => r.FlowId == flowId.Value);

        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(r => string.Equals(r.Status, status, StringComparison.OrdinalIgnoreCase));

        if (startedFrom.HasValue)
            query = query.Where(r => r.StartedAt >= startedFrom.Value);

        if (startedTo.HasValue)
            query = query.Where(r => r.StartedAt <= startedTo.Value);

        if (!string.IsNullOrWhiteSpace(search))
            query = query.Where(r => MatchesRunSearch(r, search, deepSearch));

        return query;
    }

    private bool MatchesRunSearch(FlowRunRecord run, string search, bool deepSearch)
    {
        if (IdContainsIgnoreCase(run.Id, search)
            || ContainsIgnoreCase(run.FlowName, search)
            || ContainsIgnoreCase(run.TriggerKey, search)
            || ContainsIgnoreCase(run.Status, search)
            || ContainsIgnoreCase(run.BackgroundJobId, search))
        {
            return true;
        }

        return deepSearch && MatchesStepRows(run.Id, search);
    }

    private bool MatchesStepRows(Guid runId, string search)
    {
        // Scans this run's current step rows (incl. OutputJson). Enumerate via the per-run step-key
        // index (O(steps_in_run)) and direct-look-up each step, instead of scanning the global _steps
        // dictionary (O(total_steps) per run — quadratic over run history). Attempt history is
        // intentionally not searched — it duplicates the current row.
        if (!_stepKeysByRun.TryGetValue(runId, out var stepKeys))
            return false;

        foreach (var stepKey in stepKeys.Keys)
        {
            if (_steps.TryGetValue((runId, stepKey), out var s)
                && (ContainsIgnoreCase(s.StepKey, search)
                    || ContainsIgnoreCase(s.ErrorMessage, search)
                    || ContainsIgnoreCase(s.OutputJson, search)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsIgnoreCase(string? value, string search)
        => !string.IsNullOrEmpty(value) && value.Contains(search, StringComparison.OrdinalIgnoreCase);

    /// <summary>Length of a <see cref="Guid"/> in its default <c>"D"</c> format.</summary>
    private const int GuidDFormatLength = 36;

    /// <summary>
    /// Returns what <c>ContainsIgnoreCase(id.ToString(), search)</c> returns, without allocating the
    /// 36-character string: the id is formatted into a stack buffer and searched as a span.
    /// </summary>
    /// <remarks>
    /// Runs once per candidate run of every text search, so the string it replaces was ~96 bytes per
    /// run — about 1 MB per search at 10k runs (#189). A term longer than the formatted id cannot
    /// occur in it, which also short-circuits the common case of a long free-text search.
    /// </remarks>
    private static bool IdContainsIgnoreCase(Guid id, string search)
    {
        if (search.Length > GuidDFormatLength)
        {
            return false;
        }

        Span<char> buffer = stackalloc char[GuidDFormatLength];
        if (!id.TryFormat(buffer, out var written))
        {
            return false;
        }

        ReadOnlySpan<char> formatted = buffer[..written];
        return formatted.Contains(search.AsSpan(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Copies a run header so readers get an immutable point-in-time snapshot instead of the live
    /// record the write path mutates in place.
    /// </summary>
    private static FlowRunRecord CloneRunRecord(FlowRunRecord run) => new()
    {
        Id = run.Id,
        FlowId = run.FlowId,
        FlowName = run.FlowName,
        Status = run.Status,
        TriggerKey = run.TriggerKey,
        TriggerDataJson = run.TriggerDataJson,
        TriggerHeaders = run.TriggerHeaders,
        BackgroundJobId = run.BackgroundJobId,
        StartedAt = run.StartedAt,
        CompletedAt = run.CompletedAt,
        SourceRunId = run.SourceRunId
    };

    private static FlowStepRecord CloneStepRecord(FlowStepRecord step) => new()
    {
        RunId = step.RunId,
        StepKey = step.StepKey,
        StepType = step.StepType,
        Status = step.Status,
        InputJson = step.InputJson,
        OutputJson = step.OutputJson,
        ErrorMessage = step.ErrorMessage,
        JobId = step.JobId,
        StartedAt = step.StartedAt,
        CompletedAt = step.CompletedAt,
        AttemptCount = step.AttemptCount,
        EvaluationTraceJson = step.EvaluationTraceJson
    };

    private static FlowStepAttemptRecord CloneStepAttemptRecord(FlowStepAttemptRecord attempt) => new()
    {
        RunId = attempt.RunId,
        StepKey = attempt.StepKey,
        Attempt = attempt.Attempt,
        StepType = attempt.StepType,
        Status = attempt.Status,
        InputJson = attempt.InputJson,
        OutputJson = attempt.OutputJson,
        ErrorMessage = attempt.ErrorMessage,
        JobId = attempt.JobId,
        ServerId = attempt.ServerId,
        StartedAt = attempt.StartedAt,
        CompletedAt = attempt.CompletedAt,
        EvaluationTraceJson = attempt.EvaluationTraceJson
    };

    private static FlowStepAttemptRecord CreateSyntheticAttempt(FlowStepRecord step) => new()
    {
        RunId = step.RunId,
        StepKey = step.StepKey,
        Attempt = 1,
        StepType = step.StepType,
        Status = step.Status,
        InputJson = step.InputJson,
        OutputJson = step.OutputJson,
        ErrorMessage = step.ErrorMessage,
        JobId = step.JobId,
        StartedAt = step.StartedAt,
        CompletedAt = step.CompletedAt,
        EvaluationTraceJson = step.EvaluationTraceJson
    };

    private void NoteOpen(Guid runId, string stepKey)
        => _openStepsByRun.GetOrAdd(runId, _newRunStringSet).TryAdd(stepKey, 0);

    // Both decide on ParseStepStatus, the same parse GetStepStatusesAsync applies, so these readers can never
    // disagree with the status map the engine classifies from.
    private static bool IsOpenStatus(string status)
        => ParseStepStatus(status) is StepStatus.Running or StepStatus.Pending;

    private static bool IsTerminalStatus(string status)
        => ParseStepStatus(status) is StepStatus.Succeeded or StepStatus.Failed or StepStatus.Skipped;

    /// <summary>Parses a decimal iteration index the way the engine writes it: no sign, no padding, no leading zero.</summary>
    private static bool TryParseCanonicalIndex(ReadOnlySpan<char> segment, out int index)
    {
        index = 0;
        if (segment.IsEmpty || segment.Length > 9 || (segment[0] == '0' && segment.Length > 1))
        {
            return false;
        }

        foreach (var c in segment)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }

            index = (index * 10) + (c - '0');
        }

        return true;
    }

    private static StepStatus ParseStepStatus(string status)
    {
        if (Enum.TryParse<StepStatus>(status, ignoreCase: true, out var parsed))
        {
            return parsed;
        }

        return StepStatus.Failed;
    }

    private static (Guid FlowId, string TriggerKey, string IdempotencyKey) NormalizeIdempotencyKey(Guid flowId, string triggerKey, string idempotencyKey)
    {
        return (flowId, triggerKey.Trim().ToLowerInvariant(), IdempotencyKeyStorage.Normalize(idempotencyKey));
    }

    /// <summary>One dispatch-ledger row: the runtime job id once annotated, and when it was recorded or last leased.</summary>
    /// <param name="JobId">The runtime job/message id; <see langword="null"/> until the hand-off returns.</param>
    /// <param name="At">When the row was recorded, re-stamped when <see cref="LeaseUnsentDispatchesAsync(TimeSpan, int, CancellationToken)"/> leases it.</param>
    /// <param name="Token">Which dispatch it is; <see cref="Guid.Empty"/> when the caller gave no token.</param>
    private readonly record struct DispatchEntry(string? JobId, DateTimeOffset At, Guid Token)
    {
        /// <summary>Whether this is the dispatch that was recorded with <paramref name="token"/>.</summary>
        public bool IsOf(Guid token) => token != Guid.Empty && Token == token;
    }

    /// <summary>An idempotency-key registration: the run it maps to and when it was registered.</summary>
    private readonly record struct IdempotencyReservation(Guid RunId, DateTimeOffset RegisteredAt);
}
