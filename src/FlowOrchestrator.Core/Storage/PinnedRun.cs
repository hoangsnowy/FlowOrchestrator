namespace FlowOrchestrator.Core.Storage;

/// <summary>A run to start pinned to a manifest version. See <see cref="IFlowManifestPinStore.StartPinnedRunAsync"/>.</summary>
public sealed record PinnedRunStart
{
    /// <summary>The flow.</summary>
    public required Guid FlowId { get; init; }

    /// <summary>The name of the flow, stored with the run.</summary>
    public required string FlowName { get; init; }

    /// <summary>The run.</summary>
    public required Guid RunId { get; init; }

    /// <summary>The trigger that started it.</summary>
    public required string TriggerKey { get; init; }

    /// <summary>The trigger payload as JSON.</summary>
    public string? TriggerDataJson { get; init; }

    /// <summary>The runtime's id of the job that started it.</summary>
    public string? JobId { get; init; }

    /// <summary>The run that this one repeats.</summary>
    public Guid? SourceRunId { get; init; }

    /// <summary>The version it stays on; saved before (<see cref="IFlowManifestPinStore.SaveVersionAsync"/>).</summary>
    public required string ManifestHash { get; init; }

    /// <summary>The <c>Version</c> of the flow class that started it.</summary>
    public required string FlowVersion { get; init; }
}

/// <summary>What <see cref="IFlowManifestPinStore.StartPinnedRunAsync"/> did.</summary>
public enum PinnedRunStartResult
{
    /// <summary>The run was created.</summary>
    Started,

    /// <summary>The run exists already, for the same flow and version: an earlier call went through although it reported an error.</summary>
    AlreadyStarted,

    /// <summary>The id belongs to a run of another flow, or on another version, or on none. Nothing was changed.</summary>
    RunIdInUse
}

/// <summary>Which manifest a run is executed from. Read once for each delivery of a step.</summary>
public readonly record struct RunPin
{
    /// <summary>Whether the store has the run.</summary>
    public bool RunExists { get; init; }

    /// <summary>The version the run is pinned to, or <see langword="null"/> when it follows the latest manifest.</summary>
    public string? ManifestHash { get; init; }

    /// <summary>The <c>Version</c> of the flow class that started the run, or <see langword="null"/> when it was not started pinned.</summary>
    public string? FlowVersion { get; init; }

    /// <summary>Whether a step of the run is parked.</summary>
    public bool HasParks { get; init; }
}

/// <summary>What <see cref="IFlowManifestPinStore.TryUnpinRunAsync"/> did.</summary>
public enum UnpinRunResult
{
    /// <summary>The run follows the latest manifest from now on.</summary>
    Unpinned,

    /// <summary>It did so already. Its parked steps were made due again.</summary>
    AlreadyUnpinned,

    /// <summary>The run is pinned to another version than the caller expected. Nothing was changed.</summary>
    Conflict,

    /// <summary>The run has ended. Nothing was changed.</summary>
    NotRunning,

    /// <summary>There is no such run.</summary>
    NotFound
}

/// <summary>How many running runs are pinned.</summary>
public sealed record PinnedRunCounts
{
    /// <summary>Of the flows the caller named.</summary>
    public required int OfRegisteredFlows { get; init; }

    /// <summary>Of any other flow: its class was removed, or another application shares the database.</summary>
    public required int OfOtherFlows { get; init; }
}
