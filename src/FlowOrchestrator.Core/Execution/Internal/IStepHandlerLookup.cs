namespace FlowOrchestrator.Core.Execution.Internal;

/// <summary>Tells which step types this process can run. Implemented by <see cref="DefaultStepExecutor"/>; a custom executor is assumed to run every type.</summary>
internal interface IStepHandlerLookup
{
    /// <summary>Whether a handler is registered for <paramref name="stepType"/>.</summary>
    /// <param name="stepType">The type name, in any case.</param>
    /// <returns><see langword="true"/> when there is one. One dictionary lookup.</returns>
    bool HasHandler(string stepType);
}
