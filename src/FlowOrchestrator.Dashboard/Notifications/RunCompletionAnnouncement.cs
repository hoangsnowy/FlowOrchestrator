using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Dashboard.Notifications;

/// <summary>
/// Announces a run that an endpoint has completed itself, because nobody works on it any more. The engine announces those that it completes.
/// </summary>
internal static partial class RunCompletionAnnouncement
{
    /// <summary>Tells the <see cref="IFlowEventNotifier"/> of the host, and counts the run.</summary>
    /// <param name="services">Services of the request. Nothing here is required.</param>
    /// <param name="runId">The run that this request has moved to its terminal status.</param>
    /// <param name="status">The status.</param>
    /// <returns>A task.</returns>
    /// <remarks>A notifier that fails is logged: the run is over, and the answer to the caller is the same.</remarks>
    public static async Task PublishAsync(IServiceProvider services, Guid runId, string status)
    {
        if (services.GetService<ILoggerFactory>()?.CreateLogger("FlowOrchestrator.Dashboard.Events") is { } events)
        {
            RunCompleted(events, runId, status);
        }

        if (services.GetService<FlowObservabilityOptions>() is { EnableOpenTelemetry: true })
        {
            services.GetService<FlowOrchestratorTelemetry>()?.RunCompletedCounter.Add(1, new KeyValuePair<string, object?>("status", status));
        }

        if (services.GetService<IFlowEventNotifier>() is not { } notifier)
        {
            return;
        }

        try
        {
            await notifier.PublishAsync(new RunCompletedEvent { RunId = runId, Status = status }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not null)
        {
            if (services.GetService<ILoggerFactory>()?.CreateLogger("FlowOrchestrator.Dashboard.Events") is { } logger)
            {
                NotifierFailed(logger, ex, runId);
            }
        }
    }

    // The event of the engine, for a run that it did not end itself.
    [LoggerMessage(EventId = 1001, Level = LogLevel.Information, Message = "Run {RunId} ended: {Status}.")]
    private static partial void RunCompleted(ILogger logger, Guid runId, string status);

    [LoggerMessage(EventId = 4300, Level = LogLevel.Warning, Message = "Run {RunId} was completed by the dashboard, but the event notifier threw when it was told.")]
    private static partial void NotifierFailed(ILogger logger, Exception ex, Guid runId);
}
