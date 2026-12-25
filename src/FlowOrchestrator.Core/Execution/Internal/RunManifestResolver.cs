using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.Core.Execution.Internal;

/// <summary>Resolves the steps of runs through the pin store and the versions this process holds.</summary>
internal sealed class RunManifestResolver : IRunManifestResolver
{
    private readonly FlowRegistry _flows;
    private readonly PinnedManifests _manifests;
    private readonly IFlowManifestPinStore? _store;

    /// <summary>Creates a resolver.</summary>
    /// <param name="flows">The registered flows.</param>
    /// <param name="manifests">The versions this process holds.</param>
    /// <param name="store">The pin store, or <see langword="null"/> when the storage backend has none.</param>
    public RunManifestResolver(FlowRegistry flows, PinnedManifests manifests, IFlowManifestPinStore? store = null)
    {
        _flows = flows;
        _manifests = manifests;
        _store = store;
    }

    /// <inheritdoc/>
    public async ValueTask<RunManifest> ResolveAsync(Guid runId, Guid flowId, CancellationToken cancellationToken = default)
    {
        if (!_flows.TryGetFlow(flowId, out var registered))
        {
            return new RunManifest { Status = RunManifestStatus.FlowNotRegistered, Detail = $"Flow {flowId} is not registered in this host." };
        }

        if (!_manifests.Options.Enabled || _store is null)
        {
            return new RunManifest { Status = RunManifestStatus.Resolved, Flow = registered };
        }

        var pin = await _store.GetRunPinAsync(runId, cancellationToken).ConfigureAwait(false);
        if (pin.ManifestHash is null)
        {
            return new RunManifest { Status = RunManifestStatus.Resolved, Flow = registered, HasParks = pin.HasParks };
        }

        var manifest = await _manifests.GetAsync(_store, registered, pin, cancellationToken).ConfigureAwait(false);
        return pin.HasParks ? manifest with { HasParks = true } : manifest;
    }
}
