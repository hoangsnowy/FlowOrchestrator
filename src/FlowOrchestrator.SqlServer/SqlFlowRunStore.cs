using Dapper;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.Storage.Internal;
using Microsoft.Data.SqlClient;

namespace FlowOrchestrator.SqlServer;

/// <summary>
/// Dapper-based SQL Server implementation of all run storage interfaces.
/// A single class implements <see cref="IFlowRunStore"/>, <see cref="IFlowRunRuntimeStore"/>,
/// <see cref="IFlowRunControlStore"/>, and <see cref="IFlowRetentionStore"/> to share the connection string
/// and avoid multiple registrations.
/// Step claim deduplication uses a <c>MERGE WITH (HOLDLOCK, UPDLOCK)</c> insert-if-absent, so concurrent
/// claimers of one step get exactly one <see langword="true"/> and never a duplicate-key error.
/// </summary>
internal sealed partial class SqlFlowRunStore :
    IFlowRunStore,
    IFlowRunRuntimeStore,
    IFlowRunControlStore,
    IFlowRetentionStore
{
    private readonly string _connectionString;

    /// <summary>The built-in token index, when <c>UseRunSearchIndex()</c> is on; its writes are folded into this store's batches.</summary>
    private readonly SqlServerRunSearchTokenIndex? _tokenIndex;

    /// <summary>A host-registered <see cref="IRunSearchIndex"/> (not the built-in one), fed after durable writes and asked for deep searches.</summary>
    private readonly IRunSearchIndex? _externalIndex;

    private readonly SqlRunSearchSchemaCache _searchSchema;

    /// <summary>Creates the store with the default run search (no token index).</summary>
    /// <param name="connectionString">The FlowOrchestrator database.</param>
    public SqlFlowRunStore(string connectionString)
        : this(connectionString, searchIndex: null)
    {
    }

    /// <summary>Creates the store with an optional run-search index.</summary>
    /// <param name="connectionString">The FlowOrchestrator database.</param>
    /// <param name="searchIndex">
    /// <see cref="SqlServerRunSearchTokenIndex"/> to maintain and query the built-in token table, any other
    /// <see cref="IRunSearchIndex"/> to feed and query an external index, or <see langword="null"/>.
    /// </param>
    public SqlFlowRunStore(string connectionString, IRunSearchIndex? searchIndex)
    {
        _connectionString = connectionString;
        _tokenIndex = searchIndex as SqlServerRunSearchTokenIndex;
        _externalIndex = _tokenIndex is null ? searchIndex : null;
        _searchSchema = new SqlRunSearchSchemaCache(connectionString, tokensEnabled: _tokenIndex is not null);
    }

    public async Task<FlowRunRecord> StartRunAsync(Guid flowId, string flowName, Guid runId, string triggerKey, string? triggerData, string? jobId, Guid? sourceRunId = null)
    {
        await using var conn = new SqlConnection(_connectionString);
        return await InsertRunAsync(conn, flowId, flowName, runId, triggerKey, triggerData, jobId, sourceRunId, manifestHash: null, flowVersion: null, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Inserts a run, pinned to a version or not, and makes it searchable.</summary>
    private async Task<FlowRunRecord> InsertRunAsync(
        SqlConnection conn, Guid flowId, string flowName, Guid runId, string triggerKey, string? triggerData, string? jobId, Guid? sourceRunId,
        string? manifestHash, string? flowVersion, CancellationToken cancellationToken)
    {
        var tokens = _tokenIndex?.TokenizeRun(triggerData);
        var parameters = new
        {
            SearchRunId = runId,
            FlowId = flowId,
            FlowName = flowName,
            TriggerKey = triggerKey,
            TriggerDataJson = triggerData,
            BackgroundJobId = jobId,
            SourceRunId = sourceRunId,
            ManifestHash = manifestHash is null ? new DbString { IsAnsi = true, IsFixedLength = true, Length = 64 } : Hash(manifestHash),
            FlowVersion = flowVersion,
            SearchTokens = tokens
        };

        // Same round trip; the token insert is its own best-effort statement after the run row. XACT_ABORT, so that it does not run for an
        // id that is another run's.
        await conn.ExecuteAsync(new CommandDefinition(tokens is null ? InsertRunSql : InsertRunSql + SqlServerRunSearchTokenIndex.InsertTokensSql, parameters, cancellationToken: cancellationToken)).ConfigureAwait(false);

        var run = (await GetRunCoreAsync(conn, runId))!;
        if (_externalIndex is { } index)
        {
            var document = new RunSearchDocument(run.Id, run.StartedAt, run.FlowName, run.TriggerKey, run.BackgroundJobId, run.TriggerDataJson);
            await IndexBestEffortAsync(() => index.IndexRunAsync(document, CancellationToken.None)).ConfigureAwait(false);
        }

        return run;
    }

    private const string InsertRunSql = """
            SET XACT_ABORT ON;
            DECLARE @SearchStartedAt DATETIMEOFFSET = SYSDATETIMEOFFSET();
            INSERT INTO FlowRuns (Id, FlowId, FlowName, Status, TriggerKey, TriggerDataJson, BackgroundJobId, StartedAt, SourceRunId, ManifestHash, FlowVersion)
            VALUES (@SearchRunId, @FlowId, @FlowName, 'Running', @TriggerKey, @TriggerDataJson, @BackgroundJobId, @SearchStartedAt, @SourceRunId, @ManifestHash, @FlowVersion);

            """;

    /// <summary>Awaits a write to an external search index and swallows its failure: an index must never fail the durable write it follows.</summary>
    private static async ValueTask IndexBestEffortAsync(Func<ValueTask> write)
    {
        try
        {
            await write().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Best effort by contract (IRunSearchIndex remarks): the index may lag, the run state may not.
        }
    }

    public async Task<IReadOnlyList<FlowRunRecord>> GetDerivedRunsAsync(Guid sourceRunId)
    {
        await using var conn = new SqlConnection(_connectionString);
        var rows = await conn.QueryAsync<FlowRunRecord>("""
            SELECT Id, FlowId, FlowName, Status, TriggerKey, TriggerDataJson, BackgroundJobId, StartedAt, CompletedAt, SourceRunId
            FROM FlowRuns
            WHERE SourceRunId = @SourceRunId
            ORDER BY StartedAt DESC
            """, new { SourceRunId = sourceRunId });
        return rows.AsList();
    }

    public Task RecordStepStartAsync(Guid runId, string stepKey, string stepType, string? inputJson, string? jobId)
        => RecordStepStartAsync(runId, stepKey, stepType, inputJson, jobId, serverId: null);

    /// <inheritdoc/>
    public async Task RecordStepStartAsync(Guid runId, string stepKey, string stepType, string? inputJson, string? jobId, string? serverId)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.ExecuteAsync(
            "BEGIN TRANSACTION;" + RecordStepStartStatements + "COMMIT TRANSACTION;",
            new { RunId = runId, StepKey = stepKey, StepType = stepType, InputJson = inputJson, JobId = jobId, ServerId = serverId });
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One transaction and one round trip: the lease row is locked first, as in <see cref="TryRecordLeasedStepCompleteAsync"/> and by a takeover, so
    /// the three serialise. O(1): two keyed reads more than <see cref="RecordStepStartAsync(Guid, string, string, string?, string?, string?)"/>.
    /// </remarks>
    public Task<bool> TryRecordLeasedStepStartAsync(StepLease lease, string stepType, string? inputJson, string? jobId, string? serverId)
        => SqlDeadlockRetry.RunAsync(async () =>
        {
            await using var conn = new SqlConnection(_connectionString);
            return await conn.ExecuteScalarAsync<int>(
                RecordLeasedStepStartSql,
                new { lease.RunId, lease.StepKey, lease.Fence, StepType = stepType, InputJson = inputJson, JobId = jobId, ServerId = serverId }).ConfigureAwait(false) > 0;
        });

    private const string RecordLeasedStepStartSql = """
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;

            DECLARE @Won INT = 0;
            SELECT @Won = 1
            FROM FlowStepLeases WITH (UPDLOCK, HOLDLOCK)
            WHERE RunId = @RunId AND StepKey = @StepKey AND Fence = @Fence
              AND EXISTS (SELECT 1 FROM FlowStepClaims WHERE RunId = @RunId AND StepKey = @StepKey);

            -- The row stays locked until the start is written, so that nobody ends the step in between (a loop is ended without its lease).
            DECLARE @Status NVARCHAR(50);
            IF @Won > 0
                SELECT @Status = Status FROM FlowSteps WITH (UPDLOCK) WHERE RunId = @RunId AND StepKey = @StepKey;
            IF @Status NOT IN ('Running', 'Pending')
                SET @Won = 0;

            IF @Won > 0
            BEGIN
            """ + RecordStepStartStatements + """
            END

            COMMIT TRANSACTION;
            SELECT @Won;
            """;

    private const string RecordStepStartStatements = """


            DECLARE @AttemptNo INT;
            SELECT @AttemptNo = ISNULL(MAX(AttemptNo), 0) + 1
            FROM FlowStepAttempts WITH (UPDLOCK, HOLDLOCK)
            WHERE RunId = @RunId AND StepKey = @StepKey;

            INSERT INTO FlowStepAttempts (RunId, StepKey, AttemptNo, StepType, Status, InputJson, JobId, StartedAt, ServerId)
            VALUES (@RunId, @StepKey, @AttemptNo, @StepType, 'Running', @InputJson, @JobId, SYSDATETIMEOFFSET(), @ServerId);

            MERGE FlowSteps WITH (HOLDLOCK, UPDLOCK) AS target
            USING (SELECT @RunId AS RunId, @StepKey AS StepKey) AS source
            ON target.RunId = source.RunId AND target.StepKey = source.StepKey
            WHEN MATCHED THEN
                UPDATE SET
                    StepType = @StepType,
                    InputJson = @InputJson,
                    OutputJson = NULL,
                    ErrorMessage = NULL,
                    JobId = @JobId,
                    Status = 'Running',
                    StartedAt = SYSDATETIMEOFFSET(),
                    CompletedAt = NULL
            WHEN NOT MATCHED THEN
                INSERT (RunId, StepKey, StepType, Status, InputJson, JobId, StartedAt)
                VALUES (@RunId, @StepKey, @StepType, 'Running', @InputJson, @JobId, SYSDATETIMEOFFSET());

            """;

    /// <inheritdoc/>
    /// <remarks>
    /// Repeated when SQL Server breaks it off as a deadlock victim, as every call that records the end of a step: the handler has done its work, and an end that is
    /// not recorded has it run again or, without leases, leaves the step Running.
    /// </remarks>
    public async Task RecordStepCompleteAsync(Guid runId, string stepKey, string status, string? outputJson, string? errorMessage)
    {
        // Token index (opt-in): O(size of this step's key, error and output) to tokenize, plus one
        // statement in the same round trip AFTER the commit — never inside the step's transaction, so a
        // duplicate-key wait between concurrent steps of one run cannot hold the step's row locks. Off:
        // one null check.
        var tokens = _tokenIndex?.TokenizeStep(stepKey, errorMessage, outputJson);
        var sql = tokens is null ? RecordStepCompleteSql : RecordStepCompleteSql + SqlServerRunSearchTokenIndex.InsertTokensOfRunSql;
        var parameters = new { RunId = runId, StepKey = stepKey, Status = status, OutputJson = outputJson, ErrorMessage = errorMessage, SearchTokens = tokens };
        await SqlDeadlockRetry.RunAsync(async () =>
        {
            await using var conn = new SqlConnection(_connectionString);
            return await conn.ExecuteAsync(sql, parameters).ConfigureAwait(false);
        }).ConfigureAwait(false);

        if (_externalIndex is { } index)
        {
            var document = new StepSearchDocument(runId, stepKey, status, errorMessage, outputJson);
            await IndexBestEffortAsync(() => index.IndexStepAsync(document, CancellationToken.None)).ConfigureAwait(false);
        }
    }

    private const string RecordStepCompleteSql = """
            BEGIN TRANSACTION;

            UPDATE FlowSteps
            SET Status = @Status, OutputJson = @OutputJson, ErrorMessage = @ErrorMessage, CompletedAt = SYSDATETIMEOFFSET()
            WHERE RunId = @RunId AND StepKey = @StepKey

            UPDATE attempts
            SET Status = @Status, OutputJson = @OutputJson, ErrorMessage = @ErrorMessage, CompletedAt = SYSDATETIMEOFFSET()
            FROM FlowStepAttempts AS attempts
            INNER JOIN (
                SELECT TOP (1) RunId, StepKey, AttemptNo
                FROM FlowStepAttempts
                WHERE RunId = @RunId AND StepKey = @StepKey
                ORDER BY AttemptNo DESC
            ) AS latest
                ON latest.RunId = attempts.RunId
               AND latest.StepKey = attempts.StepKey
               AND latest.AttemptNo = attempts.AttemptNo

            COMMIT TRANSACTION;
            """;

    /// <inheritdoc/>
    /// <remarks>
    /// One round trip, one transaction. The UPDATE's predicate is the compare-and-swap: a second caller blocks on the first one's row lock and then re-reads a row that
    /// is no longer Running. Repeated when SQL Server breaks it off: a retry of the step and a late start of it lock the step and its lease in opposite orders, and a call that waits
    /// between the two can be the one to go. The token write, when on, runs after the commit and only for the winner.
    /// </remarks>
    public async Task<bool> TryCompleteRunningStepAsync(Guid runId, string stepKey, string status, string? outputJson, string? errorMessage)
    {
        var tokens = _tokenIndex?.TokenizeStep(stepKey, errorMessage, outputJson);
        var sql = tokens is null ? TryCompleteRunningStepSql + "SELECT @Won;" : TryCompleteRunningStepSql + """
                IF @Won > 0
                BEGIN
                """ + SqlServerRunSearchTokenIndex.InsertTokensOfRunSql + """

                END

                SELECT @Won;
                """;
        var parameters = new { RunId = runId, StepKey = stepKey, Status = status, OutputJson = outputJson, ErrorMessage = errorMessage, SearchTokens = tokens };
        var won = await SqlDeadlockRetry.RunAsync(async () =>
        {
            await using var conn = new SqlConnection(_connectionString);
            return await conn.ExecuteScalarAsync<int>(sql, parameters).ConfigureAwait(false);
        }).ConfigureAwait(false);

        if (won > 0 && _externalIndex is { } index)
        {
            var document = new StepSearchDocument(runId, stepKey, status, errorMessage, outputJson);
            await IndexBestEffortAsync(() => index.IndexStepAsync(document, CancellationToken.None)).ConfigureAwait(false);
        }

        return won > 0;
    }

    private const string TryCompleteRunningStepSql = """
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;

            UPDATE FlowSteps
            SET Status = @Status, OutputJson = @OutputJson, ErrorMessage = @ErrorMessage, CompletedAt = SYSDATETIMEOFFSET()
            WHERE RunId = @RunId AND StepKey = @StepKey AND Status = 'Running';

            DECLARE @Won INT = @@ROWCOUNT;

            IF @Won > 0
                UPDATE attempts
                SET Status = @Status, OutputJson = @OutputJson, ErrorMessage = @ErrorMessage, CompletedAt = SYSDATETIMEOFFSET()
                FROM FlowStepAttempts AS attempts
                INNER JOIN (
                    SELECT TOP (1) RunId, StepKey, AttemptNo
                    FROM FlowStepAttempts
                    WHERE RunId = @RunId AND StepKey = @StepKey
                    ORDER BY AttemptNo DESC
                ) AS latest
                    ON latest.RunId = attempts.RunId
                   AND latest.StepKey = attempts.StepKey
                   AND latest.AttemptNo = attempts.AttemptNo;

            COMMIT TRANSACTION;

            """;

    public async Task CompleteRunAsync(Guid runId, string status)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.ExecuteAsync(
            "UPDATE FlowRuns SET Status = @Status, CompletedAt = SYSDATETIMEOFFSET() WHERE Id = @Id",
            new { Id = runId, Status = status });
    }

    /// <inheritdoc/>
    public async Task<bool> CompleteRunIfActiveAsync(Guid runId, string status)
    {
        await using var conn = new SqlConnection(_connectionString);
        // Guarded, atomic transition: only a still-Running run is completed, and rows-affected tells
        // the caller whether THIS call won the race — so the lifecycle event fires exactly once.
        var affected = await conn.ExecuteAsync(
            "UPDATE FlowRuns SET Status = @Status, CompletedAt = SYSDATETIMEOFFSET() WHERE Id = @Id AND Status = 'Running'",
            new { Id = runId, Status = status });
        return affected > 0;
    }

    /// <summary>
    /// Locks the run's row exclusively until the transaction ends. The first statement of every transaction that completes a run
    /// or reopens its steps, so that these serialise with each other and with <see cref="SkipRunLockSql"/>.
    /// </summary>
    /// <remarks>
    /// A statement of its own, so that under RCSI the statements after it read what the previous holder committed.
    /// <c>HOLDLOCK</c> on both sides: it takes real locks under RCSI too. A replica of 2.0 locks the row only at the end of its
    /// retry, after the step's, so the two can deadlock; see <see cref="SqlDeadlockRetry"/>.
    /// </remarks>
    private const string ExclusiveRunLockSql = """
            DECLARE @RunStatus NVARCHAR(50);
            SELECT @RunStatus = Status FROM FlowRuns WITH (XLOCK, HOLDLOCK, ROWLOCK) WHERE Id = @RunId;

        """;

    /// <summary>The shared side of <see cref="ExclusiveRunLockSql"/>, for skips.</summary>
    private const string SkipRunLockSql = """
            DECLARE @RunStatus NVARCHAR(50);
            SELECT @RunStatus = Status FROM FlowRuns WITH (HOLDLOCK, ROWLOCK) WHERE Id = @RunId;

        """;

    /// <inheritdoc/>
    /// <remarks>
    /// One round trip and one transaction, under <see cref="ExclusiveRunLockSql"/>. O(steps in the run) index reads, once per
    /// completed run. A step's start and end are not serialised with this, so the order of the reads matters: a step that is queued has
    /// a ledger row, and either has no status row yet when the first statement looks, or an open one when the second does.
    /// </remarks>
    public Task<bool> TryCompleteRunAsync(RunCompletion completion)
    {
        var parameters = new
        {
            completion.RunId,
            completion.Status,
            StepCount = completion.DecidedOn?.Count,
            StepDigest = completion.DecidedOn is { } decidedOn ? SqlRunDigest.Of(decidedOn) : (long?)null,
            IgnoreUnstarted = completion.IgnoresUnstartedSteps
        };
        return SqlDeadlockRetry.RunAsync(async () =>
        {
            await using var conn = new SqlConnection(_connectionString);
            return await conn.ExecuteScalarAsync<int>(TryCompleteRunSql, parameters).ConfigureAwait(false) > 0;
        });
    }

    private const string TryCompleteRunSql = $"""
            {SqlDeadlockRetry.PriorityLow}
            SET XACT_ABORT ON;
            DECLARE @Completed INT = 0;
            BEGIN TRANSACTION;

            {ExclusiveRunLockSql}
            IF @RunStatus = 'Running'
               AND (@IgnoreUnstarted = 1 OR (
                   NOT EXISTS (
                       SELECT 1 FROM FlowStepDispatches AS d
                       WHERE d.RunId = @RunId
                         AND NOT EXISTS (SELECT 1 FROM FlowSteps AS s WHERE s.RunId = d.RunId AND s.StepKey = d.StepKey))
                   AND NOT EXISTS (
                       SELECT 1 FROM FlowStepClaims AS c
                       WHERE c.RunId = @RunId
                         AND NOT EXISTS (SELECT 1 FROM FlowSteps AS s WHERE s.RunId = c.RunId AND s.StepKey = c.StepKey))))
            BEGIN
                DECLARE @NowOpen INT, @NowCount INT, @NowDigest BIGINT;
                SELECT @NowOpen = COUNT(CASE WHEN Status IN ('Running', 'Pending') THEN 1 END),
                       @NowCount = COUNT(*),
                       @NowDigest = {SqlRunDigest.Expression}
                FROM FlowSteps WHERE RunId = @RunId;

                IF @NowOpen = 0 AND (@StepCount IS NULL OR (@NowCount = @StepCount AND @NowDigest = @StepDigest))
                BEGIN
                    UPDATE FlowRuns SET Status = @Status, CompletedAt = SYSDATETIMEOFFSET() WHERE Id = @RunId;
                    SET @Completed = 1;
                END
            END

            COMMIT TRANSACTION;
            SELECT @Completed;
            """;

    public async Task<IReadOnlyList<FlowRunRecord>> GetRunsAsync(Guid? flowId = null, int skip = 0, int take = 50)
    {
        // No total is needed here, so this must not go through GetRunsPageAsync: its COUNT(*) OVER()
        // evaluates the filter over every run in retention on each overview poll.
        var page = await SearchRunsAsync(new RunSearchQuery { FlowId = flowId, Skip = skip, Take = take });
        return page.Runs;
    }

    public Task<(IReadOnlyList<FlowRunRecord> Runs, int TotalCount)> GetRunsPageAsync(
        Guid? flowId = null,
        string? status = null,
        int skip = 0,
        int take = 50,
        string? search = null)
        => GetRunsPageAsync(flowId, status, skip, take, search, deepSearch: true);

    public async Task<(IReadOnlyList<FlowRunRecord> Runs, int TotalCount)> GetRunsPageAsync(
        Guid? flowId,
        string? status,
        int skip,
        int take,
        string? search,
        bool deepSearch,
        DateTimeOffset? startedFrom = null,
        DateTimeOffset? startedTo = null)
    {
        await using var conn = new SqlConnection(_connectionString);
        var whereClauses = new List<string>();
        if (flowId.HasValue)
            whereClauses.Add("fr.FlowId = @FlowId");
        if (!string.IsNullOrWhiteSpace(status))
            whereClauses.Add("fr.Status = @Status");
        if (startedFrom.HasValue)
            whereClauses.Add("fr.StartedAt >= @StartedFrom");
        if (startedTo.HasValue)
            whereClauses.Add("fr.StartedAt <= @StartedTo");
        var searchLike = (string?)null;
        if (!string.IsNullOrWhiteSpace(search))
        {
            searchLike = $"%{EscapeLikePattern(search.ToLowerInvariant())}%";
            // Always match the cheap top-level run columns. The per-step EXISTS scan
            // (incl. OutputJson; FlowStepAttempts is excluded as duplicated history) is only
            // added for deep search — quick search stays index-friendlier for typeahead.
            var stepExists = deepSearch
                ? """

                    OR EXISTS (
                        SELECT 1
                        FROM FlowSteps AS fs
                        WHERE fs.RunId = fr.Id
                          AND (
                                LOWER(fs.StepKey) COLLATE Latin1_General_100_BIN2 LIKE @SearchLike ESCAPE '\'
                                OR LOWER(fs.ErrorMessage) COLLATE Latin1_General_100_BIN2 LIKE @SearchLike ESCAPE '\'
                                OR LOWER(fs.OutputJson) COLLATE Latin1_General_100_BIN2 LIKE @SearchLike ESCAPE '\'
                              )
                    )
                    """
                : string.Empty;
            whereClauses.Add("""
                (
                    LOWER(CONVERT(NVARCHAR(36), fr.Id)) COLLATE Latin1_General_100_BIN2 LIKE @SearchLike ESCAPE '\'
                    OR LOWER(fr.FlowName) COLLATE Latin1_General_100_BIN2 LIKE @SearchLike ESCAPE '\'
                    OR LOWER(fr.TriggerKey) COLLATE Latin1_General_100_BIN2 LIKE @SearchLike ESCAPE '\'
                    OR LOWER(fr.Status) COLLATE Latin1_General_100_BIN2 LIKE @SearchLike ESCAPE '\'
                    OR LOWER(fr.BackgroundJobId) COLLATE Latin1_General_100_BIN2 LIKE @SearchLike ESCAPE '\'
                """ + stepExists + """

                )
                """);
        }

        var whereSql = whereClauses.Count > 0 ? $" WHERE {string.Join(" AND ", whereClauses)}" : string.Empty;
        // Single pass: COUNT(*) OVER() returns the full filtered total alongside each page row,
        // avoiding a second scan of the same predicate.
        var pageSql = "SELECT fr.Id, fr.FlowId, fr.FlowName, fr.Status, fr.TriggerKey, fr.TriggerDataJson, fr.BackgroundJobId, fr.StartedAt, fr.CompletedAt, fr.SourceRunId, COUNT(*) OVER() AS TotalCount FROM FlowRuns AS fr"
            + whereSql
            + " ORDER BY fr.StartedAt DESC OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY";

        var parameters = new { FlowId = flowId, Status = status, Skip = skip, Take = take, SearchLike = searchLike, StartedFrom = startedFrom, StartedTo = startedTo };
        var totalCount = 0;
        var rows = (await conn.QueryAsync<FlowRunRecord, int, FlowRunRecord>(
            pageSql,
            (run, total) => { totalCount = total; return run; },
            parameters,
            splitOn: "TotalCount")).AsList();

        // COUNT(*) OVER() emits no row — and therefore no total — when the page itself is empty
        // (e.g. skip past the last matching row). Fall back to an explicit COUNT so the reported
        // total stays the full filtered count for page-math, not 0.
        if (rows.Count == 0 && skip > 0)
            totalCount = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM FlowRuns AS fr{whereSql}", parameters);

        return (rows, totalCount);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The batch comes from <see cref="SqlRunSearchCommandBuilder"/> (shape rules and measurements there),
    /// built against a cached snapshot of which search structures exist, so a database whose indexes are
    /// still being built (or were never built) gets fallback shapes instead of an error. A hex-shaped term
    /// also seeks the run-id prefix at any age; deep search uses the token index when it is enabled.
    /// </remarks>
    public async Task<RunSearchPage> SearchRunsAsync(RunSearchQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var schema = await _searchSchema.GetAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await SearchRunsCoreAsync(query, schema, cancellationToken).ConfigureAwait(false);
        }
        catch (SqlException ex) when (IsMissingSearchStructure(ex))
        {
            // A structure the snapshot promised is gone (dropped by hand, restored backup): forget the
            // snapshot and run the shape that needs none of them.
            _searchSchema.Invalidate();
            return await SearchRunsCoreAsync(query, SqlRunSearchSchema.None, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Invalid column (207), invalid object (208), missing index in a hint (308).</summary>
    private static bool IsMissingSearchStructure(SqlException ex) => ex.Number is 207 or 208 or 308;

    private async Task<RunSearchPage> SearchRunsCoreAsync(RunSearchQuery query, SqlRunSearchSchema schema, CancellationToken cancellationToken)
    {
        var command = SqlRunSearchCommandBuilder.Build(query, schema, hasExternalIndex: _externalIndex is not null);
        var take = SqlRunSearchCommandBuilder.ClampTake(query.Take);

        await using var conn = new SqlConnection(_connectionString);
        List<FlowRunRecord> rows;
        int? total = null;
        using (var grid = await conn.QueryMultipleAsync(new CommandDefinition(
            command.Sql, command.Parameters, cancellationToken: cancellationToken)).ConfigureAwait(false))
        {
            if (!command.Merge)
            {
                rows = (await grid.ReadAsync<FlowRunRecord>().ConfigureAwait(false)).AsList();
                if (command.CountsTotal)
                    total = await grid.ReadSingleAsync<int>().ConfigureAwait(false);
                return RunSearchPage.FromRows(rows, take, total, query.EffectiveTotalCountCap);
            }

            var sets = new List<IReadOnlyList<FlowRunRecord>>(command.RowSets + 1);
            for (var i = 0; i < command.RowSets; i++)
                sets.Add((await grid.ReadAsync<FlowRunRecord>().ConfigureAwait(false)).AsList());

            if (command.ExternalIndexText is { } text && _externalIndex is { } index)
                sets.Add(await SearchExternalIndexAsync(conn, index, query, text, cancellationToken).ConfigureAwait(false));

            rows = SqlRunSearchCommandBuilder.Merge(sets, query.Skip, take);
        }

        return RunSearchPage.FromRows(rows, take, total, query.EffectiveTotalCountCap);
    }

    /// <summary>Asks the external index for run ids, then reads those runs by primary key under the query's filters.</summary>
    private static async Task<IReadOnlyList<FlowRunRecord>> SearchExternalIndexAsync(
        SqlConnection conn, IRunSearchIndex index, RunSearchQuery query, string text, CancellationToken cancellationToken)
    {
        var limit = (int)Math.Min((long)Math.Max(0, query.Skip) + SqlRunSearchCommandBuilder.ClampTake(query.Take) + 1, MaxExternalHits);
        var result = await index.SearchAsync(
            new RunSearchIndexQuery(text, IncludeStepPayloads: true, query.StartedFrom, query.StartedTo, limit), cancellationToken).ConfigureAwait(false);
        if (result.Hits.Count == 0)
            return [];

        var ids = new Guid[result.Hits.Count];
        for (var i = 0; i < ids.Length; i++) ids[i] = result.Hits[i].RunId;
        var (sql, parameters) = SqlRunSearchCommandBuilder.BuildHydrate(query, ids);
        return (await conn.QueryAsync<FlowRunRecord>(new CommandDefinition(sql, parameters, cancellationToken: cancellationToken)).ConfigureAwait(false)).AsList();
    }

    /// <summary>Most ids hydrated from an external index per search; one parameter each, well under SQL Server's 2,100.</summary>
    private const int MaxExternalHits = 1_000;

    /// <summary>
    /// The batch <see cref="SearchRunsAsync"/> sends when every quick-search structure exists — the shape
    /// benchmarks and I/O tests measure.
    /// </summary>
    /// <param name="query">The structured run query.</param>
    /// <returns>The batch text, its parameters, and whether a count result set follows the rows.</returns>
    internal static (string Sql, object Parameters, bool CountsTotal) BuildSearchRunsCommand(RunSearchQuery query)
        => BuildSearchRunsCommand(query, tokenIndex: false);

    /// <summary>As <see cref="BuildSearchRunsCommand(RunSearchQuery)"/>, optionally with a fully back-filled token index.</summary>
    /// <param name="query">The structured run query.</param>
    /// <param name="tokenIndex">Build the deep-search shape that probes <c>FlowRunSearchTokens</c>.</param>
    /// <returns>The batch text, its parameters, and whether a count result set follows the rows.</returns>
    internal static (string Sql, object Parameters, bool CountsTotal) BuildSearchRunsCommand(RunSearchQuery query, bool tokenIndex)
    {
        var schema = tokenIndex ? SqlRunSearchSchema.Complete with { TokenTable = true } : SqlRunSearchSchema.Complete;
        var command = SqlRunSearchCommandBuilder.Build(query, schema);
        return (command.Sql, command.Parameters, command.CountsTotal);
    }

    /// <inheritdoc/>
    public async Task<FlowRunRecord?> GetRunAsync(Guid runId)
    {
        // One indexed single-row read. The interface default would run GetRunDetailAsync, i.e. this
        // query plus every FlowSteps and FlowStepAttempts row for the run including their
        // NVARCHAR(MAX) JSON columns.
        await using var conn = new SqlConnection(_connectionString);
        return await GetRunCoreAsync(conn, runId);
    }

    public async Task<FlowStepRecord?> GetStepAsync(Guid runId, string stepKey)
    {
        // Point read on the (RunId, StepKey) key. The interface default would fetch the whole run
        // detail — every step and attempt row with their NVARCHAR(MAX) columns — to return one row.
        await using var conn = new SqlConnection(_connectionString);
        return await conn.QuerySingleOrDefaultAsync<FlowStepRecord>(
            "SELECT RunId, StepKey, StepType, Status, InputJson, OutputJson, ErrorMessage, JobId, StartedAt, CompletedAt, EvaluationTraceJson FROM FlowSteps WHERE RunId = @RunId AND StepKey = @StepKey",
            new { RunId = runId, StepKey = stepKey });
    }

    /// <summary>Reads a run with its steps and their attempts.</summary>
    /// <param name="runId">The run.</param>
    /// <returns>The run, or <see langword="null"/> when there is none with that id.</returns>
    /// <remarks>
    /// The dashboard polls this while the steps of the run are written, and the two can deadlock. The reader gives way, so that no step has to be written again, and reads once more.
    /// </remarks>
    public Task<FlowRunRecord?> GetRunDetailAsync(Guid runId) => SqlDeadlockRetry.RunAsync(() => ReadRunDetailAsync(runId));

    private async Task<FlowRunRecord?> ReadRunDetailAsync(Guid runId)
    {
        await using var conn = new SqlConnection(_connectionString);
        var run = await GetRunCoreAsync(conn, runId);
        if (run is null) return null;

        var steps = (await conn.QueryAsync<FlowStepRecord>(
            SqlDeadlockRetry.PriorityLow + "SELECT RunId, StepKey, StepType, Status, InputJson, OutputJson, ErrorMessage, JobId, StartedAt, CompletedAt, EvaluationTraceJson FROM FlowSteps WHERE RunId = @RunId ORDER BY StartedAt",
            new { RunId = runId }))
            .AsList();

        var attempts = (await conn.QueryAsync<FlowStepAttemptRecord>(
            SqlDeadlockRetry.PriorityLow + "SELECT RunId, StepKey, AttemptNo AS Attempt, StepType, Status, InputJson, OutputJson, ErrorMessage, JobId, StartedAt, CompletedAt, EvaluationTraceJson, ServerId FROM FlowStepAttempts WHERE RunId = @RunId ORDER BY StepKey, AttemptNo",
            new { RunId = runId })
            ).AsList();

        PopulateStepAttempts(steps, attempts);
        run.Steps = steps;
        return run;
    }

    public async Task<DashboardStatistics> GetStatisticsAsync()
    {
        await using var conn = new SqlConnection(_connectionString);
        var stats = new DashboardStatistics();
        // Enabled definitions, as DashboardStatistics.TotalFlows documents. COUNT(DISTINCT FlowId) over
        // FlowRuns grew with run history and ran on the dashboard's 5 s poll (#189).
        stats.TotalFlows = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM FlowDefinitions WHERE IsEnabled = 1");
        stats.ActiveRuns = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM FlowRuns WHERE Status = 'Running'");
        // "Today" is bucketed in UTC so the count is identical across storage backends and
        // independent of the SQL Server host's local time zone. The boundaries are computed here
        // rather than in SQL deliberately: wrapping CompletedAt in CAST(... AT TIME ZONE ... AS DATE)
        // made the predicate non-sargable, so both counts scanned FlowRuns — on an endpoint the
        // dashboard polls every 5 seconds, per connected browser. A half-open range over the bare
        // column keeps the identical UTC bucketing and lets the index seek.
        var todayUtc = DateTimeOffset.UtcNow.UtcDateTime.Date;
        var bounds = new { From = new DateTimeOffset(todayUtc, TimeSpan.Zero), To = new DateTimeOffset(todayUtc.AddDays(1), TimeSpan.Zero) };

        stats.CompletedToday = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM FlowRuns WHERE Status = 'Succeeded' AND CompletedAt >= @From AND CompletedAt < @To", bounds);
        stats.FailedToday = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM FlowRuns WHERE Status = 'Failed' AND CompletedAt >= @From AND CompletedAt < @To", bounds);
        return stats;
    }

    public async Task<IReadOnlyList<RunTimeseriesBucket>> GetRunTimeseriesAsync(
        RunTimeseriesGranularity granularity,
        DateTimeOffset since,
        DateTimeOffset until,
        Guid? flowId = null)
    {
        // Pull only the columns needed for bucket assignment + percentile calc and aggregate
        // in-process. Doing the percentile in SQL Server (PERCENTILE_CONT as a window) is much
        // slower than streaming a few thousand (StartedAt, Status, durationMs) rows back.
        await using var conn = new SqlConnection(_connectionString);
        var rows = (await conn.QueryAsync<(DateTimeOffset StartedAt, string Status, double? DurationMs)>(
            $@"SELECT StartedAt, Status,
                      CASE WHEN CompletedAt IS NULL THEN NULL
                           ELSE DATEDIFF_BIG(MILLISECOND, StartedAt, CompletedAt) END AS DurationMs
                 FROM FlowRuns
                WHERE StartedAt >= @Since AND StartedAt < @Until
                  {(flowId.HasValue ? "AND FlowId = @FlowId" : string.Empty)}",
            new { Since = since, Until = until, FlowId = flowId })).AsList();

        return TimeseriesAggregator.Aggregate(rows, granularity, since, until);
    }

    public async Task<IReadOnlyList<FlowRunRecord>> GetActiveRunsAsync()
    {
        await using var conn = new SqlConnection(_connectionString);
        var rows = await conn.QueryAsync<FlowRunRecord>(
            "SELECT Id, FlowId, FlowName, Status, TriggerKey, TriggerDataJson, BackgroundJobId, StartedAt, CompletedAt, SourceRunId FROM FlowRuns WHERE Status = 'Running' ORDER BY StartedAt DESC");
        return rows.AsList();
    }

    /// <inheritdoc/>
    public async Task<bool> RetryStepAsync(Guid runId, string stepKey)
    {
        await using var conn = new SqlConnection(_connectionString);

        // One transaction, which locks the run first (ExclusiveRunLockSql): completing the run and skipping steps
        // because of this one's failure come either before or after it. The first UPDATE's predicate is the
        // compare-and-swap: a second concurrent retry
        // blocks on the step row's lock, then re-reads a row that is no longer Failed and changes nothing —
        // in particular it no longer deletes the first retry's claim (RFC 2.0 S4). The claim and ledger
        // deletes (v1.22) let the engine dispatch and claim the new attempt.
        var won = await conn.ExecuteScalarAsync<int>("""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;

            """ + ExclusiveRunLockSql + """
            UPDATE FlowSteps
            SET Status = 'Running', OutputJson = NULL, ErrorMessage = NULL, CompletedAt = NULL, StartedAt = SYSDATETIMEOFFSET()
            WHERE RunId = @RunId AND StepKey = @StepKey AND Status = 'Failed';

            DECLARE @Won INT = @@ROWCOUNT;

            IF @Won > 0
            BEGIN
                UPDATE FlowRuns SET Status = 'Running', CompletedAt = NULL WHERE Id = @RunId;
                DELETE FROM FlowStepClaims WHERE RunId = @RunId AND StepKey = @StepKey;
                UPDATE FlowStepLeases SET ExpiresAt = NULL WHERE RunId = @RunId AND StepKey = @StepKey;
                DELETE FROM FlowStepDispatches WHERE RunId = @RunId AND StepKey = @StepKey;
                -- ForEach low-water marks (#302): after the row is reopened, in the same transaction, so a walk
                -- that read the old epoch cannot store a mark the reopening made stale.
                UPDATE FlowLoopProgress SET SettledPrefix = 0, Epoch = Epoch + 1 WHERE RunId = @RunId;
                -- A park left from before the step started would send the message of the attempt that failed.
                DELETE FROM FlowStepParks WHERE RunId = @RunId AND StepKey = @StepKey;
            END

            COMMIT TRANSACTION;

            SELECT @Won;
            """, new { RunId = runId, StepKey = stepKey });

        return won > 0;
    }

    public async Task ResetCascadeSkippedDependentsAsync(Guid runId, IReadOnlyCollection<string> stepKeys)
    {
        if (stepKeys is null || stepKeys.Count == 0)
        {
            return;
        }

        await using var conn = new SqlConnection(_connectionString);
        // FlowStepAttempts rows are intentionally NOT deleted — the prior cascade-skip
        // attempt stays as audit history for the dashboard. Only the latest-status row
        // (FlowSteps) and the gate rows (Claims / Dispatches) are cleared so the engine
        // re-evaluates the step on the next continuation pass.
        //
        // The engine passes EVERY transitive descendant of the retried step, including ones that
        // already Succeeded or were When-skipped. The gate rows must therefore be cleared only for
        // the keys whose FlowSteps row was actually the PrerequisitesUnmet skip being reset — the
        // OUTPUT clause captures exactly those. Clearing the claim of a Succeeded descendant would
        // let it be claimed and executed a second time, breaking "execute once".
        await conn.ExecuteAsync(
            """
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;

            """ + ExclusiveRunLockSql + """
            DECLARE @Reset TABLE (StepKey NVARCHAR(256) COLLATE DATABASE_DEFAULT NOT NULL PRIMARY KEY);

            DELETE FROM FlowSteps
            OUTPUT deleted.StepKey INTO @Reset (StepKey)
            WHERE RunId = @RunId
              AND StepKey IN @StepKeys
              AND Status = 'Skipped'
              AND ErrorMessage = @Reason;

            DELETE fsc
            FROM FlowStepClaims AS fsc
            INNER JOIN @Reset AS r ON r.StepKey = fsc.StepKey
            WHERE fsc.RunId = @RunId;

            UPDATE fsl SET ExpiresAt = NULL
            FROM FlowStepLeases AS fsl
            INNER JOIN @Reset AS r ON r.StepKey = fsl.StepKey
            WHERE fsl.RunId = @RunId;

            DELETE fsd
            FROM FlowStepDispatches AS fsd
            INNER JOIN @Reset AS r ON r.StepKey = fsd.StepKey
            WHERE fsd.RunId = @RunId;

            -- ForEach low-water marks (#302): after the rows are gone, in the same transaction.
            IF EXISTS (SELECT 1 FROM @Reset)
                UPDATE FlowLoopProgress SET SettledPrefix = 0, Epoch = Epoch + 1 WHERE RunId = @RunId;

            COMMIT TRANSACTION;
            """,
            new { RunId = runId, StepKeys = stepKeys, Reason = StepSkipReasons.PrerequisitesUnmet }).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One round trip and one transaction, under <see cref="ExclusiveRunLockSql"/>: the writes of
    /// <see cref="RetryStepAsync"/> and <see cref="ResetCascadeSkippedDependentsAsync"/>, with the ledger row renewed instead of deleted.
    /// </remarks>
    public Task<StepRetryReset> TryRetryStepAsync(StepRetry retry)
    {
        var parameters = new { retry.RunId, retry.StepKey, StepKeys = retry.Dependents, Reason = StepSkipReasons.PrerequisitesUnmet, DispatchToken = TokenOrNull(retry.DispatchToken) };
        return SqlDeadlockRetry.RunAsync(async () =>
        {
            await using var conn = new SqlConnection(_connectionString);
            return await conn.ExecuteScalarAsync<int>(TryRetryStepSql, parameters).ConfigureAwait(false) > 0 ? StepRetryReset.ResetAndRecorded : StepRetryReset.NotFailed;
        });
    }

    private const string TryRetryStepSql = $"""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;

            {ExclusiveRunLockSql}
            UPDATE FlowSteps
            SET Status = 'Running', OutputJson = NULL, ErrorMessage = NULL, CompletedAt = NULL, StartedAt = SYSDATETIMEOFFSET()
            WHERE RunId = @RunId AND StepKey = @StepKey AND Status = 'Failed';

            DECLARE @Won INT = @@ROWCOUNT;

            IF @Won > 0
            BEGIN
                UPDATE FlowRuns SET Status = 'Running', CompletedAt = NULL WHERE Id = @RunId;

                -- One table after the other, for the retried step and the cleared skips together. A worker that starts another
                -- step of the run locks a range of the claims and then one of the leases; going back to the claims for the skips
                -- after the leases of the retried step deadlocks with it.
                DECLARE @Reset TABLE (StepKey NVARCHAR(256) COLLATE DATABASE_DEFAULT NOT NULL PRIMARY KEY);

                DELETE FROM FlowSteps
                OUTPUT deleted.StepKey INTO @Reset (StepKey)
                WHERE RunId = @RunId
                  AND StepKey IN @StepKeys
                  AND Status = 'Skipped'
                  AND ErrorMessage = @Reason;

                INSERT INTO @Reset (StepKey) VALUES (@StepKey);

                DELETE c FROM FlowStepClaims AS c INNER JOIN @Reset AS r ON r.StepKey = c.StepKey WHERE c.RunId = @RunId;

                UPDATE l SET ExpiresAt = NULL
                FROM FlowStepLeases AS l INNER JOIN @Reset AS r ON r.StepKey = l.StepKey WHERE l.RunId = @RunId;

                DELETE d FROM FlowStepDispatches AS d INNER JOIN @Reset AS r ON r.StepKey = d.StepKey WHERE d.RunId = @RunId;
                INSERT INTO FlowStepDispatches (RunId, StepKey, DispatchToken) VALUES (@RunId, @StepKey, @DispatchToken);

                -- ForEach low-water marks (#302): after the rows are reopened and gone, in the same transaction.
                UPDATE FlowLoopProgress SET SettledPrefix = 0, Epoch = Epoch + 1 WHERE RunId = @RunId;
                -- A park left from before the step started would send the message of the attempt that failed.
                DELETE FROM FlowStepParks WHERE RunId = @RunId AND StepKey = @StepKey;
            END

            COMMIT TRANSACTION;
            SELECT @Won;
            """;

    public Task<bool> TryRecordDispatchAsync(Guid runId, string stepKey, CancellationToken ct = default)
        => RecordDispatchAsync(runId, stepKey, token: null);

    /// <inheritdoc/>
    public Task<bool> TryRecordDispatchAsync(Guid runId, string stepKey, Guid token, CancellationToken ct)
        => RecordDispatchAsync(runId, stepKey, TokenOrNull(token));

    private static Guid? TokenOrNull(Guid token) => token == Guid.Empty ? null : token;

    private async Task<bool> RecordDispatchAsync(Guid runId, string stepKey, Guid? token)
    {
        await using var conn = new SqlConnection(_connectionString);
        // UPDLOCK, HOLDLOCK on the probe takes a key-range lock in update mode, so a concurrent
        // recorder of the same key blocks until this insert commits and then sees the row, instead of
        // both passing NOT EXISTS and the loser hitting a PK violation. The catch covers anything
        // that still races through: losing the insert means "already recorded", not an error.
        try
        {
            var rows = await conn.ExecuteAsync("""
                INSERT INTO FlowStepDispatches (RunId, StepKey, DispatchToken)
                SELECT @RunId, @StepKey, @Token
                WHERE NOT EXISTS (
                    SELECT 1 FROM FlowStepDispatches WITH (UPDLOCK, HOLDLOCK)
                    WHERE RunId = @RunId AND StepKey = @StepKey)
                """, new { RunId = runId, StepKey = stepKey, Token = token });
            return rows > 0;
        }
        catch (SqlException ex) when (SqlUniqueViolation.Matches(ex))
        {
            return false;
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One round trip. The row is there as a rule, and only the first statement writes. Its locks keep a concurrent <see cref="TryRecordDispatchAsync(Guid, string, CancellationToken)"/>
    /// waiting until the transaction is over, also when there is no row yet.
    /// </remarks>
    public Task<bool> RenewDispatchAsync(Guid runId, string stepKey, Guid token, CancellationToken ct)
        => SqlDeadlockRetry.RunAsync(async () =>
        {
            await using var conn = new SqlConnection(_connectionString);
            await conn.ExecuteAsync(
                """
                SET XACT_ABORT ON;
                BEGIN TRANSACTION;

                UPDATE FlowStepDispatches WITH (UPDLOCK, HOLDLOCK)
                SET DispatchedAt = SYSDATETIMEOFFSET(), DispatchJobId = NULL, DispatchToken = @Token
                WHERE RunId = @RunId AND StepKey = @StepKey;

                IF @@ROWCOUNT = 0
                    INSERT INTO FlowStepDispatches (RunId, StepKey, DispatchToken) VALUES (@RunId, @StepKey, @Token);

                COMMIT TRANSACTION;
                """,
                new { RunId = runId, StepKey = stepKey, Token = TokenOrNull(token) }).ConfigureAwait(false);
            return true;
        });

    public async Task AnnotateDispatchAsync(Guid runId, string stepKey, string jobId, CancellationToken ct = default)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.ExecuteAsync(
            "UPDATE FlowStepDispatches SET DispatchJobId = @JobId WHERE RunId = @RunId AND StepKey = @StepKey",
            new { RunId = runId, StepKey = stepKey, JobId = jobId });
    }

    /// <inheritdoc/>
    public async Task AnnotateDispatchAsync(Guid runId, string stepKey, Guid token, string jobId, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.ExecuteAsync(
            "UPDATE FlowStepDispatches SET DispatchJobId = @JobId WHERE RunId = @RunId AND StepKey = @StepKey AND DispatchToken = @Token",
            new { RunId = runId, StepKey = stepKey, Token = token, JobId = jobId }).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task ReleaseDispatchAsync(Guid runId, string stepKey, Guid token, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.ExecuteAsync(
            "DELETE FROM FlowStepDispatches WHERE RunId = @RunId AND StepKey = @StepKey AND DispatchToken = @Token AND DispatchJobId IS NULL",
            new { RunId = runId, StepKey = stepKey, Token = token }).ConfigureAwait(false);
    }

    public async Task ReleaseDispatchAsync(Guid runId, string stepKey, CancellationToken ct = default)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.ExecuteAsync(
            "DELETE FROM FlowStepDispatches WHERE RunId = @RunId AND StepKey = @StepKey",
            new { RunId = runId, StepKey = stepKey });
    }

    public async Task<IReadOnlySet<string>> GetDispatchedStepKeysAsync(Guid runId)
    {
        await using var conn = new SqlConnection(_connectionString);
        var keys = await conn.QueryAsync<string>(
            "SELECT StepKey FROM FlowStepDispatches WHERE RunId = @RunId",
            new { RunId = runId });
        return keys.ToHashSet(StringComparer.Ordinal);
    }

    /// <inheritdoc/>
    public async Task<bool> IsStepDispatchedAsync(Guid runId, string stepKey)
    {
        // Point lookup on the (RunId, StepKey) primary key. The interface default would fetch every
        // dispatched key in the run — one row per dispatched step — to answer a single-key question,
        // and the ForEach admission gate asks it on every step completion while a loop is parked.
        await using var conn = new SqlConnection(_connectionString);
        var exists = await conn.ExecuteScalarAsync<int?>(
            "SELECT 1 FROM FlowStepDispatches WHERE RunId = @RunId AND StepKey = @StepKey",
            new { RunId = runId, StepKey = stepKey });

        return exists is not null;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One statement: <c>UPDATE TOP … OUTPUT</c> selects and re-stamps the qualifying rows atomically, and
    /// <c>READPAST</c> on the ledger makes a concurrent caller on another replica skip rows this one holds
    /// instead of leasing them a second time. The candidate scan is served by the filtered index
    /// <c>IX_FlowStepDispatches_Unsent</c> (rows with no job id only), so its cost follows the number of
    /// in-flight or stranded dispatches, not the size of the ledger. Ages are measured on
    /// <c>SYSDATETIMEOFFSET()</c>, the clock that stamped <c>DispatchedAt</c>.
    /// </remarks>
    public Task<IReadOnlyList<UnsentDispatch>> LeaseUnsentDispatchesAsync(TimeSpan minimumAge, int maxCount, CancellationToken ct = default)
        => LeaseUnsentDispatchesOfAsync(flowIds: null, minimumAge, maxCount, ct);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<UnsentDispatch>> LeaseUnsentDispatchesAsync(IReadOnlyCollection<Guid> registeredFlowIds, TimeSpan minimumAge, int maxCount, CancellationToken ct)
    {
        var leased = new List<UnsentDispatch>();
        foreach (var chunk in registeredFlowIds.Chunk(FlowIdsPerStatement))
        {
            leased.AddRange(await LeaseUnsentDispatchesOfAsync(chunk, minimumAge, maxCount - leased.Count, ct).ConfigureAwait(false));
        }

        return leased;
    }

    /// <summary>Ends a statement that is to begin with the index it names, and to look everything else up by key.</summary>
    /// <remarks>
    /// SQL Server has no statistics of a filtered index without rows, which is what the ones of the sweeps look like when all is well, and takes it for one that holds the whole table. Left to
    /// itself, it began with the active runs or read the whole ledger, twice a minute: 16,000 pages for a million steps, in the place of three.
    /// </remarks>
    private const string FromTheIndexSql = " OPTION (LOOP JOIN, FORCE ORDER)";

    private const string LeaseUnsentDispatchesSql = $"""
            -- A step can be over although nobody has noted that it was sent: a WaitForSignal whose signal came as it went to sleep. No sweep has to look at its row again.
            UPDATE TOP (1000) d
            SET d.DispatchJobId = @StepIsOver
            FROM FlowStepDispatches AS d WITH (ROWLOCK, READPAST, INDEX(IX_FlowStepDispatches_Unsent))
            INNER JOIN FlowSteps AS s ON s.RunId = d.RunId AND s.StepKey = d.StepKey
            WHERE d.DispatchJobId IS NULL
              AND d.DispatchedAt <= DATEADD(MILLISECOND, -@AgeMs, SYSDATETIMEOFFSET())
              AND s.Status NOT IN ('Pending', 'Running')
            {FromTheIndexSql};

            UPDATE TOP (@MaxCount) d
            SET d.DispatchedAt = SYSDATETIMEOFFSET(), d.DispatchToken = COALESCE(d.DispatchToken, @NewToken)
            OUTPUT inserted.RunId, r.FlowId, inserted.StepKey, inserted.DispatchToken
            FROM FlowStepDispatches AS d WITH (ROWLOCK, READPAST, INDEX(IX_FlowStepDispatches_Unsent))
            INNER JOIN FlowRuns AS r ON r.Id = d.RunId
            WHERE d.DispatchJobId IS NULL
              AND d.DispatchedAt <= DATEADD(MILLISECOND, -@AgeMs, SYSDATETIMEOFFSET())
              AND r.Status = 'Running'
              AND NOT EXISTS (
                  SELECT 1 FROM FlowStepClaims AS c
                  WHERE c.RunId = d.RunId AND c.StepKey = d.StepKey)
              AND NOT EXISTS (SELECT 1 FROM FlowStepParks AS p WHERE p.RunId = d.RunId AND p.StepKey = d.StepKey)
              AND NOT EXISTS (
                  SELECT 1 FROM FlowSteps AS s
                  WHERE s.RunId = d.RunId AND s.StepKey = d.StepKey AND s.Status NOT IN ('Pending', 'Running'))
            """;

    /// <summary>What the job id of a dispatch says that nobody has noted, and whose step is over.</summary>
    private const string StepIsOverMarker = "(step is over)";

    private async Task<IReadOnlyList<UnsentDispatch>> LeaseUnsentDispatchesOfAsync(Guid[]? flowIds, TimeSpan minimumAge, int maxCount, CancellationToken ct)
    {
        if (maxCount <= 0)
        {
            return [];
        }

        ct.ThrowIfCancellationRequested();
        await using var conn = new SqlConnection(_connectionString);
        var parameters = new
        {
            MaxCount = maxCount,
            AgeMs = (int)Math.Clamp(minimumAge.TotalMilliseconds, 0, int.MaxValue),
            NewToken = Guid.NewGuid(),
            StepIsOver = StepIsOverMarker,
            FlowIds = flowIds ?? []
        };
        var rows = await conn.QueryAsync<(Guid RunId, Guid FlowId, string StepKey, Guid Token)>(
            LeaseUnsentDispatchesSql + (flowIds is null ? "" : OfTheseFlowsSql) + FromTheIndexSql, parameters).ConfigureAwait(false);

        var leased = new List<UnsentDispatch>();
        foreach (var (runId, flowId, stepKey, token) in rows)
        {
            leased.Add(new UnsentDispatch(runId, flowId, stepKey) { DispatchToken = token });
        }

        return leased;
    }

    public async Task<IReadOnlyDictionary<string, StepStatus>> GetStepStatusesAsync(Guid runId)
    {
        await using var conn = new SqlConnection(_connectionString);
        var rows = await conn.QueryAsync<(string StepKey, string Status)>(
            "SELECT StepKey, Status FROM FlowSteps WHERE RunId = @RunId",
            new { RunId = runId });

        return rows.ToDictionary(
            x => x.StepKey,
            x => ParseStepStatus(x.Status),
            StringComparer.Ordinal);
    }

    /// <summary>Most keys bound in one statement: SQL Server allows 2 100 parameters per request.</summary>
    private const int StatusLookupChunkSize = 1000;

    /// <inheritdoc/>
    /// <remarks>
    /// Clustered-key seeks on <c>(RunId, StepKey)</c>, at most <see cref="StatusLookupChunkSize"/> keys per
    /// statement. Each statement is a fresh read-committed (RCSI: statement-snapshot) read on its own
    /// connection, so it sees every write committed before it started — the visibility the engine's frontier
    /// read relies on.
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, StepStatus>> GetStepStatusesAsync(Guid runId, IReadOnlyCollection<string> stepKeys)
    {
        var map = new Dictionary<string, StepStatus>(stepKeys.Count, StringComparer.Ordinal);
        if (stepKeys.Count == 0)
        {
            return map;
        }

        await using var conn = new SqlConnection(_connectionString);
        foreach (var chunk in stepKeys.Distinct(StringComparer.Ordinal).Chunk(StatusLookupChunkSize))
        {
            var rows = await conn.QueryAsync<(string StepKey, string Status)>(
                "SELECT StepKey, Status FROM FlowSteps WHERE RunId = @RunId AND StepKey IN @StepKeys",
                new { RunId = runId, StepKeys = chunk }).ConfigureAwait(false);
            foreach (var (stepKey, status) in rows)
            {
                map[stepKey] = ParseStepStatus(status);
            }
        }

        return map;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Served by the filtered index <c>IX_FlowSteps_RunId_Open</c>, which holds only Running and Pending rows;
    /// the predicate below is its filter verbatim, as literals, so the optimizer can match it. The migrator
    /// builds that index online in the background (or, on an edition without online builds, not at all on a
    /// large table), so the query must not depend on it: until it exists the same statement seeks the run's
    /// rows through the primary key — correct, only O(steps in the run) instead of O(open steps).
    /// </remarks>
    public async Task<bool> HasRunningOrPendingStepAsync(Guid runId)
    {
        await using var conn = new SqlConnection(_connectionString);
        var open = await conn.ExecuteScalarAsync<int>(
            """
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM FlowSteps
                WHERE RunId = @RunId AND [Status] IN (N'Running', N'Pending')) THEN 1 ELSE 0 END
            """,
            new { RunId = runId }).ConfigureAwait(false);

        return open == 1;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// The low-water-mark walk (#302): one batch reads (creating it if absent) the loop's <c>FlowLoopProgress</c>
    /// row, then point reads of the body rows and ledger rows of the iterations from its settled prefix <c>W</c>,
    /// sent as a list parameter and sought on the <c>(RunId, StepKey)</c> key, in rounds of 32, 128 and then
    /// up to the walk's key budget iterations until an iteration that has not started is met. A new prefix is
    /// stored with a conditional update on the epoch read before the point reads. <b>Complexity per call:</b>
    /// O(|body| · (A − W)) key seeks — O(limit · |body|) in steady state — and two to three round trips, where
    /// the range read cost O(rows of the loop) (3.3 ms at 2 000 rows, 16 ms at 10 000).
    /// </para>
    /// <para>
    /// Past the key budget, and before reporting every iteration settled, the exact range read of
    /// <see cref="CountSettledIterationsExactAsync"/> answers instead, so the loop never settles on the cached mark.
    /// Row creation runs before the point reads, so a retry or cascade reset committed between those reads and
    /// the prefix write always finds a row to bump.
    /// </para>
    /// </remarks>
    public async Task<int> CountSettledIterationsAsync(Guid runId, string loopStepKey, int iterations, IReadOnlyCollection<string> bodyStepKeys)
    {
        if (iterations <= 0 || bodyStepKeys.Count == 0)
        {
            return 0;
        }

        var body = bodyStepKeys.Distinct(StringComparer.Ordinal).ToArray();
        var signature = LoopSettlementWalk.BodySignature(body);
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync().ConfigureAwait(false);

        var (settledPrefix, epoch) = await ReadLoopProgressAsync(conn, runId, loopStepKey, signature).ConfigureAwait(false);
        var walk = new LoopSettlementWalk(settledPrefix, iterations, body.Length);
        var roundIterations = 32;
        var keys = new List<string>();
        var statuses = new Dictionary<string, string>(StringComparer.Ordinal);
        var dispatched = new HashSet<string>(StringComparer.Ordinal);
        while (walk.CanVisit)
        {
            var from = walk.Next;
            var width = Math.Min(roundIterations, walk.RemainingIterations);
            roundIterations *= 4;
            keys.Clear();
            statuses.Clear();
            dispatched.Clear();
            for (var index = from; index < from + width; index++)
            {
                var prefix = LoopSettlementWalk.IterationPrefix(loopStepKey, index);
                foreach (var child in body)
                {
                    keys.Add(string.Concat(prefix, child));
                }
            }

            using (var grid = await conn.QueryMultipleAsync(LoopProbeSql, new { RunId = runId, Keys = keys }).ConfigureAwait(false))
            {
                foreach (var row in await grid.ReadAsync<(string StepKey, string Status)>().ConfigureAwait(false))
                {
                    statuses[row.StepKey] = row.Status;
                }

                foreach (var key in await grid.ReadAsync<string>().ConfigureAwait(false))
                {
                    dispatched.Add(key);
                }
            }

            var k = 0;
            for (var index = from; index < from + width && walk.CanVisit; index++)
            {
                var started = false;
                var settled = true;
                for (var c = 0; c < body.Length; c++, k++)
                {
                    if (statuses.TryGetValue(keys[k], out var status))
                    {
                        started = true;
                        settled &= !LoopSettlementWalk.IsOpenStatus(status);
                    }
                    else
                    {
                        settled = false;
                        started |= dispatched.Contains(keys[k]);
                    }
                }

                walk.Visit(started, settled);
            }
        }

        if (walk.SettledPrefix > settledPrefix)
        {
            await conn.ExecuteAsync(
                """
                UPDATE FlowLoopProgress SET SettledPrefix = @SettledPrefix
                WHERE RunId = @RunId AND LoopStepKey = @LoopStepKey AND Epoch = @Epoch AND SettledPrefix < @SettledPrefix;
                """,
                new { RunId = runId, LoopStepKey = loopStepKey, Epoch = epoch, walk.SettledPrefix }).ConfigureAwait(false);
        }

        return walk.IsConclusive && walk.Settled < iterations
            ? walk.Settled
            : await CountSettledIterationsExactAsync(runId, loopStepKey, iterations, body).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the loop's low-water mark and epoch, creating the row first if it is absent and starting it over if it
    /// was computed for another body (a manifest changed mid-run).
    /// </summary>
    /// <param name="conn">An open connection.</param>
    /// <param name="runId">The run owning the loop.</param>
    /// <param name="loopStepKey">Runtime key of the loop step.</param>
    /// <param name="signature">The current body's signature.</param>
    /// <returns>The stored settled prefix and epoch.</returns>
    /// <remarks>
    /// <c>UPDLOCK, HOLDLOCK</c> on the existence probe serialises two first readers of one loop; the catch covers a
    /// duplicate that still races through, since losing that insert only means the row now exists.
    /// </remarks>
    private static async Task<(int SettledPrefix, int Epoch)> ReadLoopProgressAsync(SqlConnection conn, Guid runId, string loopStepKey, int signature)
    {
        const string sql = """
            INSERT INTO FlowLoopProgress (RunId, LoopStepKey, SettledPrefix, Epoch, BodySignature)
            SELECT @RunId, @LoopStepKey, 0, 0, @Signature
            WHERE NOT EXISTS (SELECT 1 FROM FlowLoopProgress WITH (UPDLOCK, HOLDLOCK) WHERE RunId = @RunId AND LoopStepKey = @LoopStepKey);

            UPDATE FlowLoopProgress SET SettledPrefix = 0, Epoch = Epoch + 1, BodySignature = @Signature
            WHERE RunId = @RunId AND LoopStepKey = @LoopStepKey AND BodySignature <> @Signature;

            SELECT SettledPrefix, Epoch FROM FlowLoopProgress WHERE RunId = @RunId AND LoopStepKey = @LoopStepKey;
            """;
        var args = new { RunId = runId, LoopStepKey = loopStepKey, Signature = signature };
        try
        {
            return await conn.QuerySingleAsync<(int, int)>(sql, args).ConfigureAwait(false);
        }
        catch (SqlException ex) when (SqlUniqueViolation.Matches(ex))
        {
            return await conn.QuerySingleAsync<(int, int)>(sql, args).ConfigureAwait(false);
        }
    }

    /// <summary>The point reads of one walk round: body rows, then dispatch-ledger rows, of the keys in <c>@Keys</c>.</summary>
    /// <remarks>
    /// <c>@Keys</c> is a Dapper list parameter (one parameter per key, at most <see cref="LoopSettlementWalk.KeyBudget"/>,
    /// well under SQL Server's 2 100), never <c>OPENJSON</c>: this sits on the ForEach path of every run, and
    /// <c>OPENJSON</c> fails on a database below compatibility level 130, which the search index tolerates as an
    /// optional feature but a loop barrier cannot.
    /// </remarks>
    private const string LoopProbeSql = """
        SELECT s.StepKey, s.[Status]
        FROM FlowSteps AS s
        WHERE s.RunId = @RunId AND s.StepKey IN @Keys;

        SELECT d.StepKey
        FROM FlowStepDispatches AS d
        WHERE d.RunId = @RunId AND d.StepKey IN @Keys;
        """;

    /// <summary>Counts settled iterations exactly, with one range read of the loop's rows: the fallback of <see cref="CountSettledIterationsAsync"/> and its verification before a loop is reported settled.</summary>
    /// <remarks>
    /// A clustered-key range seek on <c>(RunId, StepKey LIKE '{loop}.%')</c> — the loop's own rows — grouped by
    /// the iteration segment on the server, so one row travels back. The segment is cut once per row (a
    /// <c>CASE</c> guards every length, because SQL Server may evaluate an expression before the predicate that
    /// would have filtered its row out) and the child compared under a binary collation; the canonical-index
    /// checks (no leading zero, at most nine digits, below the iteration count) run on the groups, not the
    /// rows. Measured at 3.3 ms over 2 000 loop rows and 16 ms over 10 000 (SQL Server 2022 in Docker), about
    /// 1.5–2× one full status read of the same run — since #302 paid only past the walk's key budget and once
    /// when a loop is about to settle, no longer once per iteration settle. "Terminal" is every
    /// status but Running and Pending — the same verdict <c>ParseStepStatus</c> reaches, which reads an
    /// unrecognised status as Failed — so this count and the status map can never disagree.
    /// </remarks>
    private async Task<int> CountSettledIterationsExactAsync(Guid runId, string loopStepKey, int iterations, string[] body)
    {
        await using var conn = new SqlConnection(_connectionString);
        return await conn.ExecuteScalarAsync<int>(
            """
            SELECT COUNT(*) FROM (
                SELECT g.Segment
                FROM FlowSteps AS s
                CROSS APPLY (SELECT CHARINDEX(N'.', s.StepKey, @PrefixLength + 1) AS Dot) AS d
                CROSS APPLY (SELECT SUBSTRING(s.StepKey, @PrefixLength + 1,
                    CASE WHEN d.Dot > @PrefixLength + 1 THEN d.Dot - @PrefixLength - 1 ELSE 0 END) AS Segment) AS g
                WHERE s.RunId = @RunId
                  AND s.StepKey LIKE @Pattern ESCAPE N'\'
                  AND s.[Status] NOT IN (N'Running', N'Pending')
                  AND d.Dot > @PrefixLength + 1
                  AND SUBSTRING(s.StepKey, d.Dot + 1, 256) COLLATE Latin1_General_100_BIN2 IN @Body
                GROUP BY g.Segment
                HAVING COUNT(*) = @BodyCount) AS settled
            WHERE LEN(settled.Segment) BETWEEN 1 AND 9
              AND (LEFT(settled.Segment, 1) <> N'0' OR LEN(settled.Segment) = 1)
              AND settled.Segment NOT LIKE N'%[^0-9]%'
              AND TRY_CAST(settled.Segment AS INT) < @Iterations
            """,
            new
            {
                RunId = runId,
                Pattern = EscapeLikePrefix(loopStepKey) + ".%",
                PrefixLength = loopStepKey.Length + 1,
                Iterations = iterations,
                Body = body,
                BodyCount = body.Length
            }).ConfigureAwait(false);
    }

    /// <summary>Escapes <c>LIKE</c> wildcards in <paramref name="value"/> for an <c>ESCAPE '\'</c> pattern.</summary>
    private static string EscapeLikePrefix(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal)
        .Replace("[", "\\[", StringComparison.Ordinal);

    public async Task<IReadOnlyCollection<string>> GetClaimedStepKeysAsync(Guid runId)
    {
        await using var conn = new SqlConnection(_connectionString);
        var rows = await conn.QueryAsync<string>(
            "SELECT StepKey FROM FlowStepClaims WHERE RunId = @RunId",
            new { RunId = runId });

        return rows.AsList();
    }

    /// <inheritdoc/>
    public async Task<bool> IsStepClaimedAsync(Guid runId, string stepKey)
    {
        // Point lookup on the (RunId, StepKey) primary key. The interface default would fetch every
        // claimed key in the run — one row per executed step, since claims are never released on
        // terminal statuses — to answer a single-key question.
        await using var conn = new SqlConnection(_connectionString);
        var exists = await conn.ExecuteScalarAsync<int?>(
            "SELECT 1 FROM FlowStepClaims WHERE RunId = @RunId AND StepKey = @StepKey",
            new { RunId = runId, StepKey = stepKey });

        return exists is not null;
    }

    public async Task<bool> TryClaimStepAsync(Guid runId, string stepKey)
    {
        await using var conn = new SqlConnection(_connectionString);
        // A bare MERGE is not atomic between its match probe and its INSERT: two concurrent claimers
        // both see "not matched" and the loser throws a PK violation instead of returning false.
        // HOLDLOCK makes the probe take a serializable key-range lock and UPDLOCK takes it in update
        // mode, so the second claimer blocks until the first commits and then matches — the same
        // pattern, and the same deadlock reasoning, as SqlFlowStore.SaveAsync. The catch covers
        // anything that still races through: losing the insert means "already claimed".
        try
        {
            var affected = await conn.ExecuteScalarAsync<int>(
                """
                MERGE FlowStepClaims WITH (HOLDLOCK, UPDLOCK) AS target
                USING (SELECT @RunId AS RunId, @StepKey AS StepKey) AS source
                ON target.RunId = source.RunId AND target.StepKey = source.StepKey
                WHEN NOT MATCHED THEN
                    INSERT (RunId, StepKey, ClaimedAt) VALUES (@RunId, @StepKey, SYSDATETIMEOFFSET());
                SELECT @@ROWCOUNT;
                """,
                new { RunId = runId, StepKey = stepKey });

            return affected > 0;
        }
        catch (SqlException ex) when (SqlUniqueViolation.Matches(ex))
        {
            return false;
        }
    }

    public async Task ReleaseStepClaimAsync(Guid runId, string stepKey)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.ExecuteAsync(
            """
            DELETE FROM FlowStepClaims WHERE RunId = @RunId AND StepKey = @StepKey;
            UPDATE FlowStepLeases SET ExpiresAt = NULL WHERE RunId = @RunId AND StepKey = @StepKey AND ExpiresAt IS NOT NULL;
            """,
            new { RunId = runId, StepKey = stepKey });
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One transaction. The claim insert takes a key-range lock in update mode on the claim (as
    /// <see cref="TryClaimStepAsync"/>); a takeover then locks the lease row (<c>UPDLOCK, HOLDLOCK</c>) BEFORE it
    /// reads the step's status in a separate statement, and <see cref="TryRecordLeasedStepCompleteAsync"/> locks
    /// the same lease row before it writes the status — so a completion that committed first is always seen,
    /// under locking read committed and under RCSI alike. The lease row is upserted on a fresh claim so its fence
    /// keeps rising across attempts (a Pending re-poll or a manual retry deletes the claim, never the lease row).
    /// Expiry is measured on <c>SYSDATETIMEOFFSET()</c>. Starts over when it ends as a deadlock victim: a runtime whose messages are
    /// not delivered again would otherwise never start the step.
    /// </remarks>
    public Task<StepLease?> TryAcquireStepLeaseAsync(Guid runId, string stepKey, string ownerId, TimeSpan duration)
        => SqlDeadlockRetry.RunAsync(() => AcquireStepLeaseAsync(runId, stepKey, ownerId, duration, parkId: null));

    /// <summary>Takes the lease; with <paramref name="parkId"/> only while that is the step's park.</summary>
    private async Task<StepLease?> AcquireStepLeaseAsync(Guid runId, string stepKey, string ownerId, TimeSpan duration, Guid? parkId)
    {
        await using var conn = new SqlConnection(_connectionString);
        try
        {
            var fence = await conn.ExecuteScalarAsync<long?>(
                parkId is null ? AcquireStepLeaseSql : AcquireParkedStepLeaseSql,
                new { RunId = runId, StepKey = stepKey, Owner = ownerId, LeaseMs = LeaseMilliseconds(duration), ParkId = parkId }).ConfigureAwait(false);

            return fence is { } f ? new StepLease(runId, stepKey, f) : null;
        }
        catch (SqlException ex) when (SqlUniqueViolation.Matches(ex))
        {
            // A concurrent claimer won the insert race.
            return null;
        }
    }

    private const string AcquireStepLeaseStatements = """
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;

            DECLARE @Fence BIGINT = NULL;

            INSERT INTO FlowStepClaims (RunId, StepKey, ClaimedAt)
            SELECT @RunId, @StepKey, SYSDATETIMEOFFSET()
            WHERE NOT EXISTS (
                SELECT 1 FROM FlowStepClaims WITH (UPDLOCK, HOLDLOCK)
                WHERE RunId = @RunId AND StepKey = @StepKey);

            IF @@ROWCOUNT = 1
            BEGIN
                MERGE FlowStepLeases WITH (HOLDLOCK, UPDLOCK) AS target
                USING (SELECT @RunId AS RunId, @StepKey AS StepKey) AS source
                ON target.RunId = source.RunId AND target.StepKey = source.StepKey
                WHEN MATCHED THEN
                    UPDATE SET Fence = target.Fence + 1, Owner = @Owner,
                               ExpiresAt = DATEADD(MILLISECOND, @LeaseMs, SYSDATETIMEOFFSET()), RedeliveredAt = NULL
                WHEN NOT MATCHED THEN
                    INSERT (RunId, StepKey, Fence, Owner, ExpiresAt)
                    VALUES (@RunId, @StepKey, 1, @Owner, DATEADD(MILLISECOND, @LeaseMs, SYSDATETIMEOFFSET()));

                SELECT @Fence = Fence FROM FlowStepLeases WHERE RunId = @RunId AND StepKey = @StepKey;
            END
            ELSE
            BEGIN
                DECLARE @Current BIGINT = NULL;
                SELECT @Current = Fence
                FROM FlowStepLeases WITH (UPDLOCK, HOLDLOCK)
                WHERE RunId = @RunId AND StepKey = @StepKey
                  AND ExpiresAt IS NOT NULL AND ExpiresAt < SYSDATETIMEOFFSET();

                IF @Current IS NOT NULL
                   AND NOT EXISTS (
                       SELECT 1 FROM FlowSteps
                       WHERE RunId = @RunId AND StepKey = @StepKey AND Status NOT IN ('Running', 'Pending'))
                BEGIN
                    UPDATE FlowStepLeases
                    SET Fence = @Current + 1, Owner = @Owner,
                        ExpiresAt = DATEADD(MILLISECOND, @LeaseMs, SYSDATETIMEOFFSET()), RedeliveredAt = NULL
                    WHERE RunId = @RunId AND StepKey = @StepKey;
                    SET @Fence = @Current + 1;
                END
            END

            """;

    private const string AcquireStepLeaseSql = AcquireStepLeaseStatements + """
            COMMIT TRANSACTION;
            SELECT @Fence;
            """;

    /// <summary>The same for a message of a park. When the park is another one or gone, nobody has seen the claim.</summary>
    private const string AcquireParkedStepLeaseSql = AcquireStepLeaseStatements + $"""
            IF @Fence IS NOT NULL AND NOT {IsParkedAsSql}
                SET @Fence = NULL;
            IF @Fence IS NULL ROLLBACK TRANSACTION ELSE COMMIT TRANSACTION;
            SELECT @Fence;
            """;

    /// <inheritdoc/>
    /// <remarks>One round trip: one fenced <c>UPDATE … OUTPUT</c> per lease, in batches below the parameter limit.</remarks>
    public async Task<IReadOnlyList<StepLease>> RenewStepLeasesAsync(IReadOnlyList<StepLease> leases, TimeSpan duration)
    {
        if (leases.Count == 0)
        {
            return [];
        }

        var renewed = new List<StepLease>(leases.Count);
        await using var conn = new SqlConnection(_connectionString);
        const int perBatch = 500;   // 3 parameters each, well below SQL Server's 2100
        var sql = new System.Text.StringBuilder(Math.Min(perBatch, leases.Count) * 200);
        for (var start = 0; start < leases.Count; start += perBatch)
        {
            var count = Math.Min(perBatch, leases.Count - start);
            sql.Clear();
            var parameters = new DynamicParameters();
            parameters.Add("LeaseMs", LeaseMilliseconds(duration));
            sql.Append("DECLARE @Renewed TABLE (RunId UNIQUEIDENTIFIER, StepKey NVARCHAR(256), Fence BIGINT);\n");
            for (var i = 0; i < count; i++)
            {
                var lease = leases[start + i];
                parameters.Add($"r{i}", lease.RunId);
                parameters.Add($"k{i}", lease.StepKey);
                parameters.Add($"f{i}", lease.Fence);
                sql.Append("UPDATE FlowStepLeases SET ExpiresAt = DATEADD(MILLISECOND, @LeaseMs, SYSDATETIMEOFFSET()) ")
                   .Append("OUTPUT inserted.RunId, inserted.StepKey, inserted.Fence INTO @Renewed ")
                   .Append($"WHERE RunId = @r{i} AND StepKey = @k{i} AND Fence = @f{i} AND ExpiresAt IS NOT NULL;\n");
            }

            sql.Append("SELECT RunId, StepKey, Fence FROM @Renewed;");
            var rows = await conn.QueryAsync<(Guid RunId, string StepKey, long Fence)>(sql.ToString(), parameters).ConfigureAwait(false);
            foreach (var (runId, stepKey, fence) in rows)
            {
                renewed.Add(new StepLease(runId, stepKey, fence));
            }
        }

        return renewed;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One transaction: the claim is deleted only while the lease row still carries this fence; the lease row is
    /// kept (its expiry cleared) so the next attempt's fence is higher.
    /// </remarks>
    public async Task<bool> ReleaseStepLeaseAsync(StepLease lease)
    {
        await using var conn = new SqlConnection(_connectionString);
        var won = await conn.ExecuteScalarAsync<int>(
            """
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;

            UPDATE FlowStepLeases
            SET ExpiresAt = NULL
            WHERE RunId = @RunId AND StepKey = @StepKey AND Fence = @Fence;

            DECLARE @Won INT = @@ROWCOUNT;
            IF @Won > 0
                DELETE FROM FlowStepClaims WHERE RunId = @RunId AND StepKey = @StepKey;

            COMMIT TRANSACTION;
            SELECT @Won;
            """,
            new { lease.RunId, lease.StepKey, lease.Fence }).ConfigureAwait(false);
        return won > 0;
    }

    /// <inheritdoc/>
    public async Task<bool> PinStepLeaseAsync(StepLease lease)
    {
        await using var conn = new SqlConnection(_connectionString);
        var rows = await conn.ExecuteAsync(
            "UPDATE FlowStepLeases SET ExpiresAt = NULL WHERE RunId = @RunId AND StepKey = @StepKey AND Fence = @Fence",
            new { lease.RunId, lease.StepKey, lease.Fence }).ConfigureAwait(false);
        return rows > 0;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One transaction: the lease row is locked first (the takeover in <see cref="TryAcquireStepLeaseAsync"/> locks
    /// it too, so the two serialise), the fence and the claim are checked, then the same writes as
    /// <see cref="RecordStepCompleteAsync"/>. A terminal status clears the lease's expiry, which makes the claim
    /// permanent and drops the row from the live-lease index. The token index write, when on, follows the
    /// commit, as in <see cref="TryCompleteRunningStepAsync"/>. Repeated when SQL Server breaks it off, as
    /// <see cref="RecordStepCompleteAsync"/>; the fence is checked anew each time.
    /// </remarks>
    public async Task<bool> TryRecordLeasedStepCompleteAsync(StepLease lease, string status, string? outputJson, string? errorMessage)
    {
        var tokens = _tokenIndex?.TokenizeStep(lease.StepKey, errorMessage, outputJson);
        var parameters = new
        {
            lease.RunId,
            lease.StepKey,
            lease.Fence,
            Status = status,
            OutputJson = outputJson,
            ErrorMessage = errorMessage,
            Terminal = status is not (nameof(StepStatus.Running) or nameof(StepStatus.Pending)),
            SearchTokens = tokens,
        };

        var sql = tokens is null ? RecordLeasedStepCompleteSql + "SELECT @Won;" : RecordLeasedStepCompleteSql + """
                IF @Won > 0
                BEGIN
                """ + SqlServerRunSearchTokenIndex.InsertTokensOfRunSql + """

                END

                SELECT @Won;
                """;
        var won = await SqlDeadlockRetry.RunAsync(async () =>
        {
            await using var conn = new SqlConnection(_connectionString);
            return await conn.ExecuteScalarAsync<int>(sql, parameters).ConfigureAwait(false);
        }).ConfigureAwait(false);

        if (won > 0 && _externalIndex is { } index)
        {
            var document = new StepSearchDocument(lease.RunId, lease.StepKey, status, errorMessage, outputJson);
            await IndexBestEffortAsync(() => index.IndexStepAsync(document, CancellationToken.None)).ConfigureAwait(false);
        }

        return won > 0;
    }

    private const string RecordLeasedStepCompleteSql = """
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;

            DECLARE @Won INT = 0;
            SELECT @Won = 1
            FROM FlowStepLeases WITH (UPDLOCK, HOLDLOCK)
            WHERE RunId = @RunId AND StepKey = @StepKey AND Fence = @Fence
              AND EXISTS (SELECT 1 FROM FlowStepClaims WHERE RunId = @RunId AND StepKey = @StepKey);

            IF @Won > 0
            BEGIN
                UPDATE FlowSteps
                SET Status = @Status, OutputJson = @OutputJson, ErrorMessage = @ErrorMessage, CompletedAt = SYSDATETIMEOFFSET()
                WHERE RunId = @RunId AND StepKey = @StepKey;

                UPDATE attempts
                SET Status = @Status, OutputJson = @OutputJson, ErrorMessage = @ErrorMessage, CompletedAt = SYSDATETIMEOFFSET()
                FROM FlowStepAttempts AS attempts
                INNER JOIN (
                    SELECT TOP (1) RunId, StepKey, AttemptNo
                    FROM FlowStepAttempts
                    WHERE RunId = @RunId AND StepKey = @StepKey
                    ORDER BY AttemptNo DESC
                ) AS latest
                    ON latest.RunId = attempts.RunId
                   AND latest.StepKey = attempts.StepKey
                   AND latest.AttemptNo = attempts.AttemptNo;

                IF @Terminal = 1
                    UPDATE FlowStepLeases SET ExpiresAt = NULL WHERE RunId = @RunId AND StepKey = @StepKey;
            END

            COMMIT TRANSACTION;

            """;

    /// <inheritdoc/>
    /// <remarks>
    /// One statement: <c>UPDATE TOP … OUTPUT</c> selects and stamps the rows atomically, and <c>READPAST</c> makes a
    /// concurrent sweep on another replica skip rows this one holds. The candidate scan is served by the filtered
    /// index <c>IX_FlowStepLeases_Live</c>, so its cost follows the number of steps executing, not the history.
    /// </remarks>
    public Task<IReadOnlyList<ExpiredStepLease>> LeaseExpiredStepLeasesAsync(TimeSpan redeliveryBackoff, int maxCount)
        => LeaseExpiredStepLeasesOfAsync(flowIds: null, redeliveryBackoff, maxCount);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ExpiredStepLease>> LeaseExpiredStepLeasesAsync(IReadOnlyCollection<Guid> registeredFlowIds, TimeSpan redeliveryBackoff, int maxCount)
    {
        var expired = new List<ExpiredStepLease>();
        foreach (var chunk in registeredFlowIds.Chunk(FlowIdsPerStatement))
        {
            expired.AddRange(await LeaseExpiredStepLeasesOfAsync(chunk, redeliveryBackoff, maxCount - expired.Count).ConfigureAwait(false));
        }

        return expired;
    }

    /// <summary>Ends the condition of a sweep that is only for the flows of its host.</summary>
    private const string OfTheseFlowsSql = " AND r.FlowId IN @FlowIds";

    private const string LeaseExpiredStepLeasesSql = """
            UPDATE TOP (@MaxCount) l
            SET l.RedeliveredAt = SYSDATETIMEOFFSET()
            OUTPUT inserted.RunId, r.FlowId, inserted.StepKey
            FROM FlowStepLeases AS l WITH (ROWLOCK, READPAST, INDEX(IX_FlowStepLeases_Live))
            INNER JOIN FlowRuns AS r ON r.Id = l.RunId
            WHERE l.ExpiresAt IS NOT NULL
              AND l.ExpiresAt < SYSDATETIMEOFFSET()
              AND (l.RedeliveredAt IS NULL OR l.RedeliveredAt <= DATEADD(MILLISECOND, -@BackoffMs, SYSDATETIMEOFFSET()))
              AND r.Status = 'Running'
              AND EXISTS (
                  SELECT 1 FROM FlowStepClaims AS c
                  WHERE c.RunId = l.RunId AND c.StepKey = l.StepKey)
              AND NOT EXISTS (SELECT 1 FROM FlowStepParks AS p WHERE p.RunId = l.RunId AND p.StepKey = l.StepKey)
              AND NOT EXISTS (
                  SELECT 1 FROM FlowSteps AS s
                  WHERE s.RunId = l.RunId AND s.StepKey = l.StepKey AND s.Status NOT IN ('Running', 'Pending'))
            """;

    private async Task<IReadOnlyList<ExpiredStepLease>> LeaseExpiredStepLeasesOfAsync(Guid[]? flowIds, TimeSpan redeliveryBackoff, int maxCount)
    {
        if (maxCount <= 0)
        {
            return [];
        }

        await using var conn = new SqlConnection(_connectionString);
        var rows = await conn.QueryAsync<(Guid RunId, Guid FlowId, string StepKey)>(
            LeaseExpiredStepLeasesSql + (flowIds is null ? "" : OfTheseFlowsSql) + FromTheIndexSql,
            new { MaxCount = maxCount, BackoffMs = LeaseMilliseconds(redeliveryBackoff), FlowIds = flowIds ?? [] }).ConfigureAwait(false);

        var expired = new List<ExpiredStepLease>();
        foreach (var (runId, flowId, stepKey) in rows)
        {
            expired.Add(new ExpiredStepLease(runId, flowId, stepKey));
        }

        return expired;
    }

    private static int LeaseMilliseconds(TimeSpan value) => (int)Math.Clamp(value.TotalMilliseconds, 0, int.MaxValue);

    /// <inheritdoc/>
    /// <remarks>Starts over when it ends as a deadlock victim: startup recovery would leave out the run otherwise, until the next start.</remarks>
    public Task<IReadOnlyList<string>> ReleaseOrphanedClaimsAsync(Guid runId, TimeSpan minimumAge)
        => SqlDeadlockRetry.RunAsync(() => ReleaseOrphanedClaimsOnceAsync(runId, minimumAge));

    private async Task<IReadOnlyList<string>> ReleaseOrphanedClaimsOnceAsync(Guid runId, TimeSpan minimumAge)
    {
        await using var conn = new SqlConnection(_connectionString);

        // The age is measured on SYSDATETIMEOFFSET(), the clock that stamped ClaimedAt. UPDLOCK, HOLDLOCK
        // on the status probe takes a key-range lock, so a first status write racing this statement
        // either commits first (the claim is kept) or waits until this transaction is done. Claims and
        // ledger rows are removed in one transaction, so a crash cannot leave "no claim, ledger row".
        var ageMs = (int)Math.Clamp(minimumAge.TotalMilliseconds, 0, int.MaxValue);
        var keys = await conn.QueryAsync<string>(
            """
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;

            DECLARE @Released TABLE (StepKey NVARCHAR(256) COLLATE DATABASE_DEFAULT NOT NULL PRIMARY KEY);

            DELETE c
            OUTPUT deleted.StepKey INTO @Released (StepKey)
            FROM FlowStepClaims AS c
            WHERE c.RunId = @RunId
              AND c.ClaimedAt <= DATEADD(MILLISECOND, -@AgeMs, SYSDATETIMEOFFSET())
              AND NOT EXISTS (
                  SELECT 1 FROM FlowSteps AS s WITH (UPDLOCK, HOLDLOCK)
                  WHERE s.RunId = c.RunId AND s.StepKey = c.StepKey);

            DELETE d
            FROM FlowStepDispatches AS d
            INNER JOIN @Released AS r ON r.StepKey = d.StepKey
            WHERE d.RunId = @RunId
              AND NOT EXISTS (SELECT 1 FROM FlowStepParks AS p WHERE p.RunId = d.RunId AND p.StepKey = d.StepKey);

            UPDATE l SET ExpiresAt = NULL
            FROM FlowStepLeases AS l
            INNER JOIN @Released AS r ON r.StepKey = l.StepKey
            WHERE l.RunId = @RunId;

            COMMIT TRANSACTION;

            SELECT StepKey FROM @Released;
            """,
            new { RunId = runId, AgeMs = ageMs }).ConfigureAwait(false);

        return keys.AsList();
    }

    public async Task RecordSkippedStepAsync(Guid runId, string stepKey, string stepType, string? reason)
    {
        await RecordSkippedStepAsync(runId, stepKey, stepType, reason, evaluationTraceJson: null).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One round trip and one transaction (RFC 2.0 P-1(b)). The engine claims the step first and then
    /// calls this; before 2.0 the skip was a start write, a completion write and a trace write in up to
    /// three transactions, and a crash between them left a claim with no <c>Skipped</c> row, which the
    /// completion gate reads as in-flight work for ever.
    /// </remarks>
    public async Task RecordSkippedStepAsync(Guid runId, string stepKey, string stepType, string? reason, string? evaluationTraceJson)
    {
        await using var conn = new SqlConnection(_connectionString);
        var trace = string.IsNullOrEmpty(evaluationTraceJson) ? null : evaluationTraceJson;
        var tokens = _tokenIndex?.TokenizeStep(stepKey, reason, null);
        var parameters = new { RunId = runId, StepKey = stepKey, StepType = stepType, Reason = reason, EvaluationTraceJson = trace, SearchTokens = tokens };
        if (tokens is null)
        {
            await conn.ExecuteAsync(RecordSkippedStepSql, parameters).ConfigureAwait(false);
        }
        else
        {
            // Same round trip; the token insert is its own best-effort statement after the commit.
            await conn.ExecuteAsync(RecordSkippedStepSql + """

                DECLARE @SearchStartedAt DATETIMEOFFSET = (SELECT StartedAt FROM FlowRuns WHERE Id = @RunId);
                DECLARE @SearchRunId UNIQUEIDENTIFIER = @RunId;
                """ + SqlServerRunSearchTokenIndex.InsertTokensSql, parameters).ConfigureAwait(false);
        }

        if (_externalIndex is { } index)
        {
            var document = new StepSearchDocument(runId, stepKey, StepStatus.Skipped.ToString(), reason, null);
            await IndexBestEffortAsync(() => index.IndexStepAsync(document, CancellationToken.None)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The skip as one transaction: a new attempt row born <c>Skipped</c>, and the step row upserted to
    /// <c>Skipped</c> — the same rows the old start + complete + trace sequence produced. The attempt
    /// number is allocated under <c>UPDLOCK, HOLDLOCK</c>, as in <see cref="RecordStepStartAsync(Guid, string, string, string?, string?, string?)"/>.
    /// A <see langword="null"/> trace keeps the step row's previous trace, as the old sequence did.
    /// </summary>
    private const string RecordSkippedStepSql = """
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;

            DECLARE @AttemptNo INT;
            SELECT @AttemptNo = ISNULL(MAX(AttemptNo), 0) + 1
            FROM FlowStepAttempts WITH (UPDLOCK, HOLDLOCK)
            WHERE RunId = @RunId AND StepKey = @StepKey;

            INSERT INTO FlowStepAttempts (RunId, StepKey, AttemptNo, StepType, Status, ErrorMessage, EvaluationTraceJson, StartedAt, CompletedAt)
            VALUES (@RunId, @StepKey, @AttemptNo, @StepType, 'Skipped', @Reason, @EvaluationTraceJson, SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET());

            MERGE FlowSteps WITH (HOLDLOCK, UPDLOCK) AS target
            USING (SELECT @RunId AS RunId, @StepKey AS StepKey) AS source
            ON target.RunId = source.RunId AND target.StepKey = source.StepKey
            WHEN MATCHED THEN
                UPDATE SET
                    StepType = @StepType,
                    InputJson = NULL,
                    OutputJson = NULL,
                    ErrorMessage = @Reason,
                    JobId = NULL,
                    Status = 'Skipped',
                    StartedAt = SYSDATETIMEOFFSET(),
                    CompletedAt = SYSDATETIMEOFFSET(),
                    EvaluationTraceJson = ISNULL(@EvaluationTraceJson, target.EvaluationTraceJson)
            WHEN NOT MATCHED THEN
                INSERT (RunId, StepKey, StepType, Status, ErrorMessage, EvaluationTraceJson, StartedAt, CompletedAt)
                VALUES (@RunId, @StepKey, @StepType, 'Skipped', @Reason, @EvaluationTraceJson, SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET());

            COMMIT TRANSACTION;
            """;

    /// <inheritdoc/>
    /// <remarks>
    /// One round trip and one transaction: the claim with its key-range lock, as in <see cref="TryClaimStepAsync"/>, then the
    /// checks, then the rows <see cref="RecordSkippedStepAsync(Guid, string, string, string?, string?)"/> writes. A refusal rolls
    /// the claim back; a worker waiting for it then gets it. The claim comes before the step's rows, the order in which
    /// <see cref="ReleaseOrphanedClaimsAsync"/> locks them.
    /// </remarks>
    public async Task<bool> TryRecordSkippedStepAsync(StepSkip skip)
    {
        var tokens = _tokenIndex?.TokenizeStep(skip.StepKey, skip.Reason, null);
        var sql = tokens is null ? TryRecordSkippedStepSql + "SELECT @Recorded;" : TryRecordSkippedStepSql + """
                IF @Recorded = 1
                BEGIN
                """ + SqlServerRunSearchTokenIndex.InsertTokensOfRunSql + """

                END

                SELECT @Recorded;
                """;
        var parameters = new
        {
            skip.RunId,
            skip.StepKey,
            skip.StepType,
            skip.Reason,
            EvaluationTraceJson = string.IsNullOrEmpty(skip.EvaluationTraceJson) ? null : skip.EvaluationTraceJson,
            PrerequisiteKey = skip.RuledOutBy?.StepKey,
            PrerequisiteStatus = skip.RuledOutBy?.Status.ToString(),
            TakeOver = skip.TakesOverAbandonedClaim,
            SearchTokens = tokens
        };
        var recorded = await SqlDeadlockRetry.RunAsync(async () =>
        {
            await using var conn = new SqlConnection(_connectionString);
            return await conn.ExecuteScalarAsync<int>(sql, parameters).ConfigureAwait(false);
        }).ConfigureAwait(false);

        if (recorded > 0 && _externalIndex is { } index)
        {
            var document = new StepSearchDocument(skip.RunId, skip.StepKey, StepStatus.Skipped.ToString(), skip.Reason, null);
            await IndexBestEffortAsync(() => index.IndexStepAsync(document, CancellationToken.None)).ConfigureAwait(false);
        }

        return recorded > 0;
    }

    private const string TryRecordSkippedStepSql = $"""
            {SqlDeadlockRetry.PriorityLow}
            SET XACT_ABORT ON;
            DECLARE @Recorded INT = 0;
            BEGIN TRANSACTION;

            {SkipRunLockSql}
            INSERT INTO FlowStepClaims (RunId, StepKey, ClaimedAt)
            SELECT @RunId, @StepKey, SYSDATETIMEOFFSET()
            WHERE NOT EXISTS (
                SELECT 1 FROM FlowStepClaims WITH (UPDLOCK, HOLDLOCK)
                WHERE RunId = @RunId AND StepKey = @StepKey);
            SET @Recorded = @@ROWCOUNT;

            IF @Recorded = 0 AND @TakeOver = 1
               AND NOT EXISTS (SELECT 1 FROM FlowStepDispatches WHERE RunId = @RunId AND StepKey = @StepKey)
               AND NOT EXISTS (
                   SELECT 1 FROM FlowStepLeases WITH (UPDLOCK, HOLDLOCK)
                   WHERE RunId = @RunId AND StepKey = @StepKey AND ExpiresAt >= SYSDATETIMEOFFSET())
            BEGIN
                -- The worker that held an expired lease may only be slow: it must not record an outcome over the skip.
                UPDATE FlowStepLeases SET Fence = Fence + 1, ExpiresAt = NULL
                WHERE RunId = @RunId AND StepKey = @StepKey AND ExpiresAt IS NOT NULL;
                SET @Recorded = 1;
            END

            DECLARE @AttemptNo INT;
            IF @Recorded = 1
                SELECT @AttemptNo = ISNULL(MAX(AttemptNo), 0) + 1
                FROM FlowStepAttempts WITH (UPDLOCK, HOLDLOCK)
                WHERE RunId = @RunId AND StepKey = @StepKey;

            IF @Recorded = 1
               AND NOT EXISTS (SELECT 1 FROM FlowSteps WITH (UPDLOCK, HOLDLOCK) WHERE RunId = @RunId AND StepKey = @StepKey)
               AND (@PrerequisiteKey IS NULL OR EXISTS (
                   SELECT 1 FROM FlowSteps
                   WHERE RunId = @RunId AND StepKey = @PrerequisiteKey AND Status = @PrerequisiteStatus))
            BEGIN
                INSERT INTO FlowStepAttempts (RunId, StepKey, AttemptNo, StepType, Status, ErrorMessage, EvaluationTraceJson, StartedAt, CompletedAt)
                VALUES (@RunId, @StepKey, @AttemptNo, @StepType, 'Skipped', @Reason, @EvaluationTraceJson, SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET());

                INSERT INTO FlowSteps (RunId, StepKey, StepType, Status, ErrorMessage, EvaluationTraceJson, StartedAt, CompletedAt)
                VALUES (@RunId, @StepKey, @StepType, 'Skipped', @Reason, @EvaluationTraceJson, SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET());

                COMMIT TRANSACTION;
            END
            ELSE
            BEGIN
                SET @Recorded = 0;
                ROLLBACK TRANSACTION;
            END

            """;

    public async Task<string?> GetRunStatusAsync(Guid runId)
    {
        await using var conn = new SqlConnection(_connectionString);
        return await conn.ExecuteScalarAsync<string?>(
            "SELECT Status FROM FlowRuns WHERE Id = @Id",
            new { Id = runId });
    }

    public async Task ConfigureRunAsync(Guid runId, Guid flowId, string triggerKey, string? idempotencyKey, DateTimeOffset? timeoutAtUtc)
    {
        await using var conn = new SqlConnection(_connectionString);
        // HOLDLOCK, UPDLOCK: see SqlFlowStore.SaveAsync — keeps a concurrent first configure of one run
        // from racing past the match probe into a PK violation.
        await conn.ExecuteAsync(
            """
            MERGE FlowRunControls WITH (HOLDLOCK, UPDLOCK) AS target
            USING (SELECT @RunId AS RunId) AS source
            ON target.RunId = source.RunId
            WHEN MATCHED THEN
                UPDATE SET
                    FlowId = @FlowId,
                    TriggerKey = @TriggerKey,
                    IdempotencyKey = @IdempotencyKey,
                    TimeoutAtUtc = @TimeoutAtUtc
            WHEN NOT MATCHED THEN
                INSERT (RunId, FlowId, TriggerKey, IdempotencyKey, TimeoutAtUtc, CancelRequested)
                VALUES (@RunId, @FlowId, @TriggerKey, @IdempotencyKey, @TimeoutAtUtc, 0);
            """,
            new
            {
                RunId = runId,
                FlowId = flowId,
                TriggerKey = triggerKey,
                IdempotencyKey = IdempotencyKeyStorage.ToStorageForm(idempotencyKey),
                TimeoutAtUtc = timeoutAtUtc
            });
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<DueRun>?> GetRunsDueToEndAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await using var conn = new SqlConnection(_connectionString);

        // O(active runs), without their rows: the status index has the ids, and only the runs that are to end are looked up for their flow.
        var rows = await conn.QueryAsync<DueRun>(new CommandDefinition(
            """
            SELECT r.Id AS RunId, r.FlowId
            FROM FlowRuns r
            JOIN FlowRunControls c ON c.RunId = r.Id
            WHERE r.Status = 'Running' AND (c.CancelRequested = 1 OR c.TimedOutAtUtc IS NOT NULL OR c.TimeoutAtUtc <= @Now)
            """,
            new { Now = now },
            cancellationToken: cancellationToken)).ConfigureAwait(false);
        return rows.AsList();
    }

    public async Task<FlowRunControlRecord?> GetRunControlAsync(Guid runId)
    {
        await using var conn = new SqlConnection(_connectionString);
        return await conn.QuerySingleOrDefaultAsync<FlowRunControlRecord>(
            """
            SELECT
                RunId,
                FlowId,
                TriggerKey,
                IdempotencyKey,
                TimeoutAtUtc,
                CancelRequested,
                CancelReason,
                CancelRequestedAtUtc,
                TimedOutAtUtc
            FROM FlowRunControls
            WHERE RunId = @RunId
            """,
            new { RunId = runId });
    }

    public async Task<bool> RequestCancelAsync(Guid runId, string? reason)
    {
        await using var conn = new SqlConnection(_connectionString);
        var affected = await conn.ExecuteAsync(
            """
            UPDATE FlowRunControls
            SET CancelRequested = 1,
                CancelReason = @Reason,
                CancelRequestedAtUtc = COALESCE(CancelRequestedAtUtc, SYSDATETIMEOFFSET())
            WHERE RunId = @RunId
              AND CancelRequested = 0
            """,
            new { RunId = runId, Reason = reason });

        return affected > 0;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Does not apply to a run whose cancel was already requested: a user cancel that landed between the
    /// caller's deadline check and this write wins, so the run stays <c>Cancelled</c> and a later retry's
    /// <see cref="ExtendDeadlineAsync"/> cannot clear it (it only un-latches timeout-induced cancels).
    /// </remarks>
    public async Task<bool> MarkTimedOutAsync(Guid runId, string? reason)
    {
        await using var conn = new SqlConnection(_connectionString);
        var affected = await conn.ExecuteAsync(
            """
            UPDATE FlowRunControls
            SET TimedOutAtUtc = SYSDATETIMEOFFSET(),
                CancelRequested = 1,
                CancelReason = COALESCE(@Reason, CancelReason, 'Run timed out.'),
                CancelRequestedAtUtc = COALESCE(CancelRequestedAtUtc, SYSDATETIMEOFFSET())
            WHERE RunId = @RunId
              AND TimedOutAtUtc IS NULL
              AND CancelRequested = 0
            """,
            new { RunId = runId, Reason = reason });

        return affected > 0;
    }

    /// <inheritdoc/>
    public async Task<bool> ExtendDeadlineAsync(Guid runId, DateTimeOffset? newTimeoutAtUtc)
    {
        await using var conn = new SqlConnection(_connectionString);
        // Every SET expression reads the pre-update row, so the CASEs evaluate the OLD TimedOutAtUtc:
        // un-latch the cancel fields only when the termination was timeout-induced, preserving a
        // genuine user cancellation. TimedOutAtUtc is cleared unconditionally.
        var affected = await conn.ExecuteAsync(
            """
            UPDATE FlowRunControls
            SET TimeoutAtUtc = @NewTimeoutAtUtc,
                CancelRequested      = CASE WHEN TimedOutAtUtc IS NOT NULL THEN 0    ELSE CancelRequested END,
                CancelReason         = CASE WHEN TimedOutAtUtc IS NOT NULL THEN NULL ELSE CancelReason END,
                CancelRequestedAtUtc = CASE WHEN TimedOutAtUtc IS NOT NULL THEN NULL ELSE CancelRequestedAtUtc END,
                TimedOutAtUtc        = NULL
            WHERE RunId = @RunId
            """,
            new { RunId = runId, NewTimeoutAtUtc = newTimeoutAtUtc });

        return affected > 0;
    }

    public async Task<Guid?> FindRunIdByIdempotencyKeyAsync(Guid flowId, string triggerKey, string idempotencyKey)
    {
        await using var conn = new SqlConnection(_connectionString);
        var normalizedTriggerKey = triggerKey.Trim().ToLowerInvariant();
        var normalizedIdempotencyKey = IdempotencyKeyStorage.Normalize(idempotencyKey);

        var runId = await conn.ExecuteScalarAsync<Guid?>(
            """
            SELECT RunId
            FROM FlowIdempotencyKeys
            WHERE FlowId = @FlowId
              AND TriggerKey = @TriggerKey
              AND IdempotencyKey = @IdempotencyKey
            """,
            new
            {
                FlowId = flowId,
                TriggerKey = normalizedTriggerKey,
                IdempotencyKey = normalizedIdempotencyKey
            });

        return runId;
    }

    /// <inheritdoc/>
    public async Task<bool> ReleaseIdempotencyKeyAsync(Guid flowId, string triggerKey, string idempotencyKey, Guid runId)
    {
        await using var conn = new SqlConnection(_connectionString);
        var affected = await conn.ExecuteAsync(
            """
            DELETE FROM FlowIdempotencyKeys
            WHERE FlowId = @FlowId
              AND TriggerKey = @TriggerKey
              AND IdempotencyKey = @IdempotencyKey
              AND RunId = @RunId
            """,
            new
            {
                FlowId = flowId,
                TriggerKey = triggerKey.Trim().ToLowerInvariant(),
                // Same storage form as registration: keys over 256 characters are stored as a digest.
                IdempotencyKey = IdempotencyKeyStorage.Normalize(idempotencyKey),
                RunId = runId
            });

        return affected > 0;
    }

    public async Task<bool> TryRegisterIdempotencyKeyAsync(Guid flowId, string triggerKey, string idempotencyKey, Guid runId)
    {
        await using var conn = new SqlConnection(_connectionString);
        var normalizedTriggerKey = triggerKey.Trim().ToLowerInvariant();
        var normalizedIdempotencyKey = IdempotencyKeyStorage.Normalize(idempotencyKey);

        // Same race and the same fix as TryClaimStepAsync: HOLDLOCK + UPDLOCK serialise concurrent
        // registrations of one key, and a duplicate-key error still means "someone else won".
        try
        {
            var affected = await conn.ExecuteScalarAsync<int>(
                """
                MERGE FlowIdempotencyKeys WITH (HOLDLOCK, UPDLOCK) AS target
                USING (
                    SELECT @FlowId AS FlowId, @TriggerKey AS TriggerKey, @IdempotencyKey AS IdempotencyKey
                ) AS source
                ON target.FlowId = source.FlowId
                   AND target.TriggerKey = source.TriggerKey
                   AND target.IdempotencyKey = source.IdempotencyKey
                WHEN NOT MATCHED THEN
                    INSERT (FlowId, TriggerKey, IdempotencyKey, RunId, CreatedAtUtc)
                    VALUES (@FlowId, @TriggerKey, @IdempotencyKey, @RunId, SYSDATETIMEOFFSET());
                SELECT @@ROWCOUNT;
                """,
                new
                {
                    FlowId = flowId,
                    TriggerKey = normalizedTriggerKey,
                    IdempotencyKey = normalizedIdempotencyKey,
                    RunId = runId
                });

            return affected > 0;
        }
        catch (SqlException ex) when (SqlUniqueViolation.Matches(ex))
        {
            return false;
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// One batch. An unlocked probe (the same predicate, read without locks) answers the common case — a
    /// duplicate of a fresh reservation, or of a run that started work however old — without a transaction or
    /// a range lock; webhook providers re-deliver for days, so late duplicates of live runs are routine. Only a
    /// reservation the probe sees as stale and unstarted enters the transaction, where one <c>UPDATE</c>
    /// re-checks the whole
    /// predicate: owner, age on <c>SYSDATETIMEOFFSET()</c> (the clock that stamped <c>CreatedAtUtc</c>), and no
    /// <c>FlowStepDispatches</c> / <c>FlowSteps</c> row for the stale run.
    /// </para>
    /// <para>
    /// Locks: <c>UPDLOCK, HOLDLOCK</c> on the key row serialises concurrent takeovers (the second re-evaluates
    /// after the first commits, sees the new owner and matches nothing). <c>HOLDLOCK</c> on the two
    /// <c>NOT EXISTS</c> probes takes key-range locks on the stale run's prefix of both clustered primary keys
    /// (<c>RunId, StepKey</c>), so a slow original trigger cannot insert its first ledger or step row between
    /// the probe and the commit; such an insert waits and lands after the cancel latch, which this transaction
    /// sets, so the step it dispatches is skipped by the termination gate.
    /// </para>
    /// </remarks>
    public async Task<Guid?> TryTakeOverStaleIdempotencyKeyAsync(
        Guid flowId,
        string triggerKey,
        string idempotencyKey,
        Guid staleRunId,
        Guid newRunId,
        TimeSpan reservationTimeout)
    {
        await using var conn = new SqlConnection(_connectionString);
        return await conn.ExecuteScalarAsync<Guid?>(
            """
            SET XACT_ABORT ON;

            DECLARE @Owner UNIQUEIDENTIFIER = NULL;
            DECLARE @Candidate BIT = 0;

            SELECT @Owner = RunId,
                   @Candidate = CASE
                       WHEN RunId = @StaleRunId
                        AND DATEDIFF_BIG(MILLISECOND, CreatedAtUtc, SYSDATETIMEOFFSET()) >= @TimeoutMs
                        AND NOT EXISTS (SELECT 1 FROM FlowStepDispatches WHERE RunId = @StaleRunId)
                        AND NOT EXISTS (SELECT 1 FROM FlowSteps WHERE RunId = @StaleRunId)
                       THEN 1 ELSE 0 END
            FROM FlowIdempotencyKeys
            WHERE FlowId = @FlowId
              AND TriggerKey = @TriggerKey
              AND IdempotencyKey = @IdempotencyKey;

            IF @Candidate = 1
            BEGIN
                BEGIN TRANSACTION;

                UPDATE k
                SET RunId = @NewRunId,
                    CreatedAtUtc = SYSDATETIMEOFFSET()
                FROM FlowIdempotencyKeys AS k WITH (UPDLOCK, HOLDLOCK)
                WHERE k.FlowId = @FlowId
                  AND k.TriggerKey = @TriggerKey
                  AND k.IdempotencyKey = @IdempotencyKey
                  AND k.RunId = @StaleRunId
                  AND DATEDIFF_BIG(MILLISECOND, k.CreatedAtUtc, SYSDATETIMEOFFSET()) >= @TimeoutMs
                  AND NOT EXISTS (SELECT 1 FROM FlowStepDispatches AS d WITH (HOLDLOCK) WHERE d.RunId = @StaleRunId)
                  AND NOT EXISTS (SELECT 1 FROM FlowSteps AS s WITH (HOLDLOCK) WHERE s.RunId = @StaleRunId);

                IF @@ROWCOUNT > 0
                BEGIN
                    MERGE FlowRunControls WITH (HOLDLOCK, UPDLOCK) AS target
                    USING (SELECT @StaleRunId AS RunId) AS source
                    ON target.RunId = source.RunId
                    WHEN MATCHED THEN
                        UPDATE SET
                            CancelRequested = 1,
                            CancelReason = CASE WHEN target.CancelRequested = 1 THEN target.CancelReason ELSE @Reason END,
                            CancelRequestedAtUtc = COALESCE(target.CancelRequestedAtUtc, SYSDATETIMEOFFSET())
                    WHEN NOT MATCHED THEN
                        INSERT (RunId, FlowId, TriggerKey, IdempotencyKey, TimeoutAtUtc, CancelRequested, CancelReason, CancelRequestedAtUtc)
                        VALUES (@StaleRunId, @FlowId, @ControlTriggerKey, @ControlIdempotencyKey, NULL, 1, @Reason, SYSDATETIMEOFFSET());
                END

                -- Read the owner under the transaction: ours when the UPDATE matched, otherwise whoever
                -- committed a takeover first (our UPDATE waited on its lock).
                SET @Owner = (
                    SELECT RunId
                    FROM FlowIdempotencyKeys
                    WHERE FlowId = @FlowId
                      AND TriggerKey = @TriggerKey
                      AND IdempotencyKey = @IdempotencyKey);

                COMMIT TRANSACTION;
            END

            SELECT @Owner;
            """,
            new
            {
                FlowId = flowId,
                TriggerKey = triggerKey.Trim().ToLowerInvariant(),
                IdempotencyKey = IdempotencyKeyStorage.Normalize(idempotencyKey),
                StaleRunId = staleRunId,
                NewRunId = newRunId,
                TimeoutMs = (long)reservationTimeout.TotalMilliseconds,
                Reason = IdempotencyKeyStorage.TakenOverCancelReason(newRunId),
                // The control record keeps the caller's spelling, like ConfigureRunAsync.
                ControlTriggerKey = triggerKey,
                ControlIdempotencyKey = IdempotencyKeyStorage.ToStorageForm(idempotencyKey)
            }).ConfigureAwait(false);
    }

    public async Task CleanupAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // The built-in token index is swept by its own background service (tokens of deleted runs are
        // never returned by a search: the probe joins FlowRuns). An external index is told which runs went.
        if (_externalIndex is { } index)
        {
            var deleted = (await conn.QueryAsync<Guid>(CleanupReturningIdsSql, new { CutoffUtc = cutoffUtc }, tx).ConfigureAwait(false)).AsList();
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            if (deleted.Count > 0)
            {
                try
                {
                    await index.RemoveRunsAsync(deleted, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    // Best effort: an orphaned document only costs the index space; the hydrate joins FlowRuns.
                }
            }

            return;
        }

        await conn.ExecuteAsync(CleanupSql, new { CutoffUtc = cutoffUtc }, tx).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retention: every table keyed by run, children first; the runs themselves follow in <see cref="CleanupSql"/>.</summary>
    private const string CleanupChildrenSql = """
            DELETE fsc
            FROM FlowStepClaims fsc
            INNER JOIN FlowRuns fr ON fr.Id = fsc.RunId
            WHERE fr.CompletedAt IS NOT NULL
              AND fr.CompletedAt < @CutoffUtc;

            DELETE fsl
            FROM FlowStepLeases fsl
            INNER JOIN FlowRuns fr ON fr.Id = fsl.RunId
            WHERE fr.CompletedAt IS NOT NULL
              AND fr.CompletedAt < @CutoffUtc;

            -- FlowStepDispatches and FlowSignalWaiters are keyed (RunId, StepKey) with no foreign
            -- key to FlowRuns, so deleting the run does NOT cascade to them. Without these two
            -- statements both tables accumulate one row per dispatched step / parked signal for
            -- every run ever executed and are never reclaimed by retention.
            DELETE fsd
            FROM FlowStepDispatches fsd
            INNER JOIN FlowRuns fr ON fr.Id = fsd.RunId
            WHERE fr.CompletedAt IS NOT NULL
              AND fr.CompletedAt < @CutoffUtc;

            DELETE fsw
            FROM FlowSignalWaiters fsw
            INNER JOIN FlowRuns fr ON fr.Id = fsw.RunId
            WHERE fr.CompletedAt IS NOT NULL
              AND fr.CompletedAt < @CutoffUtc;

            DELETE fsp
            FROM FlowStepParks fsp
            INNER JOIN FlowRuns fr ON fr.Id = fsp.RunId
            WHERE fr.CompletedAt IS NOT NULL
              AND fr.CompletedAt < @CutoffUtc;

            DELETE flp
            FROM FlowLoopProgress flp
            INNER JOIN FlowRuns fr ON fr.Id = flp.RunId
            WHERE fr.CompletedAt IS NOT NULL
              AND fr.CompletedAt < @CutoffUtc;

            DELETE frc
            FROM FlowRunControls frc
            INNER JOIN FlowRuns fr ON fr.Id = frc.RunId
            WHERE fr.CompletedAt IS NOT NULL
              AND fr.CompletedAt < @CutoffUtc;

            DELETE fio
            FROM FlowIdempotencyKeys fio
            INNER JOIN FlowRuns fr ON fr.Id = fio.RunId
            WHERE fr.CompletedAt IS NOT NULL
              AND fr.CompletedAt < @CutoffUtc;

            DELETE fo
            FROM FlowOutputs fo
            INNER JOIN FlowRuns fr ON fr.Id = fo.RunId
            WHERE fr.CompletedAt IS NOT NULL
              AND fr.CompletedAt < @CutoffUtc;

            DELETE fsa
            FROM FlowStepAttempts fsa
            INNER JOIN FlowRuns fr ON fr.Id = fsa.RunId
            WHERE fr.CompletedAt IS NOT NULL
              AND fr.CompletedAt < @CutoffUtc;

            DELETE fs
            FROM FlowSteps fs
            INNER JOIN FlowRuns fr ON fr.Id = fs.RunId
            WHERE fr.CompletedAt IS NOT NULL
              AND fr.CompletedAt < @CutoffUtc;

            """;

    private const string CleanupSql = CleanupChildrenSql
        + "DELETE FROM FlowRuns WHERE CompletedAt IS NOT NULL AND CompletedAt < @CutoffUtc;";

    private const string CleanupReturningIdsSql = CleanupChildrenSql
        + "DELETE FROM FlowRuns OUTPUT deleted.Id WHERE CompletedAt IS NOT NULL AND CompletedAt < @CutoffUtc;";

    private static async Task<FlowRunRecord?> GetRunCoreAsync(SqlConnection conn, Guid runId)
    {
        return await conn.QuerySingleOrDefaultAsync<FlowRunRecord>(
            "SELECT Id, FlowId, FlowName, Status, TriggerKey, TriggerDataJson, BackgroundJobId, StartedAt, CompletedAt, SourceRunId FROM FlowRuns WHERE Id = @Id",
            new { Id = runId });
    }

    private static void PopulateStepAttempts(IReadOnlyList<FlowStepRecord> steps, IReadOnlyList<FlowStepAttemptRecord> attempts)
    {
        var attemptsLookup = attempts
            .GroupBy(a => a.StepKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<FlowStepAttemptRecord>)g.OrderBy(a => a.Attempt).ToList(), StringComparer.Ordinal);

        foreach (var step in steps)
        {
            if (!attemptsLookup.TryGetValue(step.StepKey, out var stepAttempts) || stepAttempts.Count == 0)
            {
                stepAttempts = [CreateSyntheticAttempt(step)];
            }

            step.Attempts = stepAttempts;
            step.AttemptCount = stepAttempts.Count;
        }
    }

    private static FlowStepAttemptRecord CreateSyntheticAttempt(FlowStepRecord step)
    {
        return new FlowStepAttemptRecord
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
    }

    private static string EscapeLikePattern(string value)
    {
        return value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal)
            .Replace("[", "\\[", StringComparison.Ordinal);
    }

    private static StepStatus ParseStepStatus(string status)
    {
        if (Enum.TryParse<StepStatus>(status, ignoreCase: true, out var parsed))
        {
            return parsed;
        }

        return StepStatus.Failed;
    }
}
