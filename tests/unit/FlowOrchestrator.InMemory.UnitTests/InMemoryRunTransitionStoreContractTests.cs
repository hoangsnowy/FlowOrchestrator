using FlowOrchestrator.InMemory;
using FlowOrchestrator.Testing.Shared;

namespace FlowOrchestrator.InMemory.Tests;

/// <summary><see cref="RunTransitionStoreContract"/> against the in-memory store.</summary>
public sealed class InMemoryRunTransitionStoreContractTests : RunTransitionStoreContract
{
    /// <inheritdoc/>
    protected override int Repetitions => 2000;

    /// <inheritdoc/>
    /// <remarks>The store reads the clock of this process, which moves on within microseconds; a timer would take 15 ms, 2000 times.</remarks>
    protected override Task WaitForTheClockAsync()
    {
        var now = DateTimeOffset.UtcNow;
        SpinWait.SpinUntil(() => DateTimeOffset.UtcNow > now);
        return Task.CompletedTask;
    }

    internal override FrontierStores CreateStores()
    {
        var store = new InMemoryFlowRunStore();
        return new FrontierStores(store, store, store, new InMemoryOutputsRepository()) { Signals = new InMemoryFlowSignalStore(store) };
    }
}
