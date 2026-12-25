using Dapper;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowOrchestrator.SqlServer.Tests;

/// <summary>
/// <see cref="SqlFlowRunStore.LeaseUnsentDispatchesAsync(TimeSpan, int, CancellationToken)"/>: which dispatch-ledger rows count as a hand-off
/// that never returned, that a lease is handed out once per timeout window, and that concurrent callers (one
/// per replica) never lease the same row twice.
/// </summary>
/// <remarks>
/// The database is shared with the other store tests, so every assertion filters the lease to this test's run.
/// </remarks>
public sealed partial class SqlFlowRunStoreTests
{
    private static readonly TimeSpan UnsentTimeout = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task LeaseUnsentDispatchesAsync_leases_only_old_unannotated_unclaimed_rows_with_no_status_or_a_Pending_one_on_a_running_run()
    {
        // Arrange
        var flowId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        await _store.StartRunAsync(flowId, "LeaseFlow", runId, "manual", null, null);
        foreach (var key in new[] { "unsent", "annotated", "claimed", "done", "polling", "young" })
        {
            await _store.TryRecordDispatchAsync(runId, key);
        }

        await _store.AnnotateDispatchAsync(runId, "annotated", "job-1");
        await _store.TryClaimStepAsync(runId, "claimed");
        await _store.RecordStepStartAsync(runId, "done", "Work", null, null);
        await _store.RecordStepCompleteAsync(runId, "done", "Succeeded", null, null);
        await _store.RecordStepStartAsync(runId, "polling", "Poll", null, null);
        await _store.RecordStepCompleteAsync(runId, "polling", "Pending", null, null);

        var closedRun = Guid.NewGuid();
        await _store.StartRunAsync(flowId, "LeaseFlow", closedRun, "manual", null, null);
        await _store.TryRecordDispatchAsync(closedRun, "unsent");
        await _store.CompleteRunAsync(closedRun, "Cancelled");
        await AgeDispatchesAsync([runId, closedRun], except: "young");

        // Act
        var leased = Mine(await _store.LeaseUnsentDispatchesAsync(UnsentTimeout, 1000), runId, closedRun);

        // Assert
        Assert.Equal(["polling", "unsent"], leased.Select(l => l.StepKey).Order(StringComparer.Ordinal));
        Assert.All(leased, l => Assert.Equal((runId, flowId), (l.RunId, l.FlowId)));
    }

    [Fact]
    public async Task LeaseUnsentDispatchesAsync_closes_the_rows_of_steps_that_are_over_and_a_retry_opens_them_again()
    {
        // Arrange — nobody has noted that these were sent. The filtered index would keep them until the run is deleted.
        var runId = Guid.NewGuid();
        await _store.StartRunAsync(Guid.NewGuid(), "LeaseFlow", runId, "manual", null, null);
        foreach (var (key, status) in new[] { ("done", "Succeeded"), ("failed", "Failed"), ("waits", "Pending"), ("young", "Succeeded") })
        {
            await _store.TryRecordDispatchAsync(runId, key);
            await _store.RecordStepStartAsync(runId, key, "Work", null, null);
            await _store.RecordStepCompleteAsync(runId, key, status, null, null);
        }

        await AgeDispatchesAsync([runId], except: "young");
        await using var connection = new SqlConnection(_connectionString);
        async Task<IEnumerable<string>> OpenRowsAsync()
            => await connection.QueryAsync<string>("SELECT StepKey FROM FlowStepDispatches WHERE RunId = @runId AND DispatchJobId IS NULL ORDER BY StepKey", new { runId });

        // Act
        var leased = Mine(await _store.LeaseUnsentDispatchesAsync(UnsentTimeout, 1000), runId);
        var open = await OpenRowsAsync();
        await _store.TryRetryStepAsync(new StepRetry(runId, "failed") { DispatchToken = Guid.NewGuid() });

        // Assert
        Assert.Equal(["waits"], leased.Select(l => l.StepKey));
        Assert.Equal(["waits", "young"], open);
        Assert.Equal(["failed", "waits", "young"], await OpenRowsAsync());
    }

