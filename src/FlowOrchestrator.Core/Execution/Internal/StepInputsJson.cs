using System.Text.Json;
using FlowOrchestrator.Serialization.Internal;

namespace FlowOrchestrator.Core.Execution.Internal;

/// <summary>Reads step inputs that were stored as JSON back into the shapes a handler receives.</summary>
internal static class StepInputsJson
{
    /// <summary>Reads the inputs.</summary>
    /// <param name="inputsJson">A JSON object, or <see langword="null"/>.</param>
    /// <returns>The inputs; empty when there are none, or when the text is something other than an object.</returns>
    public static Dictionary<string, object?> Read(string? inputsJson)
    {
        if (string.IsNullOrWhiteSpace(inputsJson))
        {
            return [];
        }

        using var document = JsonDocument.Parse(inputsJson);
        return JsonValueMaterializer.Materialize(document.RootElement) as Dictionary<string, object?> ?? [];
    }
}
