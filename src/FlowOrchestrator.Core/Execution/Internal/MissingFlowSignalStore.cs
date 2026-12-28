using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.Core.Execution.Internal;

/// <summary>
/// Stands in for the <see cref="IFlowSignalStore"/> that a custom storage backend has not registered. Nothing waits on such a host: a <c>WaitForSignal</c> step fails with a
/// message that says what is missing, and a signal finds no waiter.
/// </summary>
/// <remarks>Only the registration of a waiter throws. The engine asks for a waiter at the retry of every step, whatever its type.</remarks>
internal sealed class MissingFlowSignalStore : IFlowSignalStore
{
    /// <inheritdoc/>
    public ValueTask RegisterWaiterAsync(Guid runId, string stepKey, string signalName, DateTimeOffset? expiresAt, CancellationToken ct = default)
        => throw new NotSupportedException($"WaitForSignal needs an {nameof(IFlowSignalStore)}, and the storage backend of this host has not registered one.");

    /// <inheritdoc/>
    public ValueTask<SignalDeliveryResult> DeliverSignalAsync(Guid runId, string signalName, string payloadJson, CancellationToken ct = default)
        => new(new SignalDeliveryResult(SignalDeliveryStatus.NotFound, null, null));

    /// <inheritdoc/>
    public ValueTask<FlowSignalWaiter?> GetWaiterAsync(Guid runId, string stepKey, CancellationToken ct = default) => new((FlowSignalWaiter?)null);

    /// <inheritdoc/>
    public ValueTask RemoveWaiterAsync(Guid runId, string stepKey, CancellationToken ct = default) => ValueTask.CompletedTask;
}
