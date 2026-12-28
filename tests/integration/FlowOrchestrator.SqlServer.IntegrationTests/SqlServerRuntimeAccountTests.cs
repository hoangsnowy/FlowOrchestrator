using Dapper;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.Tests.Shared;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowOrchestrator.SqlServer.Tests;

/// <summary>
/// A database whose schema is owned by somebody else: the account of the host reads and writes, and may not create anything. The statements are those of
/// "Owning DDL changes" in the production checklist.
/// </summary>
public sealed class SqlServerRuntimeAccountTests(SqlServerFixture fixture) : IClassFixture<SqlServerFixture>
{
    private const string Checklist = "production-checklist.md";

    private static async Task<string> SchemaOf(SqlConnection connection)
    {
        var columns = await connection.QueryAsync<string>(
            """
            SELECT CONCAT(t.name, '.', c.name, ' ', TYPE_NAME(c.user_type_id), '(', c.max_length, ') ', c.is_nullable, ' ', c.collation_name COLLATE DATABASE_DEFAULT, ' ', d.definition)
            FROM sys.tables t JOIN sys.columns c ON c.object_id = t.object_id LEFT JOIN sys.default_constraints d ON d.object_id = c.default_object_id
            ORDER BY t.name, c.name
            """);
        var indexes = await connection.QueryAsync<string>(
            """
            SELECT CONCAT(OBJECT_NAME(i.object_id), ' ', CASE WHEN i.is_primary_key = 1 AND i.name LIKE 'PK[_][_]%' THEN 'PK' ELSE i.name END, ' ', i.type_desc COLLATE DATABASE_DEFAULT, ' ', i.is_unique, ' ', i.filter_definition, ' ',
                (SELECT STRING_AGG(CONCAT(COL_NAME(k.object_id, k.column_id), CASE WHEN k.is_included_column = 1 THEN '+' END), ',') WITHIN GROUP (ORDER BY k.is_included_column, k.key_ordinal, k.column_id)
                 FROM sys.index_columns k WHERE k.object_id = i.object_id AND k.index_id = i.index_id))
            FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id ORDER BY 1
            """);
        return string.Join('\n', columns.Concat(indexes));
    }

    private static async Task MigrateAsync(string connectionString)
    {
        var migrator = new FlowOrchestratorSqlMigrator(connectionString, NullLogger<FlowOrchestratorSqlMigrator>.Instance);
        await migrator.StartAsync(CancellationToken.None);
        await migrator.BackgroundIndexBuild;
    }

    /// <summary>A database of its own with the schema of this version, and an account that has got its rights as documented.</summary>
    private async Task<(SqlConnection Owner, string Runtime)> CreateAsync(string database)
    {
        const string Password = "A-long-Password-1";
        await using (var server = new SqlConnection(fixture.ConnectionString))
        {
            await server.ExecuteAsync($"CREATE DATABASE {database}; CREATE LOGIN {database}_runtime WITH PASSWORD = '{Password}';");
        }

        var settings = new SqlConnectionStringBuilder(fixture.ConnectionString) { InitialCatalog = database };
        await MigrateAsync(settings.ToString());
        var owner = new SqlConnection(settings.ToString());
        await owner.OpenAsync();
        await owner.ExecuteAsync(DocumentedSql.Block(Checklist, "-- SQL Server, in the database of FlowOrchestrator").Replace("flow_runtime", $"{database}_runtime", StringComparison.Ordinal));
        return (owner, new SqlConnectionStringBuilder(settings.ToString()) { UserID = $"{database}_runtime", Password = Password }.ToString());
    }

