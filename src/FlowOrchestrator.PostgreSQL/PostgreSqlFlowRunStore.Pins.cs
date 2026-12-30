using Dapper;
using FlowOrchestrator.Core.Storage;
using Npgsql;

namespace FlowOrchestrator.PostgreSQL;

/// <summary>Manifest versions, pins and parked steps.</summary>
internal sealed partial class PostgreSqlFlowRunStore : IFlowManifestPinStore
{
    /// <summary>What a dispatch-ledger row that was written for a park has for a job id, so that it does not read as unsent.</summary>
    private const string ParkedLedgerMarker = "(parked)";

    /// <summary>Whether somebody holds the claim <c>c</c>, whose lease is <c>l</c>. Without a lease, or with one that does not expire, it is held.</summary>
    private const string IsHeldSql = "(l.run_id IS NULL OR l.expires_at IS NULL OR l.expires_at >= clock_timestamp())";

    private static CommandDefinition Command(string sql, object parameters, CancellationToken cancellationToken)
        => new(sql, parameters, cancellationToken: cancellationToken);

    /// <inheritdoc/>
    public async Task SaveVersionAsync(FlowManifestVersion version, CancellationToken cancellationToken = default)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.ExecuteAsync(Command(
            """
            INSERT INTO flow_manifest_versions (flow_id, manifest_hash, flow_version, format_version, snapshot_json, created_at)
            VALUES (@FlowId, @ManifestHash, @FlowVersion, @FormatVersion, @SnapshotJson, NOW())
            ON CONFLICT (flow_id, manifest_hash) DO NOTHING
            """,
            new { version.FlowId, version.ManifestHash, version.FlowVersion, FormatVersion = (short)version.FormatVersion, version.SnapshotJson },
            cancellationToken)).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<FlowManifestVersion?> GetVersionAsync(Guid flowId, string manifestHash, CancellationToken cancellationToken = default)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        var row = await conn.QuerySingleOrDefaultAsync<(string FlowVersion, short FormatVersion, string SnapshotJson, DateTimeOffset CreatedAt)?>(Command(
            """
            SELECT flow_version, format_version, snapshot_json, created_at
            FROM flow_manifest_versions WHERE flow_id = @FlowId AND manifest_hash = @ManifestHash
            """,
            new { FlowId = flowId, ManifestHash = manifestHash }, cancellationToken)).ConfigureAwait(false);
        return row is not { } version
            ? null
            : new FlowManifestVersion
            {
                FlowId = flowId,
                ManifestHash = manifestHash,
                FlowVersion = version.FlowVersion,
                FormatVersion = (byte)version.FormatVersion,
                SnapshotJson = version.SnapshotJson,
                CreatedAt = version.CreatedAt
            };
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<FlowVersionUsage>> GetVersionUsageAsync(Guid flowId, CancellationToken cancellationToken = default)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        var rows = await conn.QueryAsync<FlowVersionUsage>(Command(
            """
            SELECT v.manifest_hash AS "ManifestHash", v.flow_version AS "FlowVersion", v.created_at AS "CreatedAt",
                   COALESCE(r.active_runs, 0)::int AS "ActiveRuns"
            FROM flow_manifest_versions v
            LEFT JOIN (
                SELECT manifest_hash, COUNT(*) AS active_runs FROM flow_runs
                WHERE flow_id = @FlowId AND status = 'Running' AND manifest_hash IS NOT NULL
                GROUP BY manifest_hash) r ON r.manifest_hash = v.manifest_hash
            WHERE v.flow_id = @FlowId
            ORDER BY v.created_at DESC, v.manifest_hash
            """,
            new { FlowId = flowId }, cancellationToken)).ConfigureAwait(false);
        return rows.AsList();
    }

    /// <inheritdoc/>
    public async Task<PinnedRunStartResult> StartPinnedRunAsync(PinnedRunStart run, CancellationToken cancellationToken = default)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        var inserted = await conn.ExecuteAsync(Command(
            """
            INSERT INTO flow_runs (id, flow_id, flow_name, status, trigger_key, trigger_data_json, background_job_id, started_at, source_run_id, manifest_hash, flow_version)
            VALUES (@RunId, @FlowId, @FlowName, 'Running', @TriggerKey, @TriggerDataJson, @JobId, NOW(), @SourceRunId, @ManifestHash, @FlowVersion)
            ON CONFLICT (id) DO NOTHING
            """,
            run, cancellationToken)).ConfigureAwait(false);
        if (inserted > 0)
        {
            return PinnedRunStartResult.Started;
        }

        var (flowId, hash) = await conn.QuerySingleAsync<(Guid, string?)>(Command(
            "SELECT flow_id, manifest_hash FROM flow_runs WHERE id = @RunId", new { run.RunId }, cancellationToken)).ConfigureAwait(false);
        return flowId == run.FlowId && string.Equals(hash, run.ManifestHash, StringComparison.Ordinal)
            ? PinnedRunStartResult.AlreadyStarted
            : PinnedRunStartResult.RunIdInUse;
    }

    /// <inheritdoc/>
    /// <remarks>Two look-ups by primary key, one of them in a table that is normally empty.</remarks>
    public async ValueTask<RunPin> GetRunPinAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        return await conn.QuerySingleOrDefaultAsync<RunPin>(Command(
            """
            SELECT TRUE AS "RunExists", manifest_hash AS "ManifestHash", flow_version AS "FlowVersion",
                   EXISTS (SELECT 1 FROM flow_step_parks WHERE run_id = @RunId) AS "HasParks"
            FROM flow_runs WHERE id = @RunId
            """,
            new { RunId = runId }, cancellationToken)).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>One round trip and one transaction under the run gate; the second statement has a snapshot taken after it.</remarks>
    public async Task<UnpinRunResult> TryUnpinRunAsync(Guid runId, string expectedHash, CancellationToken cancellationToken = default)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await using var results = await conn.QueryMultipleAsync(Command(
            $"""
            {RunGateExclusiveSql}::text;
            SELECT 1 FROM flow_runs WHERE id = @RunId FOR UPDATE;

            WITH found AS (
                SELECT CASE
                    WHEN r.id IS NULL THEN 4
                    WHEN r.status <> 'Running' THEN 3
                    WHEN r.manifest_hash IS NULL THEN 1
                    WHEN r.manifest_hash <> @ExpectedHash THEN 2
                    ELSE 0 END AS result
                FROM (SELECT 1) AS one LEFT JOIN flow_runs r ON r.id = @RunId
            ),
            unpinned AS (
                UPDATE flow_runs SET manifest_hash = NULL WHERE id = @RunId AND EXISTS (SELECT 1 FROM found WHERE result = 0)
            ),
            {MakeParksDueSql("EXISTS (SELECT 1 FROM found WHERE result IN (0, 1))", "p.woken_at")}
            SELECT result FROM found;
            """,
            new { RunId = runId, ExpectedHash = PostgreSqlText.Storable(expectedHash) }, cancellationToken)).ConfigureAwait(false);
        _ = await results.ReadAsync<string>().ConfigureAwait(false);
        _ = await results.ReadAsync<int>().ConfigureAwait(false);
        return (UnpinRunResult)await results.ReadSingleAsync<int>().ConfigureAwait(false);
    }

    /// <summary>
    /// Two common table expressions that make the run's parks due. The rows are locked in the order of their keys, so that two of these
    /// do not deadlock.
    /// </summary>
    private static string MakeParksDueSql(string condition, string wokenAt) => $"""
            parks AS (
                SELECT step_key FROM flow_step_parks WHERE run_id = @RunId AND {condition} ORDER BY step_key FOR UPDATE
            ),
            due AS (
                UPDATE flow_step_parks AS p SET next_attempt_at = clock_timestamp(), woken_at = {wokenAt}
                FROM parks WHERE p.run_id = @RunId AND p.step_key = parks.step_key
            )
            """;

    /// <inheritdoc/>
    public async Task<PinnedRunCounts> CountPinnedRunsAsync(IReadOnlyCollection<Guid> registeredFlowIds, CancellationToken cancellationToken = default)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        var (own, other) = await conn.QuerySingleAsync<(long, long)>(Command(
            """
            SELECT COUNT(*) FILTER (WHERE flow_id = ANY(@FlowIds)), COUNT(*) FILTER (WHERE NOT flow_id = ANY(@FlowIds))
            FROM flow_runs WHERE status = 'Running' AND manifest_hash IS NOT NULL
            """,
            new { FlowIds = registeredFlowIds.ToArray() }, cancellationToken)).ConfigureAwait(false);
        return new PinnedRunCounts { OfRegisteredFlows = (int)own, OfOtherFlows = (int)other };
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One round trip and one transaction. The first statement takes the locks of a step start: the run gate, shared, so that completing
    /// the run and retrying its steps wait, and the step's own lock. The second has a snapshot taken after them. A worker that is claiming the step at
    /// this moment is not seen; it starts the step after this and ends the park, or the sweep finds the step over.
    /// </remarks>
    public async Task<ParkStepResult> ParkStepAsync(StepPark park, CancellationToken cancellationToken = default)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await using var results = await conn.QueryMultipleAsync(Command(
            ParkStepSql,
            new
            {
                LockKey = $"{park.RunId:N}:{park.StepKey}",
                ParkId = Guid.NewGuid(),
                park.RunId,
                park.FlowId,
                park.StepKey,
                park.StepType,
                park.InputsJson,
                park.PrincipalId,
                CurrentParkId = park.ParkId,
                Reason = (short)park.Reason,
                Detail = PostgreSqlText.Storable(park.Detail),
                FirstDelaySeconds = Math.Max(0d, park.FirstDelay.TotalSeconds),
                Marker = ParkedLedgerMarker
            },
            cancellationToken)).ConfigureAwait(false);
        _ = await results.ReadAsync<string>().ConfigureAwait(false);
        return (ParkStepResult)await results.ReadSingleAsync<int>().ConfigureAwait(false);
    }

    private const string ParkStepSql = $"""
        SELECT pg_advisory_xact_lock(hashtextextended(@LockKey, 0))::text FROM {RunGateSharedFrom};

        WITH found AS (
            SELECT CASE
                WHEN r.status IS DISTINCT FROM 'Running' THEN 0
                WHEN s.status NOT IN ('Running', 'Pending') THEN 1
                WHEN c.run_id IS NOT NULL AND {IsHeldSql} THEN 2
                WHEN @CurrentParkId::uuid IS NOT NULL AND p.park_id IS DISTINCT FROM @CurrentParkId::uuid THEN 3
                WHEN k.cancel_requested OR k.timed_out_at_utc IS NOT NULL OR k.timeout_at_utc <= clock_timestamp() THEN 4
                END AS result
            FROM (SELECT 1) AS one
            LEFT JOIN flow_runs r ON r.id = @RunId
            LEFT JOIN flow_steps s ON s.run_id = @RunId AND s.step_key = @StepKey
            LEFT JOIN flow_step_claims c ON c.run_id = @RunId AND c.step_key = @StepKey
            LEFT JOIN flow_step_leases l ON l.run_id = @RunId AND l.step_key = @StepKey
            LEFT JOIN flow_step_parks p ON p.run_id = @RunId AND p.step_key = @StepKey
            LEFT JOIN flow_run_controls k ON k.run_id = @RunId
        ),
        parked AS (
            INSERT INTO flow_step_parks AS p
                (run_id, step_key, park_id, flow_id, step_type, inputs_json, principal_id, reason, detail, first_parked_at, next_attempt_at)
            SELECT @RunId, @StepKey, @ParkId, @FlowId, @StepType, @InputsJson::text, @PrincipalId::text, @Reason, @Detail::text,
                   clock_timestamp(), clock_timestamp() + make_interval(secs => @FirstDelaySeconds)
            FROM found WHERE result IS NULL
            ON CONFLICT (run_id, step_key) DO UPDATE SET
                reason = EXCLUDED.reason,
                detail = EXCLUDED.detail
            RETURNING p.park_id = @ParkId AS is_new
        ),
        ledger AS (
            INSERT INTO flow_step_dispatches (run_id, step_key, dispatched_at, dispatch_job_id)
            SELECT @RunId, @StepKey, NOW(), @Marker FROM parked WHERE is_new
            ON CONFLICT (run_id, step_key) DO NOTHING
        )
        SELECT COALESCE((SELECT result FROM found), (SELECT CASE WHEN is_new THEN 6 ELSE 5 END FROM parked));
        """;

    /// <inheritdoc/>
    /// <remarks>
    /// Served by <c>ix_flow_step_parks_next_attempt_at</c>: the cost follows the number of parks that are due. <c>SKIP LOCKED</c> makes a sweep on another
    /// replica skip the rows this one holds, and this one never wait for an unpin or a wake-up.
    /// </remarks>
    public async Task<IReadOnlyList<DuePark>> LeaseDueParksAsync(IReadOnlyCollection<Guid> registeredFlowIds, ParkSchedule schedule, int maxCount, CancellationToken cancellationToken = default)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.ExecuteAsync(Command(DeleteFinishedParksSql, new { }, cancellationToken)).ConfigureAwait(false);
        if (maxCount <= 0 || registeredFlowIds.Count == 0)
        {
            return [];
        }

        var rows = await conn.QueryAsync<DueParkRow>(Command(
            LeaseDueParksSql,
            new
            {
                MaxCount = maxCount,
                FlowIds = registeredFlowIds.ToArray(),
                MinDelay = schedule.MinDelay.TotalSeconds,
                MaxDelay = schedule.MaxDelay.TotalSeconds,
                ReportAfter = schedule.ReportAfter.TotalSeconds
            },
            cancellationToken)).ConfigureAwait(false);
        return [.. rows.Select(row => row.ToPark())];
    }

    // now(), not clock_timestamp(): only a stable function can be compared through the index, and without it the planner takes a third of all parks for due and
    // reads the history of all runs.
    private const string DeleteFinishedParksSql = """
        WITH finished AS (
            SELECT p.run_id, p.step_key, r.status IS DISTINCT FROM 'Running' AS is_run_over
            FROM flow_step_parks p
            LEFT JOIN flow_runs r ON r.id = p.run_id
            LEFT JOIN flow_steps s ON s.run_id = p.run_id AND s.step_key = p.step_key
            WHERE p.next_attempt_at <= now()
              AND (r.status IS DISTINCT FROM 'Running' OR s.status NOT IN ('Running', 'Pending'))
            FOR UPDATE OF p SKIP LOCKED
        ),
        gone AS (
            DELETE FROM flow_step_parks p USING finished f
            WHERE p.run_id = f.run_id AND p.step_key = f.step_key
        )
        DELETE FROM flow_step_dispatches d USING finished f
        WHERE f.is_run_over AND d.run_id = f.run_id AND d.step_key = f.step_key
          AND NOT EXISTS (SELECT 1 FROM flow_steps s WHERE s.run_id = d.run_id AND s.step_key = d.step_key)
          AND EXISTS (SELECT 1 FROM flow_steps s WHERE s.run_id = d.run_id)
        """;

    private const string LeaseDueParksSql = $"""
        WITH due AS (
            SELECT p.run_id, p.step_key, p.reported_at IS NOT NULL AS was_reported,
                   EXTRACT(EPOCH FROM clock_timestamp() - p.first_parked_at)::float8 AS age
            FROM flow_step_parks p
            JOIN flow_runs r ON r.id = p.run_id AND r.status = 'Running'
            WHERE p.next_attempt_at <= now()
              AND p.flow_id = ANY(@FlowIds)
              AND NOT EXISTS (
                  SELECT 1 FROM flow_step_claims c
                  LEFT JOIN flow_step_leases l ON l.run_id = c.run_id AND l.step_key = c.step_key
                  WHERE c.run_id = p.run_id AND c.step_key = p.step_key AND {IsHeldSql})
            ORDER BY p.next_attempt_at
            LIMIT @MaxCount
            FOR UPDATE OF p SKIP LOCKED
        )
        UPDATE flow_step_parks AS p
        SET next_attempt_at = clock_timestamp() + make_interval(secs => LEAST(GREATEST(due.age / 4, @MinDelay), @MaxDelay)),
            reported_at = CASE WHEN p.reported_at IS NULL AND due.age >= @ReportAfter THEN clock_timestamp() ELSE p.reported_at END
        FROM due
        WHERE p.run_id = due.run_id AND p.step_key = due.step_key
        RETURNING p.park_id AS "ParkId", p.run_id AS "RunId", p.flow_id AS "FlowId", p.step_key AS "StepKey", p.step_type AS "StepType",
                  p.inputs_json AS "InputsJson", p.principal_id AS "PrincipalId", p.reason AS "Reason", p.detail AS "Detail", due.age AS "ParkedForSeconds",
                  NOT due.was_reported AND p.reported_at IS NOT NULL AS "ReportNow"
        """;

    /// <inheritdoc/>
    public async Task<Guid?> GetParkIdAsync(Guid runId, string stepKey, CancellationToken cancellationToken = default)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        return await conn.ExecuteScalarAsync<Guid?>(Command(
            "SELECT park_id FROM flow_step_parks WHERE run_id = @RunId AND step_key = @StepKey",
            new { RunId = runId, StepKey = stepKey }, cancellationToken)).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The transaction of <see cref="TryAcquireStepLeaseAsync"/>, or of <see cref="TryClaimStepAsync"/>, which then looks at the park and is rolled back when it
    /// is not this one.
    /// </remarks>
    public async Task<ParkedStepClaim> TryClaimParkedStepAsync(
        Guid runId, string stepKey, Guid parkId, string ownerId, TimeSpan? leaseDuration, CancellationToken cancellationToken = default)
    {
        if (leaseDuration is { } duration)
        {
            var lease = await AcquireStepLeaseAsync(runId, stepKey, ownerId, duration, parkId).ConfigureAwait(false);
            return new ParkedStepClaim { Claimed = lease is not null, Lease = lease };
        }

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var claimed = await conn.ExecuteAsync(
            """
            INSERT INTO flow_step_claims (run_id, step_key, claimed_at)
            VALUES (@RunId, @StepKey, NOW())
            ON CONFLICT (run_id, step_key) DO NOTHING
            """,
            new { RunId = runId, StepKey = stepKey }, tx).ConfigureAwait(false);
        if (claimed == 0 || !await IsParkedAsAsync(conn, tx, runId, stepKey, parkId).ConfigureAwait(false))
        {
            return default;
        }

        await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return new ParkedStepClaim { Claimed = true };
    }

    /// <summary>Whether the step's park is <paramref name="parkId"/>. The row stays locked, so that it cannot go before the claim is there.</summary>
    private static async Task<bool> IsParkedAsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid runId, string stepKey, Guid parkId)
        => await conn.ExecuteScalarAsync<int?>(
            "SELECT 1 FROM flow_step_parks WHERE run_id = @RunId AND step_key = @StepKey AND park_id = @ParkId FOR UPDATE",
            new { RunId = runId, StepKey = stepKey, ParkId = parkId }, tx).ConfigureAwait(false) is not null;

    /// <inheritdoc/>
    public async Task WakeParksAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.ExecuteAsync(Command($"WITH {MakeParksDueSql("woken_at IS NULL", "clock_timestamp()")} SELECT 1", new { RunId = runId }, cancellationToken)).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>The lease is locked before the park, so that no other worker takes it over in between.</remarks>
    public async Task ClearParkAsync(Guid runId, string stepKey, StepLease? lease, CancellationToken cancellationToken = default)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.ExecuteAsync(Command(
            """
            WITH held AS MATERIALIZED (
                SELECT 1 FROM flow_step_leases
                WHERE run_id = @RunId AND step_key = @StepKey AND fence = @Fence::bigint AND expires_at IS NOT NULL
                FOR SHARE
            )
            DELETE FROM flow_step_parks
            WHERE run_id = @RunId AND step_key = @StepKey AND (@Fence::bigint IS NULL OR EXISTS (SELECT 1 FROM held))
            """,
            new { RunId = runId, StepKey = stepKey, Fence = lease?.Fence }, cancellationToken)).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<BlockedRunPage> GetBlockedRunsAsync(bool includeUnreported, int take, Guid? runId = null, CancellationToken cancellationToken = default)
    {
        var ofRun = runId is null ? string.Empty : "AND p.run_id = @RunId";
        await using var conn = new NpgsqlConnection(_connectionString);
        await using var results = await conn.QueryMultipleAsync(Command(
            $"""
            SELECT COUNT(*) FROM flow_step_parks p
            JOIN flow_runs r ON r.id = p.run_id AND r.status = 'Running'
            WHERE (@All OR p.reported_at IS NOT NULL) {ofRun};

            SELECT p.run_id, p.flow_id, p.step_key, p.reason, p.detail, p.first_parked_at, p.reported_at IS NOT NULL
            FROM flow_step_parks p
            JOIN flow_runs r ON r.id = p.run_id AND r.status = 'Running'
            WHERE (@All OR p.reported_at IS NOT NULL) {ofRun}
            ORDER BY p.first_parked_at, p.run_id, p.step_key
            LIMIT @Take;
            """,
            new { All = includeUnreported, Take = take, RunId = runId }, cancellationToken)).ConfigureAwait(false);
        var total = await results.ReadSingleAsync<long>().ConfigureAwait(false);
        var rows = await results.ReadAsync<(Guid RunId, Guid FlowId, string StepKey, short Reason, string? Detail, DateTimeOffset FirstParkedAt, bool IsReported)>().ConfigureAwait(false);
        return new BlockedRunPage
        {
            TotalCount = (int)total,
            Items =
            [
                .. rows.Select(row => new BlockedStep
                {
                    RunId = row.RunId,
                    FlowId = row.FlowId,
                    StepKey = row.StepKey,
                    Reason = (RunBlockedReason)row.Reason,
                    Detail = row.Detail,
                    FirstParkedAt = row.FirstParkedAt,
                    IsReported = row.IsReported
                })
            ]
        };
    }

    /// <summary>A row of <see cref="LeaseDueParksSql"/>.</summary>
    private sealed record DueParkRow(
        Guid ParkId, Guid RunId, Guid FlowId, string StepKey, string StepType, string? InputsJson, string? PrincipalId, short Reason, string? Detail, double ParkedForSeconds, bool ReportNow)
    {
        public DuePark ToPark() => new()
        {
            ParkId = ParkId,
            RunId = RunId,
            FlowId = FlowId,
            StepKey = StepKey,
            StepType = StepType,
            InputsJson = InputsJson,
            PrincipalId = PrincipalId,
            Reason = (RunBlockedReason)Reason,
            Detail = Detail,
            ParkedFor = TimeSpan.FromSeconds(ParkedForSeconds),
            ReportNow = ReportNow
        };
    }
}
