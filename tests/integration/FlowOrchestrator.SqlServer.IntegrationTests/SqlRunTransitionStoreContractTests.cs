using Dapper;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.Testing.Shared;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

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
        await UntilSomebodyWaitsForAsync(other, transaction);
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
    public async Task TheCallThatEndsALoop_IsRepeated_WhenSqlServerBreaksItOff(bool hasSearchIndex)
    {
        // Arrange - the call locks the step and then its attempt. Another session has the attempt, wants the step, and matters more.
        var index = hasSearchIndex ? new SqlServerRunSearchTokenIndex(fixture.ConnectionString, new RunSearchIndexOptions { Enabled = true }) : null;
        var store = new SqlFlowRunStore(fixture.ConnectionString, index);
        var runId = await StartWithFailedStepAsync(store);
        await store.RecordStepStartAsync(runId, "each", "ForEach", null, null);
        await using var other = new SqlConnection(fixture.ConnectionString);
        await other.OpenAsync(TestContext.Current.CancellationToken);
        await other.ExecuteAsync("SET DEADLOCK_PRIORITY HIGH"); // by itself: with parameters it would only last as long as the statement
        await using var transaction = await other.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await other.ExecuteAsync("UPDATE FlowStepAttempts SET JobId = 'x' WHERE RunId = @runId AND StepKey = 'each'", new { runId }, transaction);

        // Act
        var end = Task.Run(() => store.TryCompleteRunningStepAsync(runId, "each", "Succeeded", """{"found":"okapi"}""", null));
        await UntilSomebodyWaitsForAsync(other, transaction);
        await other.ExecuteAsync("UPDATE FlowSteps SET JobId = 'x' WHERE RunId = @runId AND StepKey = 'each'", new { runId }, transaction);
        await transaction.CommitAsync(TestContext.Current.CancellationToken);

        // Assert - nobody else goes on from the loop than the caller that is told it has ended it
        Assert.True(await end);
        Assert.Equal(StepStatus.Succeeded, (await store.GetStepStatusesAsync(runId))["each"]);
        await using var connection = new SqlConnection(fixture.ConnectionString);
        var indexed = await connection.QueryAsync<string>("SELECT Token FROM FlowRunSearchTokens WHERE RunId = @runId", new { runId });
        Assert.Equal(hasSearchIndex, indexed.Contains("okapi"));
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

    /// <summary>Returns once another session is blocked by <paramref name="holder"/>.</summary>
    private async Task UntilSomebodyWaitsForAsync(SqlConnection holder, System.Data.Common.DbTransaction transaction)
    {
        var session = await holder.ExecuteScalarAsync<int>("SELECT @@SPID", transaction: transaction);
        await using var observer = new SqlConnection(fixture.ConnectionString);
        while (await observer.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @session", new { session }) == 0)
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
        return new FrontierStores(store, store, store, new SqlOutputsRepository(connectionString));
    }
}
