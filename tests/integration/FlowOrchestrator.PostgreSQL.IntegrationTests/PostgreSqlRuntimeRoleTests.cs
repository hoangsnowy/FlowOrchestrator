using System.Text.RegularExpressions;
using Dapper;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace FlowOrchestrator.PostgreSQL.Tests;

/// <summary>
/// A database whose schema is owned by somebody else: the account of the host reads and writes, and may not create anything. The statements are those of
/// "Owning DDL changes" in the production checklist.
/// </summary>
public sealed class PostgreSqlRuntimeRoleTests(PostgreSqlFixture fixture) : IClassFixture<PostgreSqlFixture>
{
    private const string Checklist = "production-checklist.md";

    private static async Task<string> SchemaOf(NpgsqlConnection connection)
    {
        var columns = await connection.QueryAsync<string>(
            """
            SELECT format('%s.%s %s(%s) %s %s', table_name, column_name, data_type, character_maximum_length, is_nullable, column_default)
            FROM information_schema.columns WHERE table_schema = 'public' ORDER BY table_name, column_name
            """);
        var indexes = await connection.QueryAsync<string>("SELECT indexdef FROM pg_indexes WHERE schemaname = 'public' ORDER BY indexdef");
        return string.Join('\n', columns.Concat(indexes));
    }

    private static async Task MigrateAsync(string connectionString)
    {
        var migrator = new PostgreSqlFlowOrchestratorMigrator(connectionString, NullLogger<PostgreSqlFlowOrchestratorMigrator>.Instance);
        await migrator.StartAsync(CancellationToken.None);
        await migrator.BackgroundIndexBuild;
    }

