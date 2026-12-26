using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Core.Hosting;

/// <summary>
/// Hosted service that runs at application startup to validate, upsert, and
/// activate all code-registered flow definitions, then synchronises their cron triggers
/// through <see cref="IRecurringTriggerSync"/>.
/// </summary>
/// <remarks>
/// Runtime-agnostic: the recurring-job mechanics belong to the configured runtime's
/// <see cref="IRecurringTriggerDispatcher"/> (Hangfire, in-memory timer, Service Bus), reached
/// through <see cref="RecurringTriggerSync"/>. A flow that fails validation stops host start-up.
/// </remarks>
internal sealed class FlowSyncHostedService : IHostedLifecycleService
{
    private readonly FlowRegistry _flows;
    private readonly IRecurringTriggerSync _triggerSync;
    private readonly ManifestRegistration _registration;
    private readonly ILogger<FlowSyncHostedService> _logger;

    /// <summary>Initialises the hosted service with required services.</summary>
    public FlowSyncHostedService(
        FlowRegistry flows,
        IFlowStore store,
        IRecurringTriggerSync triggerSync,
        IFlowGraphPlanner graphPlanner,
        ILogger<FlowSyncHostedService> logger,
        ManifestRegistration? registration = null)
    {
        _flows = flows;
        _triggerSync = triggerSync;
        _registration = registration ?? new ManifestRegistration(flows, store, graphPlanner);
        _logger = logger;
    }

    /// <summary>Before any service starts, and with that before the runtime takes messages: from now on the engine writes a manifest itself if it needs it earlier.</summary>
    /// <param name="cancellationToken">Not used: nothing here waits.</param>
    public Task StartingAsync(CancellationToken cancellationToken)
    {
        _registration.Begin();
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var flow in _flows.Flows)
        {
            try
            {
                var record = await _registration.WriteAsync(flow).ConfigureAwait(false);
                HostingLog.FlowSynced(_logger, record.Name, record.Id);

                await _triggerSync.SyncTriggersAsync(flow.Id, record.IsEnabled, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                HostingLog.FlowSyncFailed(_logger, ex, flow.Id);
                throw;
            }
        }

        _registration.Complete();
    }

    /// <inheritdoc/>
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc/>
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc/>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc/>
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