    /// <summary>
    /// SQL Server has no statistics of a filtered index without rows, and takes it for one that holds the whole table. Unless a sweep names its index, it reads every active run, or the
    /// whole ledger, to find nothing.
    /// </summary>
    [Fact]
    public async Task Sweeps_that_find_nothing_read_a_few_pages_however_many_runs_and_steps_there_are()
    {
        // Arrange — 5,000 runs, 50 of them active, with 50,000 steps that were sent and are over
        var flowId = Guid.NewGuid();
        await using var connection = new SqlConnection(_connectionString);
        await connection.ExecuteAsync(
            """
            UPDATE FlowStepDispatches SET DispatchJobId = 'job' WHERE DispatchJobId IS NULL;
            UPDATE FlowStepLeases SET ExpiresAt = NULL WHERE ExpiresAt IS NOT NULL;
            INSERT INTO FlowRuns (Id, FlowId, Status) SELECT TOP (4950) NEWID(), @flowId, 'Succeeded' FROM sys.all_columns;
            INSERT INTO FlowRuns (Id, FlowId, Status) SELECT TOP (50) NEWID(), @flowId, 'Running' FROM sys.all_columns;
            INSERT INTO FlowStepDispatches (RunId, StepKey, DispatchedAt, DispatchJobId)
                SELECT r.Id, CONCAT('s', k.K), '2026-01-01', 'job'
                FROM FlowRuns AS r CROSS JOIN (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS k (K) WHERE r.FlowId = @flowId;
            INSERT INTO FlowSteps (RunId, StepKey, StepType, Status) SELECT RunId, StepKey, 'Work', 'Succeeded' FROM FlowStepDispatches WHERE DispatchedAt = '2026-01-01';
            INSERT INTO FlowStepClaims (RunId, StepKey) SELECT RunId, StepKey FROM FlowStepDispatches WHERE DispatchedAt = '2026-01-01';
            INSERT INTO FlowStepLeases (RunId, StepKey, Fence, Owner) SELECT RunId, StepKey, 1, 'host' FROM FlowStepDispatches WHERE DispatchedAt = '2026-01-01';
            UPDATE STATISTICS FlowRuns; UPDATE STATISTICS FlowSteps; UPDATE STATISTICS FlowStepClaims; UPDATE STATISTICS FlowStepDispatches; UPDATE STATISTICS FlowStepLeases;
            DBCC FREEPROCCACHE WITH NO_INFOMSGS;
            """,
            new { flowId });

        // Act
        var unsent = await _store.LeaseUnsentDispatchesAsync([flowId], UnsentTimeout, 100, CancellationToken.None);
        var expired = await _store.LeaseExpiredStepLeasesAsync([flowId], UnsentTimeout, 100);
        var pagesRead = (await connection.QueryAsync<(long Pages, string Statement)>(
            """
            SELECT s.total_logical_reads, SUBSTRING(t.text, s.statement_start_offset / 2 + 1, 60)
            FROM sys.dm_exec_query_stats AS s CROSS APPLY sys.dm_exec_sql_text(s.sql_handle) AS t
            WHERE t.text LIKE '%WITH (ROWLOCK, READPAST%' AND (t.text LIKE '%FROM FlowStepDispatches AS d%' OR t.text LIKE '%FROM FlowStepLeases AS l%') AND t.text NOT LIKE '%dm_exec%'
            """)).ToList();
        await connection.ExecuteAsync(
            """
            DELETE s FROM FlowSteps AS s INNER JOIN FlowRuns AS r ON r.Id = s.RunId WHERE r.FlowId = @flowId;
            DELETE c FROM FlowStepClaims AS c INNER JOIN FlowRuns AS r ON r.Id = c.RunId WHERE r.FlowId = @flowId;
            DELETE d FROM FlowStepDispatches AS d INNER JOIN FlowRuns AS r ON r.Id = d.RunId WHERE r.FlowId = @flowId;
            DELETE l FROM FlowStepLeases AS l INNER JOIN FlowRuns AS r ON r.Id = l.RunId WHERE r.FlowId = @flowId;
            DELETE FROM FlowRuns WHERE FlowId = @flowId;
            """,
            new { flowId });

        // Assert — closing the rows of steps that are over, unsent dispatches, expired leases
        Assert.Empty(unsent);
        Assert.Empty(expired);
        Assert.Equal(3, pagesRead.Count);
        Assert.True(pagesRead.TrueForAll(read => read.Pages <= 20), string.Join(Environment.NewLine, pagesRead));
    }

