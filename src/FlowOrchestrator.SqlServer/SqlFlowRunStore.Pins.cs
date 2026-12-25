using Dapper;
using FlowOrchestrator.Core.Storage;
using Microsoft.Data.SqlClient;

namespace FlowOrchestrator.SqlServer;

/// <summary>Manifest versions, pins and parked steps.</summary>
internal sealed partial class SqlFlowRunStore : IFlowManifestPinStore
{
    /// <summary>What a dispatch-ledger row that was written for a park has for a job id, so that it does not read as unsent.</summary>
    private const string ParkedLedgerMarker = "(parked)";

    /// <summary>Flow ids per statement, below SQL Server's limit of 2,100 parameters.</summary>
    private const int FlowIdsPerStatement = 2000;

    /// <summary>A hash as <c>CHAR(64)</c>: sent as <c>NVARCHAR</c>, it would keep the index from being used.</summary>
    private static DbString Hash(string value) => new() { Value = value, IsAnsi = true, IsFixedLength = true, Length = 64 };

    private static CommandDefinition Command(string sql, object parameters, CancellationToken cancellationToken)
        => new(sql, parameters, cancellationToken: cancellationToken);

    /// <inheritdoc/>
    public async Task SaveVersionAsync(FlowManifestVersion version, CancellationToken cancellationToken = default)
    {
        await using var conn = new SqlConnection(_connectionString);
        try
        {
            await conn.ExecuteAsync(Command(
                """
                INSERT INTO FlowManifestVersions (FlowId, ManifestHash, FlowVersion, FormatVersion, SnapshotJson, CreatedAt)
                SELECT @FlowId, @ManifestHash, @FlowVersion, @FormatVersion, @SnapshotJson, SYSDATETIMEOFFSET()
                WHERE NOT EXISTS (SELECT 1 FROM FlowManifestVersions WHERE FlowId = @FlowId AND ManifestHash = @ManifestHash)
                """,
                new { version.FlowId, ManifestHash = Hash(version.ManifestHash), version.FlowVersion, version.FormatVersion, version.SnapshotJson },
                cancellationToken)).ConfigureAwait(false);
        }
        catch (SqlException ex) when (SqlUniqueViolation.Matches(ex))
        {
            // Another replica saved the same version at this moment.
        }
    }

