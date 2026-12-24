using FlowOrchestrator.Testing.Shared;

namespace FlowOrchestrator.PostgreSQL.Tests;

/// <summary><see cref="RunTransitionStoreContract"/> against a real PostgreSQL.</summary>
public sealed class PostgreSqlRunTransitionStoreContractTests(PostgreSqlFixture fixture) : RunTransitionStoreContract, IClassFixture<PostgreSqlFixture>
{
    internal override FrontierStores CreateStores()
    {
        var store = new PostgreSqlFlowRunStore(fixture.ConnectionString);
        return new FrontierStores(store, store, store, new PostgreSqlOutputsRepository(fixture.ConnectionString));
    }
}
