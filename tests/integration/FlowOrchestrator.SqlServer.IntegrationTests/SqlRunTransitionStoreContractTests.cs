using Dapper;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.Testing.Shared;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using ExecutionContext = FlowOrchestrator.Core.Execution.ExecutionContext;

namespace FlowOrchestrator.SqlServer.Tests;

/// <summary><see cref="RunTransitionStoreContract"/> against a real SQL Server, with locking read committed (its default).</summary>
public sealed class SqlRunTransitionStoreContractTests(SqlServerFixture fixture) : RunTransitionStoreContract, IClassFixture<SqlServerFixture>
{
    internal override FrontierStores CreateStores() => SqlTransitionStores.Create(fixture.ConnectionString);

    /// <inheritdoc/>
    protected override Task<long> DeadlocksAsync() => SqlTransitionStores.DeadlocksAsync(fixture.ConnectionString);

    /// <summary>The retry of 2.0.3: it locks the step before the run.</summary>
    private const string RetryOf203 = """
        SET XACT_ABORT ON; BEGIN TRANSACTION;
        UPDATE FlowSteps SET Status = 'Running', OutputJson = NULL, ErrorMessage = NULL, CompletedAt = NULL, StartedAt = SYSDATETIMEOFFSET()
        WHERE RunId = @RunId AND StepKey = @StepKey AND Status = 'Failed';
        DECLARE @Won INT = @@ROWCOUNT;
        IF @Won > 0
        BEGIN
            UPDATE FlowRuns SET Status = 'Running', CompletedAt = NULL WHERE Id = @RunId;
            DELETE FROM FlowStepClaims WHERE RunId = @RunId AND StepKey = @StepKey;
            UPDATE FlowStepLeases SET ExpiresAt = NULL WHERE RunId = @RunId AND StepKey = @StepKey;
            DELETE FROM FlowStepDispatches WHERE RunId = @RunId AND StepKey = @StepKey;
            UPDATE FlowLoopProgress SET SettledPrefix = 0, Epoch = Epoch + 1 WHERE RunId = @RunId;
        END
        COMMIT TRANSACTION; SELECT @Won;
        """;

    [Fact]
    public async Task RetryOnAReplicaOf203_BesideSkipsAndCompletions_NobodySeesADeadlock()
    {
        // Arrange
        var store = new SqlFlowRunStore(fixture.ConnectionString);
        var before = await DeadlocksAsync();
        for (var round = 0; round < 150; round++)
        {
            var runId = await StartWithFailedStepAsync(store);

            // Act - a deadlock victim throws, on either side.
            var skips = Task.Run(async () =>
            {
                for (var i = 0; i < 6; i++)
                {
                    _ = await store.TryRecordSkippedStepAsync(new StepSkip(runId, $"k{i}", "Work", "unmet") { RuledOutBy = new StepPrerequisite("a", StepStatus.Failed) });
                }
            });
            var completions = Task.Run(async () =>
            {
                for (var i = 0; i < 6; i++)
                {
                    _ = await store.TryCompleteRunAsync(new RunCompletion(runId, "Failed") { IgnoresUnstartedSteps = true });
                }
            });
            var retry = Task.Run(async () =>
            {
                await using var connection = new SqlConnection(fixture.ConnectionString);
                return await connection.ExecuteScalarAsync<int>(RetryOf203, new { RunId = runId, StepKey = "a" });
            });
            await Task.WhenAll(skips, completions, retry);

            // Assert
            Assert.Equal(1, await retry);
            Assert.Equal("Running", await store.GetRunStatusAsync(runId));
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"{await DeadlocksAsync() - before} deadlocks, none of which reached a caller");
    }

