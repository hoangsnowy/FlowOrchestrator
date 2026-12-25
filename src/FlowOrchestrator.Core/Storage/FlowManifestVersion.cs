namespace FlowOrchestrator.Core.Storage;

/// <summary>One version of a flow's steps, as stored for the runs that are pinned to it. Never changed once it is stored.</summary>
public sealed record FlowManifestVersion
{
    /// <summary>The flow.</summary>
    public required Guid FlowId { get; init; }

    /// <summary>The name of the version: SHA-256 of <see cref="SnapshotJson"/>, in 64 lower-case hexadecimal digits.</summary>
    public required string ManifestHash { get; init; }

    /// <summary>The <c>Version</c> of the flow class when the version was first stored. A label; two versions can have the same.</summary>
    public required string FlowVersion { get; init; }

    /// <summary>The format of <see cref="SnapshotJson"/>; <c>1</c> for <c>fo-manifest/1</c>.</summary>
    public required byte FormatVersion { get; init; }

    /// <summary>The steps. Returned byte for byte as it was saved, because the hash is computed again when it is read.</summary>
    public required string SnapshotJson { get; init; }

    /// <summary>When the version was first stored, by the store's clock. Ignored when saving.</summary>
    public DateTimeOffset CreatedAt { get; init; }
}

/// <summary>A stored version of a flow, and how many runs are still on it.</summary>
public sealed record FlowVersionUsage
{
    /// <summary>The name of the version.</summary>
    public required string ManifestHash { get; init; }

    /// <summary>The <c>Version</c> of the flow class when the version was first stored.</summary>
    public required string FlowVersion { get; init; }

    /// <summary>When the version was first stored.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Runs pinned to the version that have not ended. At zero, handlers that only this version uses can be removed.</summary>
    public required int ActiveRuns { get; init; }
}
