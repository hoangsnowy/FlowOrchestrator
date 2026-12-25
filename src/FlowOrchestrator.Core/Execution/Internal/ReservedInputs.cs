using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;

namespace FlowOrchestrator.Core.Execution.Internal;

/// <summary>
/// The inputs with which the engine marks its own messages. They are taken out of a message before anything else looks at its inputs, so no handler
/// and no row has them.
/// </summary>
internal static class ReservedInputs
{
    /// <summary>
    /// The manifest version that the type and inputs of a message were built from. A message of a pinned run without it, or with another one,
    /// was built by somebody who did not know the run's version, or before the run was unpinned.
    /// </summary>
    public const string Manifest = "__manifest";

    /// <summary>The park a message was sent for.</summary>
    public const string Park = "__park";

    /// <summary>Marks a message as built from the version of <paramref name="flow"/>, if that is one. Every step that is dispatched from a run's flow goes through this.</summary>
    /// <param name="flow">What the step was built from.</param>
    /// <param name="step">The step to send.</param>
    /// <remarks>
    /// On a copy of the inputs: the in-memory runtime hands the same dictionary to the handler. At each dispatch and not once, because a typed
    /// handler replaces the inputs of its step.
    /// </remarks>
    public static void Stamp(IFlowDefinition flow, IStepInstance step)
    {
        if (flow is PinnedFlowDefinition view)
        {
            step.Inputs = new Dictionary<string, object?>(step.Inputs) { [Manifest] = view.ManifestHash };
        }
    }

    /// <summary>Takes a text out of the inputs.</summary>
    /// <param name="inputs">The inputs of a message.</param>
    /// <param name="key">One of the names here.</param>
    /// <returns>The text, or <see langword="null"/>. Some runtimes hand over JSON values.</returns>
    public static string? TakeText(IDictionary<string, object?> inputs, string key)
    {
        if (!inputs.TryGetValue(key, out var value))
        {
            return null;
        }

        inputs.Remove(key);
        return value switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null
        };
    }

    /// <summary>Takes the id of a park out of the inputs.</summary>
    /// <param name="inputs">The inputs of a message.</param>
    /// <param name="parkId">The id.</param>
    /// <returns>Whether there was one.</returns>
    public static bool TryTakePark(IDictionary<string, object?> inputs, [NotNullWhen(true)] out Guid? parkId)
    {
        parkId = Guid.TryParse(TakeText(inputs, Park), out var id) ? id : null;
        return parkId is not null;
    }
}
