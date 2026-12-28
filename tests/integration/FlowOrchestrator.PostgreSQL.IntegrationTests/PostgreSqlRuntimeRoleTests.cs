using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace FlowOrchestrator.PostgreSQL.Tests;

/// <summary>
/// A database whose schema is owned by somebody else: the account of the host reads and writes, and may not create anything. SECURITY.md and the production checklist recommend it.
/// </summary>
public sealed class PostgreSqlRuntimeRoleTests(PostgreSqlFixture fixture) : IClassFixture<PostgreSqlFixture>
{
    [Fact]
    public async Task Host_StartsOnACompleteSchema_WithoutTheRightToCreate()
    {
        // Arrange
        await using (var owner = new NpgsqlConnection(fixture.ConnectionString))
        {
            await owner.OpenAsync();
            await using var grant = new NpgsqlCommand(
                """
                CREATE ROLE flow_runtime LOGIN PASSWORD 'flow_runtime';
                REVOKE CREATE ON SCHEMA public FROM PUBLIC;
                GRANT USAGE ON SCHEMA public TO flow_runtime;
                GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO flow_runtime;
                """,
                owner);
            await grant.ExecuteNonQueryAsync();
        }

        var runtime = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Username = "flow_runtime", Password = "flow_runtime" }.ToString();
        var migrator = new PostgreSqlFlowOrchestratorMigrator(runtime, NullLogger<PostgreSqlFlowOrchestratorMigrator>.Instance);

        // Act
        var failure = await Record.ExceptionAsync(async () =>
        {
            await migrator.StartAsync(CancellationToken.None);
            await migrator.BackgroundIndexBuild;
        });
        var runId = Guid.NewGuid();
        var store = new PostgreSqlFlowRunStore(runtime);
        await store.StartRunAsync(Guid.NewGuid(), "Flow", runId, "manual", null, null);

        // Assert
        Assert.Null(failure);
        Assert.Equal("Running", (await store.GetRunAsync(runId))!.Status);
    }

    [Fact]
    public void EveryTableOfTheScript_IsGuarded()
    {
        // Arrange
        var script = PostgreSqlFlowOrchestratorMigrator.MigrationSql;

        // Act
        var tables = System.Text.RegularExpressions.Regex.Count(script, "CREATE TABLE");
        var guards = System.Text.RegularExpressions.Regex.Count(script, @"IF to_regclass\('\w+'\) IS NULL THEN\s+CREATE TABLE");

        // Assert
        Assert.NotEqual(0, tables);
        Assert.Equal(tables, guards);
    }
}
