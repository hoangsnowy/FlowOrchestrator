using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>A step with the inputs of a <c>WaitForSignal</c>, for a test that calls the handler itself.</summary>
internal sealed class TypedSignalStep(IStepInstance inner, WaitForSignalInput inputs) : IStepInstance<WaitForSignalInput>
{
    public Guid RunId { get => inner.RunId; set => inner.RunId = value; }
    public string? PrincipalId { get => inner.PrincipalId; set => inner.PrincipalId = value; }
    public object? TriggerData { get => inner.TriggerData; set => inner.TriggerData = value; }
    public IReadOnlyDictionary<string, string>? TriggerHeaders { get => inner.TriggerHeaders; set => inner.TriggerHeaders = value; }
    public string? JobId { get => inner.JobId; set => inner.JobId = value; }
    public DateTimeOffset ScheduledTime { get => inner.ScheduledTime; set => inner.ScheduledTime = value; }
    public string Type { get => inner.Type; set => inner.Type = value; }
    public string Key => inner.Key;
    public WaitForSignalInput Inputs { get; set; } = inputs;
    public int Index { get => inner.Index; set => inner.Index = value; }
}
