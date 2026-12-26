using System.Collections.Concurrent;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.Core.Execution.Internal;

/// <summary>
/// Writes the manifests of this process to the flow store, each of them at the latest before the first step of its flow is sent from here.
/// </summary>
/// <remarks>
/// <para>
/// A worker that is handed a step it does not know looks at the stored manifest: if that is its own, the step was removed, and it records
/// it <c>Skipped</c>. So a step that a deploy adds must not be on the queue before the manifest that has it is in the store. The runtimes
/// take messages as soon as they start, and that is before <c>FlowSyncHostedService</c> does: a new host went on with runs in flight and
/// sent them new steps, and for as long as its start took, the hosts of the old version skipped these for good.
/// </para>
/// <para>
/// The engine does not wait for the sync but writes the manifest itself, because a hosted service of the application may trigger a flow
/// while the host starts, and wait for the answer: the sync, which starts after that one, would never run.
/// </para>
/// </remarks>
internal sealed class ManifestRegistration(FlowRegistry flows, IFlowStore store, IFlowGraphPlanner graphPlanner)
{
    /// <summary>The write of each flow that has been made or is under way; one that failed is taken out.</summary>
    private readonly ConcurrentDictionary<Guid, Lazy<Task>> _writes = new();
    private volatile bool _isPending;

    /// <summary>
    /// The host has begun to start, and its manifests are not in the store yet. Until <see cref="Complete"/>, the engine writes the ones it needs.
    /// An engine without a host never gets this call, and writes nothing.
    /// </summary>
    public void Begin() => _isPending = true;

    /// <summary>The manifests of all flows are in the store.</summary>
    public void Complete() => _isPending = false;

    /// <summary>Makes sure that the manifest of a flow is in the store before a step of it is sent.</summary>
    /// <param name="flowId">The flow. One that is not registered here is left alone.</param>
    /// <returns>A task that has completed already once the host has started: one volatile read per step sent.</returns>
    /// <exception cref="InvalidOperationException">The flow is not valid; the host will not start either.</exception>
    public ValueTask EnsureWrittenAsync(Guid flowId)
        => _isPending && flows.TryGetFlow(flowId, out var flow) ? new ValueTask(WriteOnceAsync(flow)) : ValueTask.CompletedTask;

    /// <summary>Checks a flow and writes it to the store.</summary>
    /// <param name="flow">The flow, as registered.</param>
    /// <returns>What the store has now; whether the flow is enabled is kept.</returns>
    /// <exception cref="InvalidOperationException">The flow is not valid.</exception>
    public async Task<FlowDefinitionRecord> WriteAsync(IFlowDefinition flow)
    {
        var validation = graphPlanner.Validate(flow);
        if (!validation.IsValid)
        {
            throw new InvalidOperationException(
                $"Flow '{flow.GetType().Name}' ({flow.Id}) is invalid: {string.Join("; ", validation.Errors)}");
        }

        // The same serialization the engine compares against when a worker meets a step its manifest
        // does not contain (RegisteredManifest.Matches) — one writer, one reader.
        var manifestJson = RegisteredManifest.Serialize(flow);
        var existing = await store.GetByIdAsync(flow.Id).ConfigureAwait(false);
        var record = existing ?? new FlowDefinitionRecord { Id = flow.Id };
        record.Name = flow.GetType().Name;
        record.Version = flow.Version;
        record.ManifestJson = manifestJson;
        await store.SaveAsync(record).ConfigureAwait(false);
        return record;
    }

    private async Task WriteOnceAsync(IFlowDefinition flow)
    {
        var write = _writes.GetOrAdd(flow.Id, static (_, args) => new Lazy<Task>(() => args.Self.WriteAsync(args.Flow)), (Self: this, Flow: flow));
        try
        {
            await write.Value.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Rethrown: the step is not sent. The next one tries again, unless that has begun already.
            _writes.TryRemove(KeyValuePair.Create(flow.Id, write));
            throw;
        }
    }
}