    [Fact]
    public async Task Complete_WhileAQueuedStepStarts_IsRefused()
    {
        // Arrange - k is queued. A write to another ledger row holds the completion up between its reads, and k starts.
        var store = new SqlFlowRunStore(fixture.ConnectionString);
        var runId = await StartWithFailedStepAsync(store);
        Assert.True(await store.TryRecordDispatchAsync(runId, "k", TestContext.Current.CancellationToken));
        await using var other = new SqlConnection(fixture.ConnectionString);
        await other.OpenAsync(TestContext.Current.CancellationToken);
        await using var transaction = await other.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await other.ExecuteAsync("UPDATE FlowStepDispatches SET DispatchJobId = 'x' WHERE RunId = @runId AND StepKey = 'a'", new { runId }, transaction);

        // Act
        var complete = Task.Run(() => store.TryCompleteRunAsync(new RunCompletion(runId, "Failed")
        {
            DecidedOn = new Dictionary<string, StepStatus> { ["a"] = StepStatus.Failed }
        }));
        await UntilWaitingAsync(other, transaction, 1);
        Assert.True(await store.TryClaimStepAsync(runId, "k"));
        await store.RecordStepStartAsync(runId, "k", "Work", null, null);
        await transaction.CommitAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.False(await complete);
        Assert.Equal("Running", await store.GetRunStatusAsync(runId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheCallsThatRecordAnEnd_AreRepeated_WhenSqlServerBreaksThemOff(bool hasSearchIndex)
    {
        // Arrange - each of them locks the step and then its attempt
        const string output = """{"found":"okapi"}""";
        var index = hasSearchIndex ? new SqlServerRunSearchTokenIndex(fixture.ConnectionString, new RunSearchIndexOptions { Enabled = true }) : null;
        var store = new SqlFlowRunStore(fixture.ConnectionString, index);

        // Act
        var ends = await Task.WhenAll(
            BreakOffAsync(store, (lease, _) => store.TryCompleteRunningStepAsync(lease.RunId, lease.StepKey, "Succeeded", output, null)),
            BreakOffAsync(store, (lease, _) => store.TryRecordLeasedStepCompleteAsync(lease, "Succeeded", output, null)),
            BreakOffAsync(store, async (lease, _) =>
            {
                await store.RecordStepCompleteAsync(lease.RunId, lease.StepKey, "Succeeded", output, null);
                return true;
            }));

        // Assert - an end that is not recorded has the handler run again, or nobody go on from it
        await using var connection = new SqlConnection(fixture.ConnectionString);
        foreach (var (runId, isRecorded) in ends)
        {
            Assert.True(isRecorded);
            Assert.Equal(StepStatus.Succeeded, (await store.GetStepStatusesAsync(runId))["k"]);
            var indexed = await connection.QueryAsync<string>("SELECT Token FROM FlowRunSearchTokens WHERE RunId = @runId", new { runId });
            Assert.Equal(hasSearchIndex, indexed.Contains("okapi"));
        }
    }

    [Fact]
    public async Task TheCallThatEndsALoop_SaysSo_WhenItIsBrokenOffAfterTheCommit()
    {
        // Arrange - the call has ended the loop, and reads the run for the search index. The read waits between two sessions that deadlock, and that matter more.
        var store = new SqlFlowRunStore(fixture.ConnectionString, new SqlServerRunSearchTokenIndex(fixture.ConnectionString, new RunSearchIndexOptions { Enabled = true }));
        var runId = await StartWithFailedStepAsync(store);
        await store.RecordStepStartAsync(runId, "each", "ForEach", null, null);
        await using var before = await OpenSessionThatMattersMoreAsync(priority: 10);
        await using var behind = await OpenSessionThatMattersMoreAsync();
        await using var first = await before.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await using var second = await behind.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await before.ExecuteAsync("UPDATE FlowRuns SET TriggerKey = 'x' WHERE Id = @runId", new { runId }, first);
        await behind.ExecuteAsync("UPDATE FlowSteps SET JobId = 'x' WHERE RunId = @runId AND StepKey = 'a'", new { runId }, second);

        // Act
        var end = Task.Run(() => store.TryCompleteRunningStepAsync(runId, "each", "Succeeded", """{"found":"okapi"}""", null));
        await UntilWaitingAsync(before, first, 1);
        var queued = Task.Run(() => behind.ExecuteAsync("UPDATE FlowRuns SET TriggerKey = 'y' WHERE Id = @runId", new { runId }, second));
        await UntilWaitingAsync(before, first, 2);
        await before.ExecuteAsync("UPDATE FlowSteps SET JobId = 'y' WHERE RunId = @runId AND StepKey = 'a'", new { runId }, first);
        await first.CommitAsync(TestContext.Current.CancellationToken);

        // Assert - SQL Server ends the read, and the session behind it as well. Repeated as a whole, the call would find the loop over, and nobody would go on from it.
        Assert.True(await end);
        Assert.Equal(1205, (await Assert.ThrowsAsync<SqlException>(() => queued)).Number);
        await using var connection = new SqlConnection(fixture.ConnectionString);
        Assert.DoesNotContain("okapi", await connection.QueryAsync<string>("SELECT Token FROM FlowRunSearchTokens WHERE RunId = @runId", new { runId }));
    }

    [Fact]
    public async Task AnOutput_IsSaved_WhenSqlServerBreaksTheCallOff()
    {
        // Arrange - the call replaces an output that another session has read, and is about to replace as well
        var store = new SqlFlowRunStore(fixture.ConnectionString);
        var outputs = new SqlOutputsRepository(fixture.ConnectionString);
        var flow = Substitute.For<IFlowDefinition>();
        ValueTask SaveAsync(Guid runId, string output)
            => outputs.SaveStepOutputAsync(new ExecutionContext { RunId = runId }, flow, new StepInstance("k", "Work"), new StepResult { Key = "k", Result = output });

        // Act
        var (runId, _) = await BreakOffAsync(
            store,
            async (lease, isFirst) =>
            {
                await SaveAsync(lease.RunId, isFirst ? "before" : "after");
                return true;
            },
            "SELECT ValueJson FROM FlowOutputs WITH (HOLDLOCK) WHERE RunId = @RunId AND [Key] = 'k'",
            "UPDATE FlowOutputs SET ValueJson = '1' WHERE RunId = @RunId AND [Key] = 'k'");

        // Assert - otherwise a step whose handler has succeeded is recorded as failed
        Assert.Equal("after", ((System.Text.Json.JsonElement)(await outputs.GetStepOutputAsync(runId, "k"))!).GetString());
    }

    [Fact]
    public async Task Skip_WithTheSearchIndexOn_IsIndexed()
    {
        // Arrange
        var index = new SqlServerRunSearchTokenIndex(fixture.ConnectionString, new RunSearchIndexOptions { Enabled = true });
        var store = new SqlFlowRunStore(fixture.ConnectionString, index);
        var runId = await StartWithFailedStepAsync(store);
        var skip = new StepSkip(runId, "zebra", "Work", "because giraffe") { RuledOutBy = new StepPrerequisite("a", StepStatus.Failed) };

        // Act
        var first = await store.TryRecordSkippedStepAsync(skip);
        var second = await store.TryRecordSkippedStepAsync(skip);

        // Assert
        Assert.True(first);
        Assert.False(second);
        await using var connection = new SqlConnection(fixture.ConnectionString);
        Assert.Contains("giraffe", await connection.QueryAsync<string>("SELECT Token FROM FlowRunSearchTokens WHERE RunId = @runId", new { runId }));
    }

    private static async Task<Guid> StartWithFailedStepAsync(SqlFlowRunStore store)
    {
        var runId = Guid.NewGuid();
        await store.StartRunAsync(Guid.NewGuid(), "Transitions", runId, "manual", null, null);
        await store.TryRecordDispatchAsync(runId, "a");
        await store.TryClaimStepAsync(runId, "a");
        await store.RecordStepStartAsync(runId, "a", "Work", null, null);
        await store.RecordStepCompleteAsync(runId, "a", "Failed", null, null);
        return runId;
    }

    /// <summary>
    /// Makes <paramref name="call"/> the victim of a deadlock with a session that matters more: that has what <paramref name="first"/> locks, and wants what the call
    /// has locked before it waits.
    /// </summary>
    /// <param name="store">The store.</param>
    /// <param name="call">Gets the lease of a running step k, and whether this is before the other session comes in.</param>
    /// <param name="first">The first statement of the other session; by default it changes the attempt of k.</param>
    /// <param name="second">Its second statement; by default it changes k.</param>
    /// <returns>The run, and what the call has answered in the end.</returns>
    private async Task<(Guid RunId, bool Answer)> BreakOffAsync(
        SqlFlowRunStore store,
        Func<StepLease, bool, Task<bool>> call,
        string? first = null,
        string second = "UPDATE FlowSteps SET JobId = 'x' WHERE RunId = @RunId AND StepKey = 'k'")
    {
        var runId = await StartWithFailedStepAsync(store);
        var lease = (await store.TryAcquireStepLeaseAsync(runId, "k", "worker", TimeSpan.FromMinutes(5)))!;
        await store.RecordStepStartAsync(runId, "k", "Work", null, null);
        if (first is not null)
        {
            _ = await call(lease, true);
        }

        await using var other = await OpenSessionThatMattersMoreAsync();
        await using var transaction = await other.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await other.ExecuteAsync(first ?? "UPDATE FlowStepAttempts SET JobId = 'x' WHERE RunId = @RunId AND StepKey = 'k'", new { RunId = runId }, transaction);
        var victim = Task.Run(() => call(lease, false));
        await UntilWaitingAsync(other, transaction, 1);
        await other.ExecuteAsync(second, new { RunId = runId }, transaction);
        await transaction.CommitAsync(TestContext.Current.CancellationToken);
        return (runId, await victim);
    }

    /// <summary>Opens a session that SQL Server does not choose as the victim of a deadlock with one of the store.</summary>
    /// <param name="priority">More than the 0 of the store's sessions, and at most 10.</param>
    private async Task<SqlConnection> OpenSessionThatMattersMoreAsync(int priority = 5)
    {
        var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await connection.ExecuteAsync($"SET DEADLOCK_PRIORITY {priority}"); // by itself: with parameters it would only last as long as the statement
        return connection;
    }

    /// <summary>Returns once <paramref name="count"/> sessions are blocked by <paramref name="holder"/>, or by one that is.</summary>
    private async Task UntilWaitingAsync(SqlConnection holder, System.Data.Common.DbTransaction transaction, int count)
    {
        var session = await holder.ExecuteScalarAsync<int>("SELECT @@SPID", transaction: transaction);
        await using var observer = new SqlConnection(fixture.ConnectionString);
        const string sql = """
            SELECT COUNT(*) FROM sys.dm_exec_requests AS r
            WHERE r.blocking_session_id = @session
               OR r.blocking_session_id IN (SELECT session_id FROM sys.dm_exec_requests WHERE blocking_session_id = @session)
            """;
        while (await observer.ExecuteScalarAsync<int>(sql, new { session }) < count)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }
}

/// <summary>
/// The same with <c>READ_COMMITTED_SNAPSHOT</c>, the default of Azure SQL: a plain read does not wait for an uncommitted row, so the
/// order of the statements has to do what the locks do otherwise.
/// </summary>
public sealed class SqlRunTransitionStoreContractSnapshotTests(SqlServerFixture fixture)
    : RunTransitionStoreContract, IClassFixture<SqlServerFixture>, IAsyncLifetime
{
    private string _connectionString = string.Empty;

    /// <inheritdoc/>
    public async ValueTask InitializeAsync()
        => _connectionString = await SqlTransitionStores.EnsureSnapshotDatabaseAsync(fixture.ConnectionString);

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    internal override FrontierStores CreateStores() => SqlTransitionStores.Create(_connectionString);

    /// <inheritdoc/>
    protected override Task<long> DeadlocksAsync() => SqlTransitionStores.DeadlocksAsync(_connectionString);
}

/// <summary>Creates the stores over one database, and watches its server.</summary>
internal static class SqlTransitionStores
{
    /// <summary>The number of deadlocks since the server started. Every test class has a server of its own.</summary>
    public static async Task<long> DeadlocksAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        return await connection.ExecuteScalarAsync<long>(
            "SELECT cntr_value FROM sys.dm_os_performance_counters WHERE counter_name LIKE 'Number of Deadlocks/sec%' AND instance_name LIKE '[_]Total%'");
    }

    /// <summary>Creates a second, migrated database with <c>READ_COMMITTED_SNAPSHOT</c> on the same server, once.</summary>
    /// <returns>Its connection string.</returns>
    public static async Task<string> EnsureSnapshotDatabaseAsync(string serverConnectionString)
    {
        const string database = "transitions_rcsi";
        var connectionString = new SqlConnectionStringBuilder(serverConnectionString) { InitialCatalog = database }.ConnectionString;
        await using var master = new SqlConnection(serverConnectionString);
        if (await master.ExecuteScalarAsync<int?>("SELECT DB_ID(@database)", new { database }) is null)
        {
            await master.ExecuteAsync($"CREATE DATABASE [{database}]; ALTER DATABASE [{database}] SET READ_COMMITTED_SNAPSHOT ON;");
            var migrator = new FlowOrchestratorSqlMigrator(connectionString, NullLogger<FlowOrchestratorSqlMigrator>.Instance);
            await migrator.StartAsync(CancellationToken.None);
            await migrator.BackgroundIndexBuild;
        }

        return connectionString;
    }

    public static FrontierStores Create(string connectionString)
    {
        var store = new SqlFlowRunStore(connectionString);
        return new FrontierStores(store, store, store, new SqlOutputsRepository(connectionString)) { Signals = new SqlFlowSignalStore(connectionString) };
    }
}
