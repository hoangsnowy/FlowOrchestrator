using Dapper;
using FlowOrchestrator.Testing.Shared;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowOrchestrator.SqlServer.Tests;

/// <summary><see cref="RunTransitionStoreContract"/> against a real SQL Server, with locking read committed (its default).</summary>
public sealed class SqlRunTransitionStoreContractTests(SqlServerFixture fixture) : RunTransitionStoreContract, IClassFixture<SqlServerFixture>
{
    internal override FrontierStores CreateStores() => SqlTransitionStores.Create(fixture.ConnectionString);
}

/// <summary>
/// The same with <c>READ_COMMITTED_SNAPSHOT</c>, the default of Azure SQL: a plain read does not wait for an uncommitted row, so the
/// order of the statements has to do what the locks do otherwise.
/// </summary>
public sealed class SqlRunTransitionStoreContractSnapshotTests(SqlServerFixture fixture)
    : RunTransitionStoreContract, IClassFixture<SqlServerFixture>, IAsyncLifetime
{
    private const string Database = "transitions_rcsi";
    private string _connectionString = string.Empty;

    /// <inheritdoc/>
    public async ValueTask InitializeAsync()
    {
        _connectionString = new SqlConnectionStringBuilder(fixture.ConnectionString) { InitialCatalog = Database }.ConnectionString;
        await using var master = new SqlConnection(fixture.ConnectionString);
        if (await master.ExecuteScalarAsync<int?>("SELECT DB_ID(@Database)", new { Database }) is not null)
        {
            return;
        }

        await master.ExecuteAsync($"CREATE DATABASE [{Database}]; ALTER DATABASE [{Database}] SET READ_COMMITTED_SNAPSHOT ON;");
        var migrator = new FlowOrchestratorSqlMigrator(_connectionString, NullLogger<FlowOrchestratorSqlMigrator>.Instance);
        await migrator.StartAsync(CancellationToken.None);
        await migrator.BackgroundIndexBuild;
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    internal override FrontierStores CreateStores() => SqlTransitionStores.Create(_connectionString);
}

/// <summary>Creates the stores over one database.</summary>
internal static class SqlTransitionStores
{
    public static FrontierStores Create(string connectionString)
    {
        var store = new SqlFlowRunStore(connectionString);
        return new FrontierStores(store, store, store, new SqlOutputsRepository(connectionString));
    }
}