    /// <summary>A database of its own with the schema of this version, and a role that has got its rights as documented.</summary>
    private async Task<(NpgsqlConnection Owner, string Runtime)> CreateAsync(string database)
    {
        await using (var server = new NpgsqlConnection(fixture.ConnectionString))
        {
            await server.ExecuteAsync($"CREATE DATABASE {database}");
        }

        var settings = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = database };
        await MigrateAsync(settings.ToString());
        var owner = new NpgsqlConnection(settings.ToString());
        var grants = DocumentedSql.Block(Checklist, "-- PostgreSQL, as the owner of the tables").Replace("'…'", "'secret'", StringComparison.Ordinal).Replace("flow_runtime", $"{database}_runtime", StringComparison.Ordinal);
        await owner.ExecuteAsync(grants);
        return (owner, new NpgsqlConnectionStringBuilder(settings.ToString()) { Username = $"{database}_runtime", Password = "secret" }.ToString());
    }

    [Fact]
    public async Task Host_WithTheDocumentedRights_StartsAndWrites_ButCannotCreate()
    {
        // Arrange
        var (owner, runtime) = await CreateAsync("rights");
        await using var _ = owner;
        var runId = Guid.NewGuid();
        var deliveries = new PostgreSqlWebhookRejectionStore(runtime);

        // Act
        await MigrateAsync(runtime);
        await new PostgreSqlFlowRunStore(runtime).StartRunAsync(Guid.NewGuid(), "Flow", runId, "manual", null, null);
        await deliveries.WriteAsync(new WebhookRejectionRecord { Reason = "new", ReceivedAt = DateTimeOffset.UtcNow, StatusCode = 401 });
        await deliveries.WriteAsync(new WebhookRejectionRecord { Reason = "old", ReceivedAt = DateTimeOffset.UtcNow.AddDays(-31), StatusCode = 401 });
        await using var connection = new NpgsqlConnection(runtime);
        var deleted = await connection.ExecuteAsync(DocumentedSql.Block(Checklist, "-- PostgreSQL\nDELETE FROM webhook_rejections"));
        var withoutRights = await connection.QueryAsync<string>(
            "SELECT relname FROM pg_class WHERE relkind = 'r' AND relnamespace = 'public'::regnamespace AND NOT (has_table_privilege(oid, 'SELECT') AND has_table_privilege(oid, 'INSERT') AND has_table_privilege(oid, 'UPDATE') AND has_table_privilege(oid, 'DELETE'))");
        var create = await Record.ExceptionAsync(() => connection.ExecuteAsync("CREATE TABLE mine (id INT)"));

        // Assert
        Assert.Equal("Running", (await new PostgreSqlFlowRunStore(runtime).GetRunAsync(runId))!.Status);
        Assert.Equal(1, deleted);
        Assert.Empty(withoutRights);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, Assert.IsType<PostgresException>(create).SqlState);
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
            DROP TABLE flow_loop_progress; DROP TABLE flow_manifest_versions; DROP TABLE flow_step_parks;
            ALTER TABLE flow_runs DROP COLUMN manifest_hash, DROP COLUMN flow_version;
            ALTER TABLE flow_servers DROP COLUMN honours_pins;
            ALTER TABLE flow_step_dispatches DROP COLUMN dispatch_token;
            """);

        // Act
        var before = await Record.ExceptionAsync(() => MigrateAsync(runtime));
        await owner.ExecuteAsync(DocumentedSql.Block(Checklist, "-- PostgreSQL, 2.0.1"));
        await owner.ExecuteAsync(DocumentedSql.Block("manifest-pinning.md", "-- PostgreSQL"));
        await owner.ExecuteAsync("GRANT SELECT, INSERT, UPDATE, DELETE ON flow_loop_progress, flow_manifest_versions, flow_step_parks TO upgrade_runtime");
        var after = await Record.ExceptionAsync(() => MigrateAsync(runtime));

        // Assert - a host that may not create the missing parts does not start, and the statements give the schema that the migrator makes.
        Assert.NotNull(before);
        Assert.Null(after);
        Assert.Equal(complete, await SchemaOf(owner));
    }

    [Fact]
    public void EveryTableOfTheScript_IsGuarded()
    {
        // Arrange
        var script = PostgreSqlFlowOrchestratorMigrator.MigrationSql;

        // Act
        var tables = Regex.Count(script, "CREATE TABLE");
        var guards = Regex.Count(script, @"IF to_regclass\(quote_ident\(current_schema\(\)\) \|\| '\.\w+'\) IS NULL THEN\s+CREATE TABLE");

        // Assert
        Assert.NotEqual(0, tables);
        Assert.Equal(tables, guards);
    }

    [Fact]
    public async Task SecondInstallation_InASchemaOfItsOwn_GetsItsOwnTables()
    {
        // Arrange - "public" has an installation, and is in the search_path of the second one, for its extensions.
        var (owner, _) = await CreateAsync("tenants");
        await using var __ = owner;
        await owner.ExecuteAsync("CREATE SCHEMA tenant_b");
        var second = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = "tenants", SearchPath = "tenant_b,public" }.ToString();

        // Act
        await MigrateAsync(second);
        await new PostgreSqlFlowRunStore(second).StartRunAsync(Guid.NewGuid(), "Flow", Guid.NewGuid(), "manual", null, null);

        // Assert
        var tables = (await owner.QueryAsync<(string Schema, string Table)>("SELECT schemaname, tablename FROM pg_tables WHERE schemaname IN ('public', 'tenant_b')")).ToLookup(t => t.Schema, t => t.Table);
        Assert.Equal(tables["public"].Order(), tables["tenant_b"].Order());
        Assert.Equal(0, await owner.ExecuteScalarAsync<long>("SELECT count(*) FROM public.flow_runs"));
        Assert.Equal(1, await owner.ExecuteScalarAsync<long>("SELECT count(*) FROM tenant_b.flow_runs"));
    }

    [Fact]
    public async Task DocumentedStatement_AfterARestore_HasTheLostStepsSentAgain()
    {
        // Arrange - the restored database says that the steps were sent, and the queue has no message for them. One of them is done, one run is over.
        var (owner, runtime) = await CreateAsync("restored");
        await using var _ = owner;
        var store = new PostgreSqlFlowRunStore(runtime);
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
        await owner.ExecuteAsync(DocumentedSql.Block(Checklist, "-- PostgreSQL, after a restore"));
        var after = await store.LeaseUnsentDispatchesAsync(TimeSpan.Zero, 10);

        // Assert
        Assert.Empty(before);
        Assert.Equal((open, "lost"), Assert.Single(after.Select(d => (d.RunId, d.StepKey))));
    }

    [Fact]
    public async Task SchemaWithCapitals_HasItsIndexesFound()
    {
        // Arrange - an index that an interrupted build has left invalid is only repaired when it is found.
        var (owner, _) = await CreateAsync("capitals");
        await using var __ = owner;
        await owner.ExecuteAsync("CREATE SCHEMA \"MySchema\"");
        var settings = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = "capitals", SearchPath = "\"MySchema\"" }.ToString();
        await MigrateAsync(settings);
        await using var connection = new NpgsqlConnection(settings);

        // Act
        var isValid = await connection.ExecuteScalarAsync<bool?>(PostgreSqlFlowOrchestratorMigrator.OpenStepIndexStateSql);

        // Assert
        Assert.True(isValid);
    }
}
