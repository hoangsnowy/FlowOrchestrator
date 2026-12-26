namespace FlowOrchestrator.Core.Storage;

/// <summary>A run that is still <c>Running</c> although it is to end: its deadline has passed, or somebody has cancelled it.</summary>
/// <param name="RunId">The run.</param>
/// <param name="FlowId">The flow it belongs to.</param>
public sealed record DueRun(Guid RunId, Guid FlowId);
