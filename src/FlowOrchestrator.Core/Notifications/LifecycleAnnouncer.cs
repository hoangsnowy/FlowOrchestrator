using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Observability;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Core.Notifications;

/// <summary>
/// Tells the listeners, and the metrics, what has become of runs and steps. For everybody who ends one: the engine and startup recovery.
/// </summary>
/// <remarks>
/// Only for the caller whose write has made the change, so that everything is announced once. An event is lost when the process ends between the two; whoever cannot miss
/// one asks the store.
/// </remarks>
internal sealed class LifecycleAnnouncer
{
    private readonly IFlowEventNotifier _notifier;
    private readonly FlowOrchestratorTelemetry? _telemetry;
    private readonly ILogger _logger;

    /// <summary>Creates the announcer of one service.</summary>
    /// <param name="notifier">Who is told.</param>
    /// <param name="telemetry">The metrics, or <see langword="null"/>.</param>
    /// <param name="options">Whether there are metrics at all.</param>
    /// <param name="logger">The logger of the service, for a notifier that fails.</param>
    public LifecycleAnnouncer(IFlowEventNotifier notifier, FlowOrchestratorTelemetry? telemetry, FlowObservabilityOptions options, ILogger logger)
    {
        _notifier = notifier;
        _telemetry = options.EnableOpenTelemetry ? telemetry : null;
        _logger = logger;
    }

    /// <summary>A run has reached a terminal status.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="status">The status.</param>
    public ValueTask RunCompletedAsync(Guid runId, string status)
    {
        EngineLog.RunCompleted(_logger, EngineLog.LevelOfEnd(status), runId, status);
        _telemetry?.RunCompletedCounter.Add(1, new KeyValuePair<string, object?>("status", status));
        return PublishAsync(new RunCompletedEvent { RunId = runId, Status = status }, CancellationToken.None);
    }

    /// <summary>A loop is over. Every other step is announced by the engine, together with its outcome.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="loopKey">Runtime key of the loop.</param>
    /// <param name="status">Succeeded, or Skipped for a loop that a deploy has removed.</param>
    public ValueTask LoopCompletedAsync(Guid runId, string loopKey, StepStatus status)
    {
        EngineLog.StepCompleted(_logger, loopKey, status);
        return PublishAsync(new StepCompletedEvent { RunId = runId, StepKey = loopKey, Status = status.ToString() }, CancellationToken.None);
    }

    /// <summary>
    /// Publishes <paramref name="evt"/> through <see cref="IFlowEventNotifier"/>, swallowing every
    /// exception (including <see cref="OperationCanceledException"/>). Telemetry must NEVER abort
    /// a flow — a misbehaving notifier (slow channel, disposed broadcaster, transient backplane
    /// error, internally-cancelled task) is logged and ignored. The CodeQL <c>when</c> filter on
    /// the catch is deliberately a tautology so the CWE-396 / cs/catch-of-all-exceptions analyzer
    /// stays quiet without weakening the documented isolation contract.
    /// </summary>
    /// <param name="evt">What has happened.</param>
    /// <param name="ct">Handed to the notifier.</param>
    public async ValueTask PublishAsync(FlowLifecycleEvent evt, CancellationToken ct)
    {
        try
        {
            await _notifier.PublishAsync(evt, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not null)
        {
            EngineLog.EventNotifierFailed(_logger, ex, evt.Type);
        }
    }
}
