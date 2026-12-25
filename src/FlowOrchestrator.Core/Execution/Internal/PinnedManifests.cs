using System.Collections.Concurrent;
using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Core.Execution.Internal;

/// <summary>
/// The manifest versions this process knows: the current one of every flow it pins, and every other one that a run it worked on is
/// pinned to. One instance per host.
/// </summary>
/// <remarks>
/// A version never changes, so an entry is never replaced, and none is dropped: there are as many as versions with runs still in flight.
/// A lookup is one dictionary read. A version that could not be loaded is not remembered; the next delivery tries again.
/// </remarks>
internal sealed class PinnedManifests
{
    private readonly ConcurrentDictionary<(Guid FlowId, string Hash, string Version), Lazy<Task<RunManifest>>> _versions = new();
    private readonly ConcurrentDictionary<Guid, CurrentVersion> _current = new();
    private readonly ILogger<PinnedManifests> _logger;

    /// <summary>Creates an empty set.</summary>
    /// <param name="options">Which flows are pinned.</param>
    /// <param name="logger">Logger.</param>
    public PinnedManifests(ManifestPinningOptions options, ILogger<PinnedManifests> logger)
    {
        Options = options;
        _logger = logger;
    }

    /// <summary>Which flows are pinned, and the settings of the park sweep.</summary>
    public ManifestPinningOptions Options { get; }

    /// <summary>How many versions are held.</summary>
    public int Count => _versions.Count;

    /// <summary>The current version of a flow that this host pins.</summary>
    /// <param name="registered">The registered flow.</param>
    /// <returns>The version, computed once per flow.</returns>
    /// <exception cref="InvalidOperationException">The manifest has a value that cannot be stored. The message names every one.</exception>
    public CurrentVersion GetCurrent(IFlowDefinition registered)
        => _current.GetOrAdd(registered.Id, static (_, args) => args.Self.CreateCurrent(args.registered), (Self: this, registered));

    private CurrentVersion CreateCurrent(IFlowDefinition registered)
    {
        var snapshot = ManifestSnapshot.TryCreate(registered.Manifest.Steps, out var errors)
            ?? throw new InvalidOperationException($"Flow '{registered.DisplayName()}' ({registered.Id}) cannot be pinned: {string.Join(" ", errors)}");
        var view = new PinnedFlowDefinition(registered, registered.Version, snapshot.Hash, snapshot.Steps);
        var manifest = Resolved(view);
        _versions.TryAdd((registered.Id, snapshot.Hash, registered.Version), new Lazy<Task<RunManifest>>(Task.FromResult(manifest)));
        return new CurrentVersion(view, new FlowManifestVersion
        {
            FlowId = registered.Id,
            ManifestHash = snapshot.Hash,
            FlowVersion = registered.Version,
            FormatVersion = ManifestSnapshot.FormatVersion,
            SnapshotJson = snapshot.Json
        });
    }

    /// <summary>Returns the view of the version a run is pinned to.</summary>
    /// <param name="store">Where versions are stored.</param>
    /// <param name="registered">The registered flow.</param>
    /// <param name="pin">The run's pin; it has a hash.</param>
    /// <param name="cancellationToken">Ends this caller's wait. The read goes on for the others that wait for the same version.</param>
    /// <returns>The view, or why there is none.</returns>
    public ValueTask<RunManifest> GetAsync(IFlowManifestPinStore store, IFlowDefinition registered, RunPin pin, CancellationToken cancellationToken)
    {
        var key = (registered.Id, pin.ManifestHash!, pin.FlowVersion ?? registered.Version);
        // Only a version that was found: when every caller gave up during the read, nobody was left to remove an answer that says it is missing.
        if (_versions.TryGetValue(key, out var known) && known.Value.IsCompletedSuccessfully && known.Value.Result.Status == RunManifestStatus.Resolved)
        {
            return ValueTask.FromResult(known.Value.Result);
        }

        return LoadAsync(store, registered, key, cancellationToken);
    }

    private async ValueTask<RunManifest> LoadAsync(
        IFlowManifestPinStore store, IFlowDefinition registered, (Guid FlowId, string Hash, string Version) key, CancellationToken cancellationToken)
    {
        var entry = _versions.GetOrAdd(key, new Lazy<Task<RunManifest>>(() => ReadAsync(store, registered, key.Hash, key.Version)));
        try
        {
            var manifest = await entry.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (manifest.Status != RunManifestStatus.Resolved)
            {
                _versions.TryRemove(KeyValuePair.Create(key, entry));
            }

            return manifest;
        }
        catch (Exception) when (entry.Value.IsFaulted || entry.Value.IsCanceled)
        {
            // Never remembered; rethrown for the caller to hand the message back.
            _versions.TryRemove(KeyValuePair.Create(key, entry));
            throw;
        }
    }

    private async Task<RunManifest> ReadAsync(IFlowManifestPinStore store, IFlowDefinition registered, string hash, string version)
    {
        // CancellationToken.None: others may be waiting for the same version.
        var stored = await store.GetVersionAsync(registered.Id, hash, CancellationToken.None).ConfigureAwait(false);
        if (stored is null)
        {
            return Unavailable(RunManifestStatus.VersionMissing, hash, $"Version {hash} is not in the store.");
        }

        if (stored.FormatVersion != ManifestSnapshot.FormatVersion)
        {
            return Unavailable(RunManifestStatus.VersionMissing, hash, $"Version {hash} is stored in format {stored.FormatVersion}, which this version of the library cannot read.");
        }

        if (!string.Equals(ManifestSnapshot.HashOf(stored.SnapshotJson), hash, StringComparison.Ordinal))
        {
            EngineLog.ManifestIntegrityMismatch(_logger, hash, registered.Id);
            return Unavailable(RunManifestStatus.IntegrityMismatch, hash, $"The stored text of version {hash} does not match its hash.");
        }

        try
        {
            return Resolved(new PinnedFlowDefinition(registered, version, hash, ManifestSnapshot.Read(stored.SnapshotJson)));
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException)
        {
            // The hash fits, so it was written like this; a later version of the library may have more to say in the same format.
            return Unavailable(RunManifestStatus.VersionMissing, hash, $"Version {hash} cannot be read: {ex.Message}");
        }
    }

    private static RunManifest Resolved(PinnedFlowDefinition view)
        => new() { Status = RunManifestStatus.Resolved, Flow = view, ManifestHash = view.ManifestHash };

    private static RunManifest Unavailable(RunManifestStatus status, string hash, string detail)
        => new() { Status = status, ManifestHash = hash, Detail = detail };

    /// <summary>The version of a flow that new runs are pinned to.</summary>
    /// <param name="view">What its runs are executed from.</param>
    /// <param name="stored">What is stored of it.</param>
    internal sealed class CurrentVersion(PinnedFlowDefinition view, FlowManifestVersion stored)
    {
        private volatile bool _isSaved;

        /// <summary>What its runs are executed from.</summary>
        public PinnedFlowDefinition View { get; } = view;

        /// <summary>Stores the version unless this process has done so.</summary>
        /// <param name="store">The store.</param>
        /// <param name="cancellationToken">Cancels the write.</param>
        public async ValueTask EnsureSavedAsync(IFlowManifestPinStore store, CancellationToken cancellationToken)
        {
            if (_isSaved)
            {
                return;
            }

            await store.SaveVersionAsync(stored, cancellationToken).ConfigureAwait(false);
            _isSaved = true;
        }
    }
}
