using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Core.Execution.Internal;

/// <summary>Releases runs from their manifest version.</summary>
internal sealed class FlowRunPinService : IFlowRunPinService
{
    private readonly IFlowEventNotifier _eventNotifier;
    private readonly ILogger<FlowRunPinService> _logger;
    private readonly IFlowManifestPinStore? _store;

    /// <summary>Creates the service.</summary>
    /// <param name="eventNotifier">Told about a run that was released.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="store">The pin store, or <see langword="null"/> when the storage backend has none.</param>
    public FlowRunPinService(IFlowEventNotifier eventNotifier, ILogger<FlowRunPinService> logger, IFlowManifestPinStore? store = null)
    {
        _eventNotifier = eventNotifier;
        _logger = logger;
        _store = store;
    }

    /// <inheritdoc/>
    public async Task<UnpinRunResult> UnpinAsync(Guid runId, string expectedManifestHash, string? requestedBy = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedManifestHash);
        if (_store is null)
        {
            throw new InvalidOperationException($"The storage backend does not pin runs: no {nameof(IFlowManifestPinStore)} is registered.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        // CancellationToken.None: a caller that goes away while the write commits must not be told that nothing happened.
        var result = await _store.TryUnpinRunAsync(runId, expectedManifestHash, CancellationToken.None).ConfigureAwait(false);
        if (result != UnpinRunResult.Unpinned)
        {
            return result;
        }

        PinningLog.RunUnpinned(_logger, runId, expectedManifestHash, requestedBy ?? "(unknown)");
        try
        {
            await _eventNotifier.PublishAsync(new RunUnpinnedEvent { RunId = runId, ManifestHash = expectedManifestHash }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The run is released; a notifier cannot change that.
            EngineLog.EventNotifierFailed(_logger, ex, "run.unpinned");
        }

        return result;
    }
}
