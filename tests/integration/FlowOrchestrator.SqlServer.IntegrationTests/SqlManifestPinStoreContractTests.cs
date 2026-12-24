using FlowOrchestrator.Testing.Shared;

namespace FlowOrchestrator.SqlServer.Tests;

/// <summary><see cref="ManifestPinStoreContract"/> against a real SQL Server, with locking read committed (its default).</summary>
public sealed class SqlManifestPinStoreContractTests(SqlServerFixture fixture) : ManifestPinStoreContract, IClassFixture<SqlServerFixture>
{
    internal override FrontierStores CreateStores() => SqlTransitionStores.Create(fixture.ConnectionString);
}

/// <summary>The same with <c>READ_COMMITTED_SNAPSHOT</c>, the default of Azure SQL.</summary>
public sealed class SqlManifestPinStoreContractSnapshotTests(SqlServerFixture fixture)
    : ManifestPinStoreContract, IClassFixture<SqlServerFixture>, IAsyncLifetime
{
    private string _connectionString = string.Empty;

    /// <inheritdoc/>
    public async ValueTask InitializeAsync()
        => _connectionString = await SqlTransitionStores.EnsureSnapshotDatabaseAsync(fixture.ConnectionString);

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    internal override FrontierStores CreateStores() => SqlTransitionStores.Create(_connectionString);
}
