using FlowOrchestrator.InMemory;
using FlowOrchestrator.Testing.Shared;

namespace FlowOrchestrator.InMemory.Tests;

/// <summary><see cref="RunTransitionStoreContract"/> against the in-memory store.</summary>
public sealed class InMemoryRunTransitionStoreContractTests : RunTransitionStoreContract
{
    /// <inheritdoc/>
    protected override int Repetitions => 2000;

    internal override FrontierStores CreateStores()
    {
        var store = new InMemoryFlowRunStore();
        return new FrontierStores(store, store, store, new InMemoryOutputsRepository());
    }
}
