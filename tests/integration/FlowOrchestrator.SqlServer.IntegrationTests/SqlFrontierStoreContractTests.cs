using Dapper;
using FlowOrchestrator.Testing.Shared;
using Microsoft.Data.SqlClient;

namespace FlowOrchestrator.SqlServer.Tests;

/// <summary>
/// <see cref="FrontierStoreContract"/> against a real SQL Server: the keyed status read, the open-row check
/// served by <c>IX_FlowSteps_RunId_Open</c>, the settled-iteration count, and the write-skew scenarios — two
/// concurrent completions of one join's prerequisites, a ForEach on concurrent workers — that depend on every
/// frontier read seeing all writes committed before it (#189 P0-1).
/// </summary>
public sealed class SqlFrontierStoreContractTests(SqlServerFixture fixture) : FrontierStoreContract, IClassFixture<SqlServerFixture>
{
    internal override FrontierStores CreateStores()
    {
        var store = new SqlFlowRunStore(fixture.ConnectionString);
        return new FrontierStores(store, store, store, new SqlOutputsRepository(fixture.ConnectionString));
    }

    [Fact]
    public async Task OpenRowIndex_servesTheOpenRowPredicate()
    {
        // Arrange - an index hint fails the statement (error 8622) when the filtered index cannot answer the
        // predicate, so executing it proves the store's literal filter matches IX_FlowSteps_RunId_Open.
        var runId = Guid.NewGuid();
        var store = new SqlFlowRunStore(fixture.ConnectionString);
        await store.StartRunAsync(Guid.NewGuid(), "Frontier", runId, "manual", null, null);
        await store.RecordStepStartAsync(runId, "a", "T", null, null);
        await using var conn = new SqlConnection(fixture.ConnectionString);

        // Act
        var open = await conn.ExecuteScalarAsync<int>(
            """
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM FlowSteps WITH (INDEX(IX_FlowSteps_RunId_Open))
                WHERE RunId = @RunId AND [Status] IN (N'Running', N'Pending')) THEN 1 ELSE 0 END
            """,
            new { RunId = runId });

        // Assert
        Assert.Equal(1, open);
    }

    [Fact]
    public async Task CountSettledIterations_worksBelowCompatibilityLevel130()
    {
        // Arrange - a fresh database at compatibility level 120, where OPENJSON does not exist (#302 review:
        // the low-water-mark probe sits on the ForEach path of every run, so it must not depend on OPENJSON).
        var database = $"fo_compat120_{Guid.NewGuid():N}";
        await using (var admin = new SqlConnection(fixture.ConnectionString))
        {
            await admin.ExecuteAsync($"CREATE DATABASE [{database}]; ALTER DATABASE [{database}] SET COMPATIBILITY_LEVEL = 120;");
        }

        var connectionString = new SqlConnectionStringBuilder(fixture.ConnectionString) { InitialCatalog = database }.ConnectionString;
        var migrator = new FlowOrchestratorSqlMigrator(
            connectionString,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FlowOrchestratorSqlMigrator>.Instance,
            runSearchIndexEnabled: false);
        await migrator.StartAsync(CancellationToken.None);

        var runId = Guid.NewGuid();
        var store = new SqlFlowRunStore(connectionString);
        await store.StartRunAsync(Guid.NewGuid(), "Compat120", runId, "manual", null, null);
        await store.RecordStepStartAsync(runId, "loop.0.a", "T", null, null);
        await store.RecordStepCompleteAsync(runId, "loop.0.a", "Succeeded", null, null);
        await store.RecordStepStartAsync(runId, "loop.1.a", "T", null, null);
        await using var conn = new SqlConnection(connectionString);

        // Act
        var openJson = await Record.ExceptionAsync(() => conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM OPENJSON(N'[1]')"));
        var settled = await store.CountSettledIterationsAsync(runId, "loop", 3, ["a"]);

        // Assert
        Assert.IsType<SqlException>(openJson);
        Assert.Equal(1, settled);
    }
}
