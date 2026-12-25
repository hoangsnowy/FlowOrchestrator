using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.Core.Execution;

/// <summary>Lets an operator release a run from the manifest version it is pinned to. Registered by <c>AddFlowOrchestrator()</c>.</summary>
public interface IFlowRunPinService
{
    /// <summary>
    /// Makes a running run follow the latest manifest from now on: the way out for a run whose handler or version does not come back, and for a fix to the
    /// flow that a run in flight needs.
    /// </summary>
    /// <param name="runId">The run.</param>
    /// <param name="expectedManifestHash">The version the operator saw it pinned to. When it is on another one, nothing changes.</param>
    /// <param name="requestedBy">Who asked for it, for the log.</param>
    /// <param name="cancellationToken">Honoured until the change is written, and not after it.</param>
    /// <returns>What was found and done. Safe to call again.</returns>
    /// <remarks>
    /// <para>
    /// Parked steps are tried again at once. From then on the run behaves like one that was never pinned: steps that the latest manifest does not have are recorded
    /// Skipped, new ones run when a prerequisite of theirs completes next, and a loop whose body has changed runs both bodies. A step that is being executed, or
    /// was dispatched at this moment, still belongs to the old version.
    /// </para>
    /// <para>A run cannot be pinned again.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The storage backend has no <see cref="IFlowManifestPinStore"/>.</exception>
    Task<UnpinRunResult> UnpinAsync(Guid runId, string expectedManifestHash, string? requestedBy = null, CancellationToken cancellationToken = default);
}
