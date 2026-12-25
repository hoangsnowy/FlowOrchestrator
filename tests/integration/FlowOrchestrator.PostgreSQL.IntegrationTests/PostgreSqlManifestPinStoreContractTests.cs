using FlowOrchestrator.Testing.Shared;

namespace FlowOrchestrator.PostgreSQL.Tests;

/// <summary><see cref="ManifestPinStoreContract"/> against a real PostgreSQL.</summary>
public sealed class PostgreSqlManifestPinStoreContractTests(PostgreSqlFixture fixture) : ManifestPinStoreContract, IClassFixture<PostgreSqlFixture>
{
    internal override FrontierStores CreateStores()
    {
        var store = new PostgreSqlFlowRunStore(fixture.ConnectionString);
        return new FrontierStores(store, store, store, new PostgreSqlOutputsRepository(fixture.ConnectionString));
    }
}
