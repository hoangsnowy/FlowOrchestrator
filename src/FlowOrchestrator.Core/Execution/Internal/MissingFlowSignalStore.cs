using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.Core.Execution.Internal;

/// <summary>
/// Stands in for the <see cref="IFlowSignalStore"/> that a custom storage backend has not registered. Such a host runs every flow without <c>WaitForSignal</c>;
/// a step of that type fails, and a signal is refused, with a message that says what is missing.
/// </summary>
internal sealed class MissingFlowSignalStore : IFlowSignalStore
{
    private static NotSupportedException Missing()
        => new($"WaitForSignal needs an {nameof(IFlowSignalStore)}, and the storage backend of this host has not registered one.");

    /// <inheritdoc/>
    public ValueTask RegisterWaiterAsync(Guid runId, string stepKey, string signalName, DateTimeOffset? expiresAt, CancellationToken ct = default) => throw Missing();

    /// <inheritdoc/>
    public ValueTask<SignalDeliveryResult> DeliverSignalAsync(Guid runId, string signalName, string payloadJson, CancellationToken ct = default) => throw Missing();

    /// <inheritdoc/>
    public ValueTask<FlowSignalWaiter?> GetWaiterAsync(Guid runId, string stepKey, CancellationToken ct = default) => throw Missing();

    /// <inheritdoc/>
    public ValueTask RemoveWaiterAsync(Guid runId, string stepKey, CancellationToken ct = default) => throw Missing();
}
