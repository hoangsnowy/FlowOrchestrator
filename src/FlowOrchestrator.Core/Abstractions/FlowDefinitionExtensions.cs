using FlowOrchestrator.Core.Execution.Internal;

namespace FlowOrchestrator.Core.Abstractions;

/// <summary>Extensions of <see cref="IFlowDefinition"/>.</summary>
public static class FlowDefinitionExtensions
{
    /// <summary>
    /// Returns the flow object that was registered with <c>AddFlow&lt;T&gt;()</c>, for a handler that needs its own type.
    /// </summary>
    /// <param name="flow">The flow a handler was given.</param>
    /// <returns>
    /// For a run that is pinned to a manifest version, the registered flow behind the view that the handler got, whose steps can be
    /// those of another version; otherwise <paramref name="flow"/> itself.
    /// </returns>
    /// <remarks>
    /// While a flow is pinned, <c>flow is MyFlow</c> is <see langword="false"/> in its handlers: they are given the steps of the run's
    /// version, not of the class.
    /// </remarks>
    public static IFlowDefinition GetRegisteredDefinition(this IFlowDefinition flow)
    {
        ArgumentNullException.ThrowIfNull(flow);
        return flow is PinnedFlowDefinition view ? view.Registered : flow;
    }

    /// <summary>The name of a flow in logs, events and traces: that of its class, also for a pinned run.</summary>
    /// <param name="flow">The flow.</param>
    /// <returns>The class name.</returns>
    internal static string DisplayName(this IFlowDefinition flow) => flow.GetRegisteredDefinition().GetType().Name;
}
