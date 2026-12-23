using Azure.Messaging.ServiceBus;
using FlowOrchestrator.Core.Execution;

namespace FlowOrchestrator.ServiceBus;

/// <summary>
/// Internal seam between the Service Bus message processor and the runtime-neutral engine.
/// Mirrors <c>IHangfireStepRunner</c> in the Hangfire adapter — its only job is to extract
/// runtime-specific identifiers from the message and inject them into the execution context
/// before delegating to <see cref="IFlowOrchestrator"/>.
/// </summary>
internal interface IServiceBusFlowRunner
{
    /// <summary>Executes one step described by <paramref name="envelope"/>, sourced from the SB message.</summary>
    /// <param name="envelope">The deserialised step envelope.</param>
    /// <param name="message">The originating Service Bus message; used for diagnostics and JobId correlation.</param>
    /// <param name="ct">Cancellation token.</param>
    ValueTask RunStepAsync(StepEnvelope envelope, ServiceBusReceivedMessage message, CancellationToken ct);

    /// <summary>Starts the run of a cron tick, unless the tick has started one already.</summary>
    /// <param name="flowId">The flow whose schedule fired.</param>
    /// <param name="triggerKey">Manifest trigger key.</param>
    /// <param name="tickId">
    /// Identifies the tick, the same on every delivery of it (<see cref="CronEnvelope.TickId"/>): the run's job id and its
    /// idempotency key.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    ValueTask TriggerByScheduleAsync(Guid flowId, string triggerKey, string tickId, CancellationToken ct);
}