    [Fact]
    public async Task Indexes_that_the_sweeps_name_are_created_again_when_a_host_starts_without_them()
    {
        // Arrange — somebody has dropped them, because they are nearly always empty and looked unused
        await using var connection = new SqlConnection(_connectionString);
        await connection.ExecuteAsync("DROP INDEX IX_FlowStepLeases_Live ON FlowStepLeases; DROP INDEX IX_FlowStepDispatches_Unsent ON FlowStepDispatches;");

        // Act
        await new FlowOrchestratorSqlMigrator(_connectionString, NullLogger<FlowOrchestratorSqlMigrator>.Instance).StartAsync(CancellationToken.None);
        var failure = await Record.ExceptionAsync(async () =>
        {
            await _store.LeaseUnsentDispatchesAsync([Guid.NewGuid()], UnsentTimeout, 1, CancellationToken.None);
            await _store.LeaseExpiredStepLeasesAsync([Guid.NewGuid()], UnsentTimeout, 1);
        });

        // Assert
        Assert.Null(failure);
    }

    [Fact]
    public async Task LeaseUnsentDispatchesAsync_does_not_lease_a_row_again_inside_the_window_and_an_annotation_ends_it()
    {
        // Arrange
        var runId = Guid.NewGuid();
        await _store.StartRunAsync(Guid.NewGuid(), "LeaseFlow", runId, "manual", null, null);
        await _store.TryRecordDispatchAsync(runId, "a");
        await _store.TryRecordDispatchAsync(runId, "b");
        await AgeDispatchesAsync([runId]);

        // Act
        var first = Mine(await _store.LeaseUnsentDispatchesAsync(UnsentTimeout, 1000), runId);
        var immediately = Mine(await _store.LeaseUnsentDispatchesAsync(UnsentTimeout, 1000), runId);
        await _store.AnnotateDispatchAsync(runId, "a", "redelivered");
        await AgeDispatchesAsync([runId]);
        var aWindowLater = Mine(await _store.LeaseUnsentDispatchesAsync(UnsentTimeout, 1000), runId);

        // Assert
        Assert.Equal(2, first.Count);
        Assert.Empty(immediately);
        Assert.Equal("b", Assert.Single(aWindowLater).StepKey);
        Assert.Contains("a", await _store.GetDispatchedStepKeysAsync(runId));
    }

    [Fact]
    public async Task LeaseUnsentDispatchesAsync_under_contention_hands_each_row_to_exactly_one_caller()
    {
        // Arrange
        var runId = Guid.NewGuid();
        await _store.StartRunAsync(Guid.NewGuid(), "LeaseFlow", runId, "manual", null, null);
        for (var i = 0; i < 40; i++)
        {
            await _store.TryRecordDispatchAsync(runId, "s" + i);
        }

        await AgeDispatchesAsync([runId]);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callers = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(async () =>
            {
                await gate.Task;
                return await _store.LeaseUnsentDispatchesAsync(UnsentTimeout, 1000);
            }))
            .ToArray();

        // Act
        gate.SetResult();
        var results = await Task.WhenAll(callers).WaitAsync(TimeSpan.FromSeconds(60));

        // Assert
        var keys = results.SelectMany(r => Mine(r, runId)).Select(l => l.StepKey).ToList();
        Assert.Equal(40, keys.Count);
        Assert.Equal(40, keys.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task The_migrator_creates_the_filtered_unsent_dispatch_index()
    {
        // Arrange
        await using var conn = new SqlConnection(_connectionString);

        // Act
        var filter = await conn.ExecuteScalarAsync<string?>(
            "SELECT filter_definition FROM sys.indexes WHERE name = 'IX_FlowStepDispatches_Unsent' AND object_id = OBJECT_ID(N'[FlowStepDispatches]')");

        // Assert
        Assert.NotNull(filter);
        Assert.Contains("DispatchJobId", filter);
        Assert.Contains("IS NULL", filter, StringComparison.OrdinalIgnoreCase);
    }

    private async Task AgeDispatchesAsync(Guid[] runIds, string? except = null)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.ExecuteAsync(
            "UPDATE FlowStepDispatches SET DispatchedAt = DATEADD(MINUTE, -2, SYSDATETIMEOFFSET()) WHERE RunId IN @runIds AND (@except IS NULL OR StepKey <> @except)",
            new { runIds, except });
    }

    private static List<UnsentDispatch> Mine(IReadOnlyList<UnsentDispatch> leased, params Guid[] runIds) =>
        leased.Where(l => runIds.Contains(l.RunId)).ToList();
}
