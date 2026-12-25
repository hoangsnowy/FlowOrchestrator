using System.Diagnostics;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;

namespace FlowOrchestrator.InMemory;

/// <summary>
/// Lightweight in-process wrapper that captures everything the
/// <see cref="InMemoryStepRunnerHostedService"/> needs to call
/// <c>IFlowOrchestrator.RunStepAsync</c> after a step has been dispatched.
/// </summary>
/// <param name="Context">The execution context carrying RunId and trigger data.</param>
/// <param name="Flow">The flow definition the step belongs to.</param>
/// <param name="Step">The step instance with resolved inputs.</param>
/// <param name="EnvelopeId">Opaque identifier returned to the caller as the "job id".</param>
/// <remarks>
/// All fields are live .NET references — no serialisation occurs.
/// This envelope is only valid within a single process lifetime.
/// </remarks>
internal sealed record InMemoryStepEnvelope(
    IExecutionContext Context,
    IFlowDefinition Flow,
    IStepInstance Step,
    string EnvelopeId)
{
    /// <summary>
    /// W3C trace context captured at dispatch time so the runner can re-establish it as the
    /// parent of the step's span — preserving distributed-trace continuity across the
    /// <see cref="System.Threading.Channels.Channel{T}"/> boundary, mirroring what
    /// <c>TraceContextHangfireFilter</c> does for the Hangfire runtime. <see langword="null"/>
    /// when no activity was current at dispatch time.
    /// </summary>
    public ActivityContext? ParentTraceContext { get; init; }

    /// <summary>How often the message has been delivered already, without success.</summary>
    public int Deliveries { get; init; }
}