    [Fact]
    public async Task Host_WithTheDocumentedRights_StartsAndWrites_ButCannotCreate()
    {
        // Arrange
        var (owner, runtime) = await CreateAsync("rights");
        await using var _ = owner;
        var runId = Guid.NewGuid();
        var deliveries = new SqlWebhookRejectionStore(runtime);

        // Act
        await MigrateAsync(runtime);
        await new SqlFlowRunStore(runtime).StartRunAsync(Guid.NewGuid(), "Flow", runId, "manual", null, null);
        await deliveries.WriteAsync(new WebhookRejectionRecord { Reason = "new", ReceivedAt = DateTimeOffset.UtcNow, StatusCode = 401 });
        await deliveries.WriteAsync(new WebhookRejectionRecord { Reason = "old", ReceivedAt = DateTimeOffset.UtcNow.AddDays(-31), StatusCode = 401 });
        await using var connection = new SqlConnection(runtime);
        var deleted = await connection.ExecuteAsync(DocumentedSql.Block(Checklist, "-- SQL Server\nDELETE TOP"));
        var create = await Record.ExceptionAsync(() => connection.ExecuteAsync("CREATE TABLE Mine (Id INT)"));

        // Assert
        Assert.Equal("Running", (await new SqlFlowRunStore(runtime).GetRunAsync(runId))!.Status);
        Assert.Equal(1, deleted);
        Assert.Equal(262, Assert.IsType<SqlException>(create).Number);
    }

    [Fact]
    public async Task DocumentedStatements_UpgradeASchemaOf200()
    {
        // Arrange - take away what 2.0.1 and 2.2.0 have added.
        var (owner, runtime) = await CreateAsync("upgrade");
        await using var _ = owner;
        var complete = await SchemaOf(owner);
        await owner.ExecuteAsync(
            """
            DROP TABLE FlowLoopProgress; DROP TABLE FlowManifestVersions; DROP TABLE FlowStepParks;
            ALTER TABLE FlowRuns DROP COLUMN ManifestHash, FlowVersion;
            ALTER TABLE FlowServers DROP COLUMN HonoursPins;
            ALTER TABLE FlowStepDispatches DROP COLUMN DispatchToken;
            """);

        // Act
        var before = await Record.ExceptionAsync(() => MigrateAsync(runtime));
        await owner.ExecuteAsync(DocumentedSql.Block(Checklist, "-- SQL Server, 2.0.1"));
        await owner.ExecuteAsync(DocumentedSql.Block("manifest-pinning.md", "-- SQL Server"));
        var after = await Record.ExceptionAsync(() => MigrateAsync(runtime));

        // Assert - a host that may not create the missing parts does not start, and the statements give the schema that the migrator makes.
        Assert.NotNull(before);
        Assert.Null(after);
        Assert.Equal(complete, await SchemaOf(owner));
    }

    [Fact]
    public async Task DocumentedStatement_AfterARestore_HasTheLostStepsSentAgain()
    {
        // Arrange - the restored database says that the steps were sent, and the queue has no message for them. One of them is done, one run is over.
        var (owner, runtime) = await CreateAsync("restored");
        await using var _ = owner;
        var store = new SqlFlowRunStore(runtime);
        var (flowId, open, over) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        foreach (var runId in new[] { open, over })
        {
            await store.StartRunAsync(flowId, "Flow", runId, "manual", null, null);
            foreach (var step in new[] { "done", "lost" })
            {
                await store.TryRecordDispatchAsync(runId, step);
                await store.AnnotateDispatchAsync(runId, step, "job-1");
            }

            await store.RecordStepStartAsync(runId, "done", "Work", null, "job-1");
            await store.RecordStepCompleteAsync(runId, "done", "Succeeded", null, null);
        }

        await store.CompleteRunAsync(over, "Cancelled");

        // Act
        var before = await store.LeaseUnsentDispatchesAsync(TimeSpan.Zero, 10);
        await owner.ExecuteAsync(DocumentedSql.Block(Checklist, "-- SQL Server, after a restore"));
        var after = await store.LeaseUnsentDispatchesAsync(TimeSpan.Zero, 10);

        // Assert
        Assert.Empty(before);
        Assert.Equal((open, "lost"), Assert.Single(after.Select(d => (d.RunId, d.StepKey))));
    }
}