    /// <inheritdoc/>
    public async Task<FlowManifestVersion?> GetVersionAsync(Guid flowId, string manifestHash, CancellationToken cancellationToken = default)
    {
        await using var conn = new SqlConnection(_connectionString);
        return await conn.QuerySingleOrDefaultAsync<FlowManifestVersion>(Command(
            """
            SELECT FlowId, ManifestHash, FlowVersion, FormatVersion, SnapshotJson, CreatedAt
            FROM FlowManifestVersions WHERE FlowId = @FlowId AND ManifestHash = @ManifestHash
            """,
            new { FlowId = flowId, ManifestHash = Hash(manifestHash) }, cancellationToken)).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<FlowVersionUsage>> GetVersionUsageAsync(Guid flowId, CancellationToken cancellationToken = default)
    {
        await using var conn = new SqlConnection(_connectionString);
        var rows = await conn.QueryAsync<FlowVersionUsage>(Command(
            """
            SELECT v.ManifestHash, v.FlowVersion, v.CreatedAt, ISNULL(r.ActiveRuns, 0) AS ActiveRuns
            FROM FlowManifestVersions AS v
            LEFT JOIN (
                SELECT ManifestHash, COUNT(*) AS ActiveRuns FROM FlowRuns
                WHERE FlowId = @FlowId AND Status = 'Running' AND ManifestHash IS NOT NULL
                GROUP BY ManifestHash) AS r ON r.ManifestHash = v.ManifestHash
            WHERE v.FlowId = @FlowId
            ORDER BY v.CreatedAt DESC, v.ManifestHash
            """,
            new { FlowId = flowId }, cancellationToken)).ConfigureAwait(false);
        return rows.AsList();
    }

    /// <inheritdoc/>
    public async Task<PinnedRunStartResult> StartPinnedRunAsync(PinnedRunStart run, CancellationToken cancellationToken = default)
    {
        await using var conn = new SqlConnection(_connectionString);
        try
        {
            await InsertRunAsync(
                conn, run.FlowId, run.FlowName, run.RunId, run.TriggerKey, run.TriggerDataJson, run.JobId, run.SourceRunId, run.ManifestHash, run.FlowVersion, cancellationToken).ConfigureAwait(false);
            return PinnedRunStartResult.Started;
        }
        catch (SqlException ex) when (SqlUniqueViolation.Matches(ex))
        {
            var (flowId, hash) = await conn.QuerySingleAsync<(Guid, string?)>(Command(
                "SELECT FlowId, ManifestHash FROM FlowRuns WHERE Id = @RunId", new { run.RunId }, cancellationToken)).ConfigureAwait(false);
            return flowId == run.FlowId && string.Equals(hash, run.ManifestHash, StringComparison.Ordinal)
                ? PinnedRunStartResult.AlreadyStarted
                : PinnedRunStartResult.RunIdInUse;
        }
    }

    /// <inheritdoc/>
    /// <remarks>Two seeks on primary keys, one of them in a table that is normally empty.</remarks>
    public async ValueTask<RunPin> GetRunPinAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        await using var conn = new SqlConnection(_connectionString);
        return await conn.QuerySingleOrDefaultAsync<RunPin>(Command(
            """
            SELECT CAST(1 AS BIT) AS RunExists, ManifestHash, FlowVersion,
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM FlowStepParks WHERE RunId = @RunId) THEN 1 ELSE 0 END AS BIT) AS HasParks
            FROM FlowRuns WHERE Id = @RunId
            """,
            new { RunId = runId }, cancellationToken)).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task<UnpinRunResult> TryUnpinRunAsync(Guid runId, string expectedHash, CancellationToken cancellationToken = default)
        => SqlDeadlockRetry.RunAsync(async () =>
        {
            await using var conn = new SqlConnection(_connectionString);
            return (UnpinRunResult)await conn.ExecuteScalarAsync<int>(Command(
                TryUnpinRunSql, new { RunId = runId, ExpectedHash = Hash(expectedHash) }, cancellationToken)).ConfigureAwait(false);
        });

    private const string TryUnpinRunSql = $"""
            {SqlDeadlockRetry.PriorityLow}
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;

            {ExclusiveRunLockSql}
            DECLARE @Hash CHAR(64) = (SELECT ManifestHash FROM FlowRuns WHERE Id = @RunId);
            DECLARE @Result INT = CASE
                WHEN @RunStatus IS NULL THEN 4
                WHEN @RunStatus <> 'Running' THEN 3
                WHEN @Hash IS NULL THEN 1
                WHEN @Hash <> @ExpectedHash THEN 2
                ELSE 0 END;

            IF @Result = 0
                UPDATE FlowRuns SET ManifestHash = NULL WHERE Id = @RunId;
            IF @Result IN (0, 1)
                UPDATE FlowStepParks SET NextAttemptAt = SYSDATETIMEOFFSET() WHERE RunId = @RunId;

            COMMIT TRANSACTION;
            SELECT @Result;
            """;

    /// <inheritdoc/>
    public async Task<PinnedRunCounts> CountPinnedRunsAsync(IReadOnlyCollection<Guid> registeredFlowIds, CancellationToken cancellationToken = default)
    {
        await using var conn = new SqlConnection(_connectionString);
        var rows = (await conn.QueryAsync<(Guid FlowId, int Runs)>(Command(
            "SELECT FlowId, COUNT(*) FROM FlowRuns WHERE Status = 'Running' AND ManifestHash IS NOT NULL GROUP BY FlowId",
            new { }, cancellationToken)).ConfigureAwait(false)).AsList();
        var registered = registeredFlowIds.ToHashSet();
        return new PinnedRunCounts
        {
            OfRegisteredFlows = rows.Where(row => registered.Contains(row.FlowId)).Sum(row => row.Runs),
            OfOtherFlows = rows.Where(row => !registered.Contains(row.FlowId)).Sum(row => row.Runs)
        };
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One round trip and one transaction. The run is locked shared, as for a skip, so that completing it and retrying its steps wait.
    /// Claiming takes no lock on the run, therefore the claim and the lease are read with key-range locks: a worker that is claiming the
    /// step either has it before this statement looks, or waits until the park is there. The claim comes before the lease and the step, the order in which the other
    /// statements lock them.
    /// </remarks>
    public Task<ParkStepResult> ParkStepAsync(StepPark park, CancellationToken cancellationToken = default)
    {
        var parameters = new
        {
            park.RunId,
            park.FlowId,
            park.StepKey,
            park.StepType,
            park.InputsJson,
            park.PrincipalId,
            park.ParkId,
            Reason = (byte)park.Reason,
            park.Detail,
            FirstDelayMs = LeaseMilliseconds(park.FirstDelay),
            Marker = ParkedLedgerMarker
        };
        return SqlDeadlockRetry.RunAsync(async () =>
        {
            await using var conn = new SqlConnection(_connectionString);
            return (ParkStepResult)await conn.ExecuteScalarAsync<int>(Command(ParkStepSql, parameters, cancellationToken)).ConfigureAwait(false);
        });
    }

    private const string ParkStepSql = $"""
            {SqlDeadlockRetry.PriorityLow}
            SET XACT_ABORT ON;
            DECLARE @Result INT, @Held BIT = 0, @StepStatus NVARCHAR(50), @CurrentParkId UNIQUEIDENTIFIER, @Now DATETIMEOFFSET;
            BEGIN TRANSACTION;

            {SkipRunLockSql}
            IF ISNULL(@RunStatus, '') <> 'Running'
                SET @Result = 0;
            ELSE
            BEGIN
                SELECT @Held = 1 FROM FlowStepClaims WITH (UPDLOCK, HOLDLOCK) WHERE RunId = @RunId AND StepKey = @StepKey;
                SELECT @Held = CASE WHEN ExpiresAt < SYSDATETIMEOFFSET() THEN 0 ELSE @Held END
                FROM FlowStepLeases WITH (UPDLOCK, HOLDLOCK) WHERE RunId = @RunId AND StepKey = @StepKey;
                SELECT @StepStatus = Status FROM FlowSteps WHERE RunId = @RunId AND StepKey = @StepKey;
                SELECT @CurrentParkId = ParkId FROM FlowStepParks WITH (UPDLOCK, HOLDLOCK) WHERE RunId = @RunId AND StepKey = @StepKey;
                SET @Now = SYSDATETIMEOFFSET();

                SET @Result = CASE
                    WHEN @StepStatus NOT IN ('Running', 'Pending') THEN 1
                    WHEN @Held = 1 THEN 2
                    WHEN @ParkId IS NOT NULL AND (@CurrentParkId IS NULL OR @CurrentParkId <> @ParkId) THEN 3
                    WHEN EXISTS (
                        SELECT 1 FROM FlowRunControls
                        WHERE RunId = @RunId AND (CancelRequested = 1 OR TimedOutAtUtc IS NOT NULL OR TimeoutAtUtc <= @Now)) THEN 4
                    END;
            END

            IF @Result IS NULL
            BEGIN
                IF @CurrentParkId IS NOT NULL
                BEGIN
                    UPDATE FlowStepParks SET Reason = @Reason, Detail = @Detail
                    WHERE RunId = @RunId AND StepKey = @StepKey AND (Reason <> @Reason OR ISNULL(Detail, '') <> ISNULL(@Detail, ''));
                    SET @Result = 5;
                END
                ELSE
                BEGIN
                    INSERT INTO FlowStepParks (RunId, StepKey, ParkId, FlowId, StepType, InputsJson, PrincipalId, Reason, Detail, FirstParkedAt, NextAttemptAt)
                    VALUES (@RunId, @StepKey, NEWID(), @FlowId, @StepType, @InputsJson, @PrincipalId, @Reason, @Detail, @Now, DATEADD(MILLISECOND, @FirstDelayMs, @Now));

                    INSERT INTO FlowStepDispatches (RunId, StepKey, DispatchedAt, DispatchJobId)
                    SELECT @RunId, @StepKey, @Now, @Marker
                    WHERE NOT EXISTS (SELECT 1 FROM FlowStepDispatches WITH (UPDLOCK, HOLDLOCK) WHERE RunId = @RunId AND StepKey = @StepKey);
                    SET @Result = 6;
                END
            END

            COMMIT TRANSACTION;
            SELECT @Result;
            """;

    /// <inheritdoc/>
    /// <remarks>
    /// Served by <c>IX_FlowStepParks_NextAttemptAt</c>: the cost follows the number of parks that are due. <c>READPAST</c> makes a sweep on another
    /// replica skip the rows this one holds. It locks parks before it reads runs, an unpin the other way round, so it volunteers as the
    /// victim of a deadlock and starts over.
    /// </remarks>
    public async Task<IReadOnlyList<DuePark>> LeaseDueParksAsync(IReadOnlyCollection<Guid> registeredFlowIds, ParkSchedule schedule, int maxCount, CancellationToken cancellationToken = default)
    {
        await SqlDeadlockRetry.RunAsync(async () =>
        {
            await using var conn = new SqlConnection(_connectionString);
            return await conn.ExecuteAsync(Command(DeleteFinishedParksSql, new { }, cancellationToken)).ConfigureAwait(false);
        }).ConfigureAwait(false);

        var due = new List<DuePark>();
        foreach (var flowIds in registeredFlowIds.Chunk(FlowIdsPerStatement))
        {
            if (due.Count >= maxCount)
            {
                break;
            }

            var parameters = new
            {
                MaxCount = maxCount - due.Count,
                FlowIds = flowIds,
                MinDelayMs = LeaseMilliseconds(schedule.MinDelay),
                MaxDelayMs = LeaseMilliseconds(schedule.MaxDelay),
                ReportAfterMs = LeaseMilliseconds(schedule.ReportAfter)
            };
            var rows = await SqlDeadlockRetry.RunAsync(async () =>
            {
                await using var conn = new SqlConnection(_connectionString);
                return (await conn.QueryAsync<DueParkRow>(Command(LeaseDueParksSql, parameters, cancellationToken)).ConfigureAwait(false)).AsList();
            }).ConfigureAwait(false);
            due.AddRange(rows.Select(row => row.ToPark()));
        }

        return due;
    }

    private const string DeleteFinishedParksSql = $"""
            {SqlDeadlockRetry.PriorityLow}
            SET XACT_ABORT ON;
            DECLARE @Gone TABLE (RunId UNIQUEIDENTIFIER NOT NULL, StepKey NVARCHAR(256) NOT NULL, IsRunOver BIT NOT NULL);
            BEGIN TRANSACTION;

            DELETE p
            OUTPUT deleted.RunId, deleted.StepKey, CASE WHEN r.Status = 'Running' THEN 0 ELSE 1 END INTO @Gone
            FROM FlowStepParks AS p WITH (ROWLOCK, READPAST)
            LEFT JOIN FlowRuns AS r ON r.Id = p.RunId
            LEFT JOIN FlowSteps AS s ON s.RunId = p.RunId AND s.StepKey = p.StepKey
            WHERE p.NextAttemptAt <= SYSDATETIMEOFFSET()
              AND (r.Id IS NULL OR r.Status <> 'Running' OR s.Status NOT IN ('Running', 'Pending'));

            IF EXISTS (SELECT 1 FROM @Gone WHERE IsRunOver = 1)
                DELETE d
                FROM FlowStepDispatches AS d
                INNER JOIN @Gone AS g ON g.RunId = d.RunId AND g.StepKey = d.StepKey AND g.IsRunOver = 1
                WHERE NOT EXISTS (SELECT 1 FROM FlowSteps AS s WHERE s.RunId = d.RunId AND s.StepKey = d.StepKey)
                  AND EXISTS (SELECT 1 FROM FlowSteps AS s WHERE s.RunId = d.RunId);

            COMMIT TRANSACTION;
            """;

    private const string LeaseDueParksSql = $"""
            {SqlDeadlockRetry.PriorityLow}
            DECLARE @Now DATETIMEOFFSET = SYSDATETIMEOFFSET();
            UPDATE TOP (@MaxCount) p
            SET NextAttemptAt = DATEADD(
                    MILLISECOND,
                    CASE WHEN a.AgeMs / 4 < @MinDelayMs THEN @MinDelayMs WHEN a.AgeMs / 4 > @MaxDelayMs THEN @MaxDelayMs ELSE a.AgeMs / 4 END,
                    @Now),
                ReportedAt = CASE WHEN p.ReportedAt IS NULL AND a.AgeMs >= @ReportAfterMs THEN @Now ELSE p.ReportedAt END
            OUTPUT inserted.ParkId, inserted.RunId, inserted.FlowId, inserted.StepKey, inserted.StepType, inserted.InputsJson, inserted.PrincipalId, inserted.Reason, inserted.Detail,
                   a.AgeMs AS ParkedForMs,
                   CAST(CASE WHEN deleted.ReportedAt IS NULL AND inserted.ReportedAt IS NOT NULL THEN 1 ELSE 0 END AS BIT) AS ReportNow
            FROM FlowStepParks AS p WITH (ROWLOCK, READPAST)
            CROSS APPLY (SELECT DATEDIFF_BIG(MILLISECOND, p.FirstParkedAt, @Now) AS AgeMs) AS a
            WHERE p.NextAttemptAt <= @Now
              AND p.FlowId IN @FlowIds
              AND EXISTS (SELECT 1 FROM FlowRuns AS r WHERE r.Id = p.RunId AND r.Status = 'Running')
              AND NOT EXISTS (
                  SELECT 1 FROM FlowStepClaims AS c
                  LEFT JOIN FlowStepLeases AS l ON l.RunId = c.RunId AND l.StepKey = c.StepKey
                  WHERE c.RunId = p.RunId AND c.StepKey = p.StepKey AND (l.ExpiresAt IS NULL OR l.ExpiresAt >= @Now));
            """;

    /// <inheritdoc/>
    public async Task<Guid?> GetParkIdAsync(Guid runId, string stepKey, CancellationToken cancellationToken = default)
    {
        await using var conn = new SqlConnection(_connectionString);
        return await conn.ExecuteScalarAsync<Guid?>(Command(
            "SELECT ParkId FROM FlowStepParks WHERE RunId = @RunId AND StepKey = @StepKey",
            new { RunId = runId, StepKey = stepKey }, cancellationToken)).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The transaction of <see cref="TryAcquireStepLeaseAsync"/>, or of <see cref="TryClaimStepAsync"/>, which then looks at the park and is rolled back when it
    /// is not this one. The claim comes first, as in <see cref="ParkStepAsync"/>.
    /// </remarks>
    public async Task<ParkedStepClaim> TryClaimParkedStepAsync(
        Guid runId, string stepKey, Guid parkId, string ownerId, TimeSpan? leaseDuration, CancellationToken cancellationToken = default)
    {
        if (leaseDuration is { } duration)
        {
            var lease = await SqlDeadlockRetry.RunAsync(() => AcquireStepLeaseAsync(runId, stepKey, ownerId, duration, parkId)).ConfigureAwait(false);
            return new ParkedStepClaim { Claimed = lease is not null, Lease = lease };
        }

        var claimed = await SqlDeadlockRetry.RunAsync(async () =>
        {
            await using var conn = new SqlConnection(_connectionString);
            return await conn.ExecuteScalarAsync<int>(Command(
                $"""
                SET XACT_ABORT ON;
                DECLARE @Claimed INT;
                BEGIN TRANSACTION;

                INSERT INTO FlowStepClaims (RunId, StepKey, ClaimedAt)
                SELECT @RunId, @StepKey, SYSDATETIMEOFFSET()
                WHERE NOT EXISTS (
                    SELECT 1 FROM FlowStepClaims WITH (UPDLOCK, HOLDLOCK)
                    WHERE RunId = @RunId AND StepKey = @StepKey);
                SET @Claimed = @@ROWCOUNT;

                IF @Claimed = 1 AND NOT {IsParkedAsSql}
                    SET @Claimed = 0;
                IF @Claimed = 1 COMMIT TRANSACTION ELSE ROLLBACK TRANSACTION;
                SELECT @Claimed;
                """,
                new { RunId = runId, StepKey = stepKey, ParkId = parkId }, cancellationToken)).ConfigureAwait(false);
        }).ConfigureAwait(false);
        return new ParkedStepClaim { Claimed = claimed > 0 };
    }

    /// <summary>Whether the step's park is <c>@ParkId</c>; the row stays locked, so that it cannot go before the claim is there.</summary>
    private const string IsParkedAsSql =
        "EXISTS (SELECT 1 FROM FlowStepParks WITH (UPDLOCK, HOLDLOCK) WHERE RunId = @RunId AND StepKey = @StepKey AND ParkId = @ParkId)";

    /// <inheritdoc/>
    public Task WakeParksAsync(Guid runId, CancellationToken cancellationToken = default)
        => SqlDeadlockRetry.RunAsync(async () =>
        {
            await using var conn = new SqlConnection(_connectionString);
            return await conn.ExecuteAsync(Command(
                """
                UPDATE FlowStepParks SET NextAttemptAt = SYSDATETIMEOFFSET(), WokenAt = SYSDATETIMEOFFSET()
                WHERE RunId = @RunId AND WokenAt IS NULL
                """,
                new { RunId = runId }, cancellationToken)).ConfigureAwait(false);
        });

    /// <inheritdoc/>
    /// <remarks>The lease is locked before the park, so that no other worker takes it over in between.</remarks>
    public Task ClearParkAsync(Guid runId, string stepKey, StepLease? lease, CancellationToken cancellationToken = default)
        => SqlDeadlockRetry.RunAsync(async () =>
        {
            await using var conn = new SqlConnection(_connectionString);
            return await conn.ExecuteAsync(Command(
                """
                SET XACT_ABORT ON;
                BEGIN TRANSACTION;
                IF @Fence IS NULL OR EXISTS (
                    SELECT 1 FROM FlowStepLeases WITH (UPDLOCK, HOLDLOCK)
                    WHERE RunId = @RunId AND StepKey = @StepKey AND Fence = @Fence AND ExpiresAt IS NOT NULL)
                    DELETE FROM FlowStepParks WHERE RunId = @RunId AND StepKey = @StepKey;
                COMMIT TRANSACTION;
                """,
                new { RunId = runId, StepKey = stepKey, Fence = lease?.Fence }, cancellationToken)).ConfigureAwait(false);
        });

    /// <inheritdoc/>
    public async Task<BlockedRunPage> GetBlockedRunsAsync(bool includeUnreported, int take, Guid? runId = null, CancellationToken cancellationToken = default)
    {
        var ofRun = runId is null ? string.Empty : "AND p.RunId = @RunId";
        await using var conn = new SqlConnection(_connectionString);
        await using var results = await conn.QueryMultipleAsync(Command(
            $"""
            SELECT COUNT(*) FROM FlowStepParks AS p
            INNER JOIN FlowRuns AS r ON r.Id = p.RunId AND r.Status = 'Running'
            WHERE (@All = 1 OR p.ReportedAt IS NOT NULL) {ofRun};

            SELECT TOP (@Take) p.RunId, p.FlowId, p.StepKey, p.Reason, p.Detail, p.FirstParkedAt,
                   CAST(CASE WHEN p.ReportedAt IS NULL THEN 0 ELSE 1 END AS BIT) AS IsReported
            FROM FlowStepParks AS p
            INNER JOIN FlowRuns AS r ON r.Id = p.RunId AND r.Status = 'Running'
            WHERE (@All = 1 OR p.ReportedAt IS NOT NULL) {ofRun}
            ORDER BY p.FirstParkedAt, p.RunId, p.StepKey;
            """,
            new { All = includeUnreported, Take = take, RunId = runId }, cancellationToken)).ConfigureAwait(false);
        var total = await results.ReadSingleAsync<int>().ConfigureAwait(false);
        return new BlockedRunPage { TotalCount = total, Items = (await results.ReadAsync<BlockedStep>().ConfigureAwait(false)).AsList() };
    }

    /// <summary>A row of <see cref="LeaseDueParksSql"/>.</summary>
    private sealed record DueParkRow(
        Guid ParkId, Guid RunId, Guid FlowId, string StepKey, string StepType, string? InputsJson, string? PrincipalId, byte Reason, string? Detail, long ParkedForMs, bool ReportNow)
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
            ParkedFor = TimeSpan.FromMilliseconds(ParkedForMs),
            ReportNow = ReportNow
        };
    }
}
