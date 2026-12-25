using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.StressHarness.Instrumentation;

// Counting decorators around every storage interface the engine talks to.
//
// Every member — including the ones with a default interface implementation — is forwarded to the
// inner store explicitly. Leaving a default member un-forwarded would silently swap a backend's
// optimised override (e.g. IsStepClaimedAsync's primary-key lookup) for the interface's O(n)
// fallback, and the harness would then measure a configuration no production host runs.

/// <summary>Counting decorator for <see cref="IFlowRunStore"/>.</summary>
/// <param name="inner">The real store.</param>
/// <param name="c">The shared counter.</param>
internal sealed class CountingFlowRunStore(IFlowRunStore inner, StoreCallCounter c) : IFlowRunStore
{
    private const string P = "IFlowRunStore.";

    /// <inheritdoc/>
    public async Task<FlowRunRecord> StartRunAsync(Guid flowId, string flowName, Guid runId, string triggerKey, string? triggerData, string? jobId, Guid? sourceRunId = null)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.StartRunAsync(flowId, flowName, runId, triggerKey, triggerData, jobId, sourceRunId).ConfigureAwait(false); }
        finally { c.End(P + nameof(StartRunAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<FlowRunRecord>> GetDerivedRunsAsync(Guid sourceRunId)
    {
        var t = StoreCallCounter.Begin();
        IReadOnlyList<FlowRunRecord>? r = null;
        try { return r = await inner.GetDerivedRunsAsync(sourceRunId).ConfigureAwait(false); }
        finally { c.End(P + nameof(GetDerivedRunsAsync), t, r?.Count ?? 0); }
    }

    /// <inheritdoc/>
    public async Task RecordStepStartAsync(Guid runId, string stepKey, string stepType, string? inputJson, string? jobId)
    {
        var t = StoreCallCounter.Begin();
        try { await inner.RecordStepStartAsync(runId, stepKey, stepType, inputJson, jobId).ConfigureAwait(false); }
        finally { c.End(P + nameof(RecordStepStartAsync), t); }
    }

    /// <inheritdoc/>
    public async Task RecordStepStartAsync(Guid runId, string stepKey, string stepType, string? inputJson, string? jobId, string? serverId)
    {
        var t = StoreCallCounter.Begin();
        try { await inner.RecordStepStartAsync(runId, stepKey, stepType, inputJson, jobId, serverId).ConfigureAwait(false); }
        finally { c.End(P + nameof(RecordStepStartAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<bool> TryRecordLeasedStepStartAsync(StepLease lease, string stepType, string? inputJson, string? jobId, string? serverId)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.TryRecordLeasedStepStartAsync(lease, stepType, inputJson, jobId, serverId).ConfigureAwait(false); }
        finally { c.End(P + nameof(TryRecordLeasedStepStartAsync), t); }
    }

    /// <inheritdoc/>
    public async Task RecordStepCompleteAsync(Guid runId, string stepKey, string status, string? outputJson, string? errorMessage)
    {
        var t = StoreCallCounter.Begin();
        try { await inner.RecordStepCompleteAsync(runId, stepKey, status, outputJson, errorMessage).ConfigureAwait(false); }
        finally { c.End(P + nameof(RecordStepCompleteAsync), t); }
    }

    /// <inheritdoc/>
    public async Task CompleteRunAsync(Guid runId, string status)
    {
        var t = StoreCallCounter.Begin();
        try { await inner.CompleteRunAsync(runId, status).ConfigureAwait(false); }
        finally { c.End(P + nameof(CompleteRunAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<bool> CompleteRunIfActiveAsync(Guid runId, string status)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.CompleteRunIfActiveAsync(runId, status).ConfigureAwait(false); }
        finally { c.End(P + nameof(CompleteRunIfActiveAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<bool> TryCompleteRunAsync(RunCompletion completion)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.TryCompleteRunAsync(completion).ConfigureAwait(false); }
        finally { c.End(P + nameof(TryCompleteRunAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<StepRetryReset> TryRetryStepAsync(StepRetry retry)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.TryRetryStepAsync(retry).ConfigureAwait(false); }
        finally { c.End(P + nameof(TryRetryStepAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<FlowRunRecord>> GetRunsAsync(Guid? flowId = null, int skip = 0, int take = 50)
    {
        var t = StoreCallCounter.Begin();
        IReadOnlyList<FlowRunRecord>? r = null;
        try { return r = await inner.GetRunsAsync(flowId, skip, take).ConfigureAwait(false); }
        finally { c.End(P + nameof(GetRunsAsync), t, r?.Count ?? 0); }
    }

    /// <inheritdoc/>
    public async Task<(IReadOnlyList<FlowRunRecord> Runs, int TotalCount)> GetRunsPageAsync(Guid? flowId = null, string? status = null, int skip = 0, int take = 50, string? search = null)
    {
        var t = StoreCallCounter.Begin();
        var rows = 0;
        try
        {
            var r = await inner.GetRunsPageAsync(flowId, status, skip, take, search).ConfigureAwait(false);
            rows = r.Runs.Count;
            return r;
        }
        finally { c.End(P + nameof(GetRunsPageAsync), t, rows); }
    }

    /// <inheritdoc/>
    public async Task<(IReadOnlyList<FlowRunRecord> Runs, int TotalCount)> GetRunsPageAsync(Guid? flowId, string? status, int skip, int take, string? search, bool deepSearch, DateTimeOffset? startedFrom = null, DateTimeOffset? startedTo = null)
    {
        var t = StoreCallCounter.Begin();
        var rows = 0;
        try
        {
            var r = await inner.GetRunsPageAsync(flowId, status, skip, take, search, deepSearch, startedFrom, startedTo).ConfigureAwait(false);
            rows = r.Runs.Count;
            return r;
        }
        finally { c.End(P + nameof(GetRunsPageAsync) + "(deep)", t, rows); }
    }

    /// <inheritdoc/>
    public async Task<RunSearchPage> SearchRunsAsync(RunSearchQuery query, CancellationToken cancellationToken = default)
    {
        var t = StoreCallCounter.Begin();
        RunSearchPage? r = null;
        try { return r = await inner.SearchRunsAsync(query, cancellationToken).ConfigureAwait(false); }
        finally { c.End(P + nameof(SearchRunsAsync), t, r?.Runs.Count ?? 0); }
    }

    /// <inheritdoc/>
    public async Task<FlowRunRecord?> GetRunDetailAsync(Guid runId)
    {
        var t = StoreCallCounter.Begin();
        FlowRunRecord? r = null;
        try { return r = await inner.GetRunDetailAsync(runId).ConfigureAwait(false); }
        finally { c.End(P + nameof(GetRunDetailAsync), t, r?.Steps?.Count ?? 0); }
    }

    /// <inheritdoc/>
    public async Task<FlowRunRecord?> GetRunAsync(Guid runId)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.GetRunAsync(runId).ConfigureAwait(false); }
        finally { c.End(P + nameof(GetRunAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<FlowStepRecord?> GetStepAsync(Guid runId, string stepKey)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.GetStepAsync(runId, stepKey).ConfigureAwait(false); }
        finally { c.End(P + nameof(GetStepAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<DashboardStatistics> GetStatisticsAsync()
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.GetStatisticsAsync().ConfigureAwait(false); }
        finally { c.End(P + nameof(GetStatisticsAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<RunTimeseriesBucket>> GetRunTimeseriesAsync(RunTimeseriesGranularity granularity, DateTimeOffset since, DateTimeOffset until, Guid? flowId = null)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.GetRunTimeseriesAsync(granularity, since, until, flowId).ConfigureAwait(false); }
        finally { c.End(P + nameof(GetRunTimeseriesAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<FlowRunRecord>> GetActiveRunsAsync()
    {
        var t = StoreCallCounter.Begin();
        IReadOnlyList<FlowRunRecord>? r = null;
        try { return r = await inner.GetActiveRunsAsync().ConfigureAwait(false); }
        finally { c.End(P + nameof(GetActiveRunsAsync), t, r?.Count ?? 0); }
    }

    /// <inheritdoc/>
    public async Task<bool> RetryStepAsync(Guid runId, string stepKey)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.RetryStepAsync(runId, stepKey).ConfigureAwait(false); }
        finally { c.End(P + nameof(RetryStepAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<bool> TryCompleteRunningStepAsync(Guid runId, string stepKey, string status, string? outputJson, string? errorMessage)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.TryCompleteRunningStepAsync(runId, stepKey, status, outputJson, errorMessage).ConfigureAwait(false); }
        finally { c.End(P + nameof(TryCompleteRunningStepAsync), t); }
    }

    /// <inheritdoc/>
    public async Task ResetCascadeSkippedDependentsAsync(Guid runId, IReadOnlyCollection<string> stepKeys)
    {
        var t = StoreCallCounter.Begin();
        try { await inner.ResetCascadeSkippedDependentsAsync(runId, stepKeys).ConfigureAwait(false); }
        finally { c.End(P + nameof(ResetCascadeSkippedDependentsAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<bool> TryRecordDispatchAsync(Guid runId, string stepKey, Guid token, CancellationToken ct)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.TryRecordDispatchAsync(runId, stepKey, token, ct).ConfigureAwait(false); }
        finally { c.End(P + nameof(TryRecordDispatchAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<bool> RenewDispatchAsync(Guid runId, string stepKey, Guid token, CancellationToken ct)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.RenewDispatchAsync(runId, stepKey, token, ct).ConfigureAwait(false); }
        finally { c.End(P + nameof(RenewDispatchAsync), t); }
    }

    /// <inheritdoc/>
    public async Task AnnotateDispatchAsync(Guid runId, string stepKey, Guid token, string jobId, CancellationToken ct)
    {
        var t = StoreCallCounter.Begin();
        try { await inner.AnnotateDispatchAsync(runId, stepKey, token, jobId, ct).ConfigureAwait(false); }
        finally { c.End(P + nameof(AnnotateDispatchAsync), t); }
    }

    /// <inheritdoc/>
    public async Task ReleaseDispatchAsync(Guid runId, string stepKey, Guid token, CancellationToken ct)
    {
        var t = StoreCallCounter.Begin();
        try { await inner.ReleaseDispatchAsync(runId, stepKey, token, ct).ConfigureAwait(false); }
        finally { c.End(P + nameof(ReleaseDispatchAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<bool> TryRecordDispatchAsync(Guid runId, string stepKey, CancellationToken ct = default)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.TryRecordDispatchAsync(runId, stepKey, ct).ConfigureAwait(false); }
        finally { c.End(P + nameof(TryRecordDispatchAsync), t); }
    }

    /// <inheritdoc/>
    public async Task AnnotateDispatchAsync(Guid runId, string stepKey, string jobId, CancellationToken ct = default)
    {
        var t = StoreCallCounter.Begin();
        try { await inner.AnnotateDispatchAsync(runId, stepKey, jobId, ct).ConfigureAwait(false); }
        finally { c.End(P + nameof(AnnotateDispatchAsync), t); }
    }

    /// <inheritdoc/>
    public async Task ReleaseDispatchAsync(Guid runId, string stepKey, CancellationToken ct = default)
    {
        var t = StoreCallCounter.Begin();
        try { await inner.ReleaseDispatchAsync(runId, stepKey, ct).ConfigureAwait(false); }
        finally { c.End(P + nameof(ReleaseDispatchAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlySet<string>> GetDispatchedStepKeysAsync(Guid runId)
    {
        var t = StoreCallCounter.Begin();
        IReadOnlySet<string>? r = null;
        try { return r = await inner.GetDispatchedStepKeysAsync(runId).ConfigureAwait(false); }
        finally { c.End(P + nameof(GetDispatchedStepKeysAsync), t, r?.Count ?? 0); }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<UnsentDispatch>> LeaseUnsentDispatchesAsync(TimeSpan minimumAge, int maxCount, CancellationToken ct = default)
    {
        var t = StoreCallCounter.Begin();
        IReadOnlyList<UnsentDispatch>? r = null;
        try { return r = await inner.LeaseUnsentDispatchesAsync(minimumAge, maxCount, ct).ConfigureAwait(false); }
        finally { c.End(P + nameof(LeaseUnsentDispatchesAsync), t, r?.Count ?? 0); }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<UnsentDispatch>> LeaseUnsentDispatchesAsync(IReadOnlyCollection<Guid> registeredFlowIds, TimeSpan minimumAge, int maxCount, CancellationToken ct)
    {
        var t = StoreCallCounter.Begin();
        IReadOnlyList<UnsentDispatch>? r = null;
        try { return r = await inner.LeaseUnsentDispatchesAsync(registeredFlowIds, minimumAge, maxCount, ct).ConfigureAwait(false); }
        finally { c.End(P + nameof(LeaseUnsentDispatchesAsync), t, r?.Count ?? 0); }
    }

    /// <inheritdoc/>
    public async Task<bool> IsStepDispatchedAsync(Guid runId, string stepKey)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.IsStepDispatchedAsync(runId, stepKey).ConfigureAwait(false); }
        finally { c.End(P + nameof(IsStepDispatchedAsync), t); }
    }
}

/// <summary>Counting decorator for <see cref="IFlowRunRuntimeStore"/>.</summary>
/// <param name="inner">The real store.</param>
/// <param name="c">The shared counter.</param>
internal sealed class CountingFlowRunRuntimeStore(IFlowRunRuntimeStore inner, StoreCallCounter c) : IFlowRunRuntimeStore
{
    private const string P = "IFlowRunRuntimeStore.";

    /// <summary>Operation name of both <c>GetStepStatusesAsync</c> overloads (whole run and keyed); its row count is the per-step status-read signal.</summary>
    public const string GetStepStatusesOp = P + nameof(GetStepStatusesAsync);

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, StepStatus>> GetStepStatusesAsync(Guid runId)
    {
        var t = StoreCallCounter.Begin();
        IReadOnlyDictionary<string, StepStatus>? r = null;
        try { return r = await inner.GetStepStatusesAsync(runId).ConfigureAwait(false); }
        finally { c.End(GetStepStatusesOp, t, r?.Count ?? 0); }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Counted under <see cref="GetStepStatusesOp"/> together with the whole-run read, so the "status rows per
    /// iteration" figure is every status row the engine read, keyed (frontier) or not.
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, StepStatus>> GetStepStatusesAsync(Guid runId, IReadOnlyCollection<string> stepKeys)
    {
        var t = StoreCallCounter.Begin();
        IReadOnlyDictionary<string, StepStatus>? r = null;
        try { return r = await inner.GetStepStatusesAsync(runId, stepKeys).ConfigureAwait(false); }
        finally { c.End(GetStepStatusesOp, t, r?.Count ?? 0); }
    }

    /// <inheritdoc/>
    public async Task<bool> HasRunningOrPendingStepAsync(Guid runId)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.HasRunningOrPendingStepAsync(runId).ConfigureAwait(false); }
        finally { c.End(P + nameof(HasRunningOrPendingStepAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<int> CountSettledIterationsAsync(Guid runId, string loopStepKey, int iterations, IReadOnlyCollection<string> bodyStepKeys)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.CountSettledIterationsAsync(runId, loopStepKey, iterations, bodyStepKeys).ConfigureAwait(false); }
        finally { c.End(P + nameof(CountSettledIterationsAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<StepLease?> TryAcquireStepLeaseAsync(Guid runId, string stepKey, string ownerId, TimeSpan duration)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.TryAcquireStepLeaseAsync(runId, stepKey, ownerId, duration).ConfigureAwait(false); }
        finally { c.End(P + nameof(TryAcquireStepLeaseAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<StepLease>> RenewStepLeasesAsync(IReadOnlyList<StepLease> leases, TimeSpan duration)
    {
        var t = StoreCallCounter.Begin();
        IReadOnlyList<StepLease>? r = null;
        try { return r = await inner.RenewStepLeasesAsync(leases, duration).ConfigureAwait(false); }
        finally { c.End(P + nameof(RenewStepLeasesAsync), t, r?.Count ?? 0); }
    }

    /// <inheritdoc/>
    public async Task<bool> ReleaseStepLeaseAsync(StepLease lease)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.ReleaseStepLeaseAsync(lease).ConfigureAwait(false); }
        finally { c.End(P + nameof(ReleaseStepLeaseAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<bool> PinStepLeaseAsync(StepLease lease)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.PinStepLeaseAsync(lease).ConfigureAwait(false); }
        finally { c.End(P + nameof(PinStepLeaseAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<bool> TryRecordLeasedStepCompleteAsync(StepLease lease, string status, string? outputJson, string? errorMessage)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.TryRecordLeasedStepCompleteAsync(lease, status, outputJson, errorMessage).ConfigureAwait(false); }
        finally { c.End(P + nameof(TryRecordLeasedStepCompleteAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ExpiredStepLease>> LeaseExpiredStepLeasesAsync(TimeSpan redeliveryBackoff, int maxCount)
    {
        var t = StoreCallCounter.Begin();
        IReadOnlyList<ExpiredStepLease>? r = null;
        try { return r = await inner.LeaseExpiredStepLeasesAsync(redeliveryBackoff, maxCount).ConfigureAwait(false); }
        finally { c.End(P + nameof(LeaseExpiredStepLeasesAsync), t, r?.Count ?? 0); }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ExpiredStepLease>> LeaseExpiredStepLeasesAsync(IReadOnlyCollection<Guid> registeredFlowIds, TimeSpan redeliveryBackoff, int maxCount)
    {
        var t = StoreCallCounter.Begin();
        IReadOnlyList<ExpiredStepLease>? r = null;
        try { return r = await inner.LeaseExpiredStepLeasesAsync(registeredFlowIds, redeliveryBackoff, maxCount).ConfigureAwait(false); }
        finally { c.End(P + nameof(LeaseExpiredStepLeasesAsync), t, r?.Count ?? 0); }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyCollection<string>> GetClaimedStepKeysAsync(Guid runId)
    {
        var t = StoreCallCounter.Begin();
        IReadOnlyCollection<string>? r = null;
        try { return r = await inner.GetClaimedStepKeysAsync(runId).ConfigureAwait(false); }
        finally { c.End(P + nameof(GetClaimedStepKeysAsync), t, r?.Count ?? 0); }
    }

    /// <inheritdoc/>
    public async Task<bool> IsStepClaimedAsync(Guid runId, string stepKey)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.IsStepClaimedAsync(runId, stepKey).ConfigureAwait(false); }
        finally { c.End(P + nameof(IsStepClaimedAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> ReleaseOrphanedClaimsAsync(Guid runId, TimeSpan minimumAge)
    {
        var t = StoreCallCounter.Begin();
        IReadOnlyList<string>? r = null;
        try { return r = await inner.ReleaseOrphanedClaimsAsync(runId, minimumAge).ConfigureAwait(false); }
        finally { c.End(P + nameof(ReleaseOrphanedClaimsAsync), t, r?.Count ?? 0); }
    }

    /// <inheritdoc/>
    public async Task<bool> TryClaimStepAsync(Guid runId, string stepKey)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.TryClaimStepAsync(runId, stepKey).ConfigureAwait(false); }
        finally { c.End(P + nameof(TryClaimStepAsync), t); }
    }

    /// <inheritdoc/>
    public async Task ReleaseStepClaimAsync(Guid runId, string stepKey)
    {
        var t = StoreCallCounter.Begin();
        try { await inner.ReleaseStepClaimAsync(runId, stepKey).ConfigureAwait(false); }
        finally { c.End(P + nameof(ReleaseStepClaimAsync), t); }
    }

    /// <inheritdoc/>
    public async Task RecordSkippedStepAsync(Guid runId, string stepKey, string stepType, string? reason)
    {
        var t = StoreCallCounter.Begin();
        try { await inner.RecordSkippedStepAsync(runId, stepKey, stepType, reason).ConfigureAwait(false); }
        finally { c.End(P + nameof(RecordSkippedStepAsync), t); }
    }

    /// <inheritdoc/>
    public async Task RecordSkippedStepAsync(Guid runId, string stepKey, string stepType, string? reason, string? evaluationTraceJson)
    {
        var t = StoreCallCounter.Begin();
        try { await inner.RecordSkippedStepAsync(runId, stepKey, stepType, reason, evaluationTraceJson).ConfigureAwait(false); }
        finally { c.End(P + nameof(RecordSkippedStepAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<bool> TryRecordSkippedStepAsync(StepSkip skip)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.TryRecordSkippedStepAsync(skip).ConfigureAwait(false); }
        finally { c.End(P + nameof(TryRecordSkippedStepAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<string?> GetRunStatusAsync(Guid runId)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.GetRunStatusAsync(runId).ConfigureAwait(false); }
        finally { c.End(P + nameof(GetRunStatusAsync), t); }
    }
}

/// <summary>Counting decorator for <see cref="IFlowRunControlStore"/>.</summary>
/// <param name="inner">The real store.</param>
/// <param name="c">The shared counter.</param>
internal sealed class CountingFlowRunControlStore(IFlowRunControlStore inner, StoreCallCounter c) : IFlowRunControlStore
{
    private const string P = "IFlowRunControlStore.";

    /// <inheritdoc/>
    public async Task ConfigureRunAsync(Guid runId, Guid flowId, string triggerKey, string? idempotencyKey, DateTimeOffset? timeoutAtUtc)
    {
        var t = StoreCallCounter.Begin();
        try { await inner.ConfigureRunAsync(runId, flowId, triggerKey, idempotencyKey, timeoutAtUtc).ConfigureAwait(false); }
        finally { c.End(P + nameof(ConfigureRunAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<FlowRunControlRecord?> GetRunControlAsync(Guid runId)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.GetRunControlAsync(runId).ConfigureAwait(false); }
        finally { c.End(P + nameof(GetRunControlAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<bool> RequestCancelAsync(Guid runId, string? reason)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.RequestCancelAsync(runId, reason).ConfigureAwait(false); }
        finally { c.End(P + nameof(RequestCancelAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<bool> MarkTimedOutAsync(Guid runId, string? reason)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.MarkTimedOutAsync(runId, reason).ConfigureAwait(false); }
        finally { c.End(P + nameof(MarkTimedOutAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<bool> ExtendDeadlineAsync(Guid runId, DateTimeOffset? newTimeoutAtUtc)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.ExtendDeadlineAsync(runId, newTimeoutAtUtc).ConfigureAwait(false); }
        finally { c.End(P + nameof(ExtendDeadlineAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<Guid?> FindRunIdByIdempotencyKeyAsync(Guid flowId, string triggerKey, string idempotencyKey)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.FindRunIdByIdempotencyKeyAsync(flowId, triggerKey, idempotencyKey).ConfigureAwait(false); }
        finally { c.End(P + nameof(FindRunIdByIdempotencyKeyAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<bool> ReleaseIdempotencyKeyAsync(Guid flowId, string triggerKey, string idempotencyKey, Guid runId)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.ReleaseIdempotencyKeyAsync(flowId, triggerKey, idempotencyKey, runId).ConfigureAwait(false); }
        finally { c.End(P + nameof(ReleaseIdempotencyKeyAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<bool> TryRegisterIdempotencyKeyAsync(Guid flowId, string triggerKey, string idempotencyKey, Guid runId)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.TryRegisterIdempotencyKeyAsync(flowId, triggerKey, idempotencyKey, runId).ConfigureAwait(false); }
        finally { c.End(P + nameof(TryRegisterIdempotencyKeyAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<Guid?> TryTakeOverStaleIdempotencyKeyAsync(Guid flowId, string triggerKey, string idempotencyKey, Guid staleRunId, Guid newRunId, TimeSpan reservationTimeout)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.TryTakeOverStaleIdempotencyKeyAsync(flowId, triggerKey, idempotencyKey, staleRunId, newRunId, reservationTimeout).ConfigureAwait(false); }
        finally { c.End(P + nameof(TryTakeOverStaleIdempotencyKeyAsync), t); }
    }
}

/// <summary>Counting decorator for <see cref="IOutputsRepository"/>.</summary>
/// <param name="inner">The real repository.</param>
/// <param name="c">The shared counter.</param>
internal sealed class CountingOutputsRepository(IOutputsRepository inner, StoreCallCounter c) : IOutputsRepository
{
    private const string P = "IOutputsRepository.";

    /// <inheritdoc/>
    public async ValueTask SaveStepOutputAsync(IExecutionContext ctx, IFlowDefinition flow, IStepInstance step, IStepResult result)
    {
        var t = StoreCallCounter.Begin();
        try { await inner.SaveStepOutputAsync(ctx, flow, step, result).ConfigureAwait(false); }
        finally { c.End(P + nameof(SaveStepOutputAsync), t); }
    }

    /// <inheritdoc/>
    public async ValueTask SaveTriggerDataAsync(ITriggerContext ctx, IFlowDefinition flow, ITrigger trigger)
    {
        var t = StoreCallCounter.Begin();
        try { await inner.SaveTriggerDataAsync(ctx, flow, trigger).ConfigureAwait(false); }
        finally { c.End(P + nameof(SaveTriggerDataAsync), t); }
    }

    /// <inheritdoc/>
    public async ValueTask<object?> GetTriggerDataAsync(Guid runId)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.GetTriggerDataAsync(runId).ConfigureAwait(false); }
        finally { c.End(P + nameof(GetTriggerDataAsync), t); }
    }

    /// <inheritdoc/>
    public async ValueTask SaveTriggerHeadersAsync(ITriggerContext ctx, IFlowDefinition flow, ITrigger trigger)
    {
        var t = StoreCallCounter.Begin();
        try { await inner.SaveTriggerHeadersAsync(ctx, flow, trigger).ConfigureAwait(false); }
        finally { c.End(P + nameof(SaveTriggerHeadersAsync), t); }
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyDictionary<string, string>?> GetTriggerHeadersAsync(Guid runId)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.GetTriggerHeadersAsync(runId).ConfigureAwait(false); }
        finally { c.End(P + nameof(GetTriggerHeadersAsync), t); }
    }

    /// <inheritdoc/>
    public async ValueTask SaveStepInputAsync(IExecutionContext ctx, IFlowDefinition flow, IStepInstance step)
    {
        var t = StoreCallCounter.Begin();
        try { await inner.SaveStepInputAsync(ctx, flow, step).ConfigureAwait(false); }
        finally { c.End(P + nameof(SaveStepInputAsync), t); }
    }

    /// <inheritdoc/>
    public async ValueTask<object?> GetStepOutputAsync(Guid runId, string stepKey)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.GetStepOutputAsync(runId, stepKey).ConfigureAwait(false); }
        finally { c.End(P + nameof(GetStepOutputAsync), t); }
    }
}

/// <summary>Counting decorator for <see cref="IFlowSignalStore"/>.</summary>
/// <param name="inner">The real store.</param>
/// <param name="c">The shared counter.</param>
internal sealed class CountingFlowSignalStore(IFlowSignalStore inner, StoreCallCounter c) : IFlowSignalStore
{
    private const string P = "IFlowSignalStore.";

    /// <summary>Operation name of <see cref="RegisterWaiterAsync"/>.</summary>
    public const string RegisterWaiterOp = P + nameof(RegisterWaiterAsync);

    /// <summary>Operation name of both deliveries.</summary>
    public const string DeliverSignalOp = P + nameof(DeliverSignalAsync);

    /// <inheritdoc/>
    public async ValueTask RegisterWaiterAsync(Guid runId, string stepKey, string signalName, DateTimeOffset? expiresAt, CancellationToken ct = default)
    {
        var t = StoreCallCounter.Begin();
        try { await inner.RegisterWaiterAsync(runId, stepKey, signalName, expiresAt, ct).ConfigureAwait(false); }
        finally { c.End(RegisterWaiterOp, t); }
    }

    /// <inheritdoc/>
    public async ValueTask<SignalDeliveryResult> DeliverSignalAsync(Guid runId, string signalName, string payloadJson, CancellationToken ct = default)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.DeliverSignalAsync(runId, signalName, payloadJson, ct).ConfigureAwait(false); }
        finally { c.End(DeliverSignalOp, t); }
    }

    /// <inheritdoc/>
    public async ValueTask<SignalDeliveryResult> DeliverSignalAsync(Guid runId, string signalName, string payloadJson, Guid dispatchToken, CancellationToken ct)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.DeliverSignalAsync(runId, signalName, payloadJson, dispatchToken, ct).ConfigureAwait(false); }
        finally { c.End(DeliverSignalOp, t); }
    }

    /// <inheritdoc/>
    public async ValueTask<FlowSignalWaiter?> GetWaiterAsync(Guid runId, string stepKey, CancellationToken ct = default)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.GetWaiterAsync(runId, stepKey, ct).ConfigureAwait(false); }
        finally { c.End(P + nameof(GetWaiterAsync), t); }
    }

    /// <inheritdoc/>
    public async ValueTask RemoveWaiterAsync(Guid runId, string stepKey, CancellationToken ct = default)
    {
        var t = StoreCallCounter.Begin();
        try { await inner.RemoveWaiterAsync(runId, stepKey, ct).ConfigureAwait(false); }
        finally { c.End(P + nameof(RemoveWaiterAsync), t); }
    }
}

/// <summary>Counting decorator for <see cref="IFlowStore"/>.</summary>
/// <param name="inner">The real store.</param>
/// <param name="c">The shared counter.</param>
internal sealed class CountingFlowStore(IFlowStore inner, StoreCallCounter c) : IFlowStore
{
    private const string P = "IFlowStore.";

    /// <inheritdoc/>
    public async Task<IReadOnlyList<FlowDefinitionRecord>> GetAllAsync()
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.GetAllAsync().ConfigureAwait(false); }
        finally { c.End(P + nameof(GetAllAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<FlowDefinitionRecord?> GetByIdAsync(Guid id)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.GetByIdAsync(id).ConfigureAwait(false); }
        finally { c.End(P + nameof(GetByIdAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<FlowDefinitionRecord> SaveAsync(FlowDefinitionRecord record)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.SaveAsync(record).ConfigureAwait(false); }
        finally { c.End(P + nameof(SaveAsync), t); }
    }

    /// <inheritdoc/>
    public async Task DeleteAsync(Guid id)
    {
        var t = StoreCallCounter.Begin();
        try { await inner.DeleteAsync(id).ConfigureAwait(false); }
        finally { c.End(P + nameof(DeleteAsync), t); }
    }

    /// <inheritdoc/>
    public async Task<FlowDefinitionRecord> SetEnabledAsync(Guid id, bool enabled)
    {
        var t = StoreCallCounter.Begin();
        try { return await inner.SetEnabledAsync(id, enabled).ConfigureAwait(false); }
        finally { c.End(P + nameof(SetEnabledAsync), t); }
    }
}
