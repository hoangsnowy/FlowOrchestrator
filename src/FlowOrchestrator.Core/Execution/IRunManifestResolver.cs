using FlowOrchestrator.Core.Abstractions;

namespace FlowOrchestrator.Core.Execution;

/// <summary>Finds the steps that a run is executed from: those of the version it is pinned to, or the registered ones.</summary>
/// <remarks>
/// Registered by <c>AddFlowOrchestrator()</c>. On a host without <c>UseManifestPinning()</c> it answers with the registered flow for every run and reads
/// nothing, because that is what such a host executes.
/// </remarks>
public interface IRunManifestResolver
{
    /// <summary>Resolves the flow of a run.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="flowId">Its flow.</param>
    /// <param name="cancellationToken">Cancels the caller's wait, not a read that others wait for too.</param>
    /// <returns>The flow, or why there is none. A store that cannot be read throws.</returns>
    ValueTask<RunManifest> ResolveAsync(Guid runId, Guid flowId, CancellationToken cancellationToken = default);
}

/// <summary>The outcome of <see cref="IRunManifestResolver.ResolveAsync"/>.</summary>
public enum RunManifestStatus
{
    /// <summary><see cref="RunManifest.Flow"/> has the steps the run is executed from.</summary>
    Resolved,

    /// <summary>This host does not register the flow.</summary>
    FlowNotRegistered,

    /// <summary>The run is pinned to a version that is not stored, or that this version of the library cannot read.</summary>
    VersionMissing,

    /// <summary>The run is pinned to a version whose stored text does not match its hash. It is never executed.</summary>
    IntegrityMismatch
}

/// <summary>What a run is executed from.</summary>
public sealed record RunManifest
{
    /// <summary>Whether <see cref="Flow"/> could be found.</summary>
    public required RunManifestStatus Status { get; init; }

    /// <summary>
    /// The flow: the registered one, or for a pinned run a view of it with the steps of the run's version. <see langword="null"/> unless
    /// <see cref="Status"/> is <see cref="RunManifestStatus.Resolved"/>.
    /// </summary>
    public IFlowDefinition? Flow { get; init; }

    /// <summary>The version the run is pinned to, or <see langword="null"/> when it follows the latest manifest.</summary>
    public string? ManifestHash { get; init; }

    /// <summary>What exactly is wrong when there is no flow.</summary>
    public string? Detail { get; init; }

    /// <summary>Whether a step of the run is parked.</summary>
    public bool HasParks { get; init; }
}
