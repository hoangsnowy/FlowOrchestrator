using FlowOrchestrator.Core.Abstractions;

namespace FlowOrchestrator.Core.Execution.Internal;

/// <summary>
/// A registered flow with the steps of one stored version: what the engine and the handlers see of a flow while they work on a run that
/// is pinned to that version.
/// </summary>
/// <remarks>
/// One instance per version and process, shared by all runs of the version, because the planner caches what it knows about a flow by
/// instance. Never registered, and never compared with the registered manifest.
/// </remarks>
internal sealed class PinnedFlowDefinition : IFlowDefinition
{
    private readonly FlowManifest _manifest;

    /// <summary>Creates the view of one version.</summary>
    /// <param name="registered">The flow as this process registered it.</param>
    /// <param name="version">The <see cref="IFlowDefinition.Version"/> that the flow had when the version was stored.</param>
    /// <param name="manifestHash">The name of the version.</param>
    /// <param name="steps">The steps read back from its snapshot.</param>
    public PinnedFlowDefinition(IFlowDefinition registered, string version, string manifestHash, StepCollection steps)
    {
        Registered = registered;
        Version = version;
        ManifestHash = manifestHash;
        _manifest = new FlowManifest { Triggers = registered.Manifest.Triggers, Steps = steps };
    }

    /// <summary>The flow as this process registered it, maybe with other steps.</summary>
    public IFlowDefinition Registered { get; }

    /// <summary>The name of the version: the hash of its snapshot.</summary>
    public string ManifestHash { get; }

    /// <inheritdoc/>
    public Guid Id => Registered.Id;

    /// <inheritdoc/>
    public string Version { get; }

    /// <inheritdoc/>
    /// <remarks>The steps are those of the version; the triggers are the registered ones, which a run that has started does not use.</remarks>
    /// <exception cref="NotSupportedException">On set: a stored version does not change.</exception>
    public FlowManifest Manifest
    {
        get => _manifest;
        set => throw new NotSupportedException("The manifest of a pinned run cannot be replaced.");
    }
}
