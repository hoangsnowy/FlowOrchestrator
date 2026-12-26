namespace FlowOrchestrator.Core.Execution.Internal;

/// <summary>
/// The storage failed for the moment before a handler of the user began, or inside a built-in one that only talks to the storage. The step has done nothing yet, so it
/// runs again instead of being recorded as failed.
/// </summary>
/// <param name="cause">What the storage call ended with.</param>
internal sealed class StepNotRunException(Exception cause) : Exception(cause.Message, cause)
{
    /// <summary>What the storage call ended with.</summary>
    public Exception Cause { get; } = cause;
}
