using Azure.Messaging.ServiceBus;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;

namespace FlowOrchestrator.ServiceBus;

/// <summary>
/// Thin Service Bus adapter that bridges <see cref="ServiceBusReceivedMessage"/> to the
/// runtime-neutral <see cref="IFlowOrchestrator"/> engine. Mirrors <c>HangfireFlowOrchestrator</c>.
/// </summary>
/// <remarks>
/// Step messages carry only a <see cref="Guid"/> flow id. The full <c>IFlowDefinition</c> is
/// resolved from <see cref="FlowRegistry"/> on the worker — the manifest never leaves
/// the process boundary, which avoids polymorphism issues in JSON serialisation and keeps
/// flow code as the single source of truth.
/// </remarks>
internal sealed class ServiceBusFlowOrchestrator : IServiceBusFlowRunner
{
    private readonly IFlowOrchestrator _engine;
    private readonly FlowRegistry _flows;
    private readonly string _idempotencyHeader;

    /// <summary>Initialises the adapter with the engine and flow registry.</summary>
    /// <param name="engine">The engine.</param>
    /// <param name="flows">The registered flows.</param>
    /// <param name="runControl">Names the idempotency header; the default name when <see langword="null"/>.</param>
    public ServiceBusFlowOrchestrator(IFlowOrchestrator engine, FlowRegistry flows, FlowRunControlOptions? runControl = null)
    {
        _engine = engine;
        _flows = flows;
        _idempotencyHeader = (runControl ?? new FlowRunControlOptions()).IdempotencyHeaderName;
    }

    /// <inheritdoc/>
    public async ValueTask RunStepAsync(StepEnvelope envelope, ServiceBusReceivedMessage message, CancellationToken ct)
    {
        var flow = _flows.Find(envelope.FlowId)
            ?? throw new InvalidOperationException(
                $"Flow {envelope.FlowId} is not registered. Cannot dispatch step '{envelope.StepKey}'.");
        var ctx = envelope.ToExecutionContext();
        ctx.JobId = message is null ? null : DelayedRedelivery.OriginalIdOf(message);
        var step = envelope.ToStepInstance();
        await _engine.RunStepAsync(ctx, flow, step, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Service Bus delivers a tick again when it could not be completed, or when starting its run failed half way. The engine's
    /// own scheduled trigger starts a new run each time, so the run goes through the same idempotency key a webhook sender
    /// would use. With <see cref="FlowRunControlOptions.IdempotencyHeaderName"/> blank there is none.
    /// </remarks>
    public async ValueTask TriggerByScheduleAsync(Guid flowId, string triggerKey, string tickId, CancellationToken ct)
    {
        // The stores keep up to 128 characters of a job id; the end of a longer one holds the instant.
        var jobId = tickId.Length <= 128 ? tickId : tickId[^128..];
        var flow = _flows.Find(flowId);
        if (flow is null
            || string.IsNullOrWhiteSpace(_idempotencyHeader)
            || !flow.Manifest.Triggers.TryGetValue(triggerKey, out var trigger)
            || trigger.Type != TriggerType.Cron)
        {
            // Also how a tick is rejected whose flow or trigger is gone.
            await _engine.TriggerByScheduleAsync(flowId, triggerKey, jobId, ct).ConfigureAwait(false);
            return;
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [_idempotencyHeader] = tickId };
        await _engine.TriggerAsync(
            new TriggerContext
            {
                RunId = Guid.NewGuid(),
                Flow = flow,
                Trigger = new Trigger(triggerKey, "Cron", null, headers),
                JobId = jobId,
            },
            ct).ConfigureAwait(false);
    }
}
