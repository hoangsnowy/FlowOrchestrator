using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace FlowOrchestrator.Serialization.Internal;

/// <summary>
/// Converts a <see cref="JsonElement"/> into the plain CLR value graph step handlers receive:
/// <see langword="string"/>, <see langword="bool"/>, <see langword="null"/>, <see langword="long"/> /
/// <see langword="double"/> / <see langword="decimal"/>, <see cref="Dictionary{TKey,TValue}"/> for objects and
/// <see cref="List{T}"/> for arrays.
/// </summary>
/// <remarks>
/// This file is compiled into both Core (<c>ForEach</c> items) and the Hangfire adapter (step inputs read back
/// from the job), as a linked source file rather than a cross-package internal. The two used to carry their own
/// copy and drifted: a loop item whose digits <see langword="double"/> cannot hold was rounded, while the same
/// value as an ordinary Hangfire input was exact.
/// </remarks>
internal static class JsonValueMaterializer
{
    /// <summary>Converts <paramref name="element"/> and everything below it.</summary>
    /// <param name="element">The JSON value; an undefined element converts to <see langword="null"/>.</param>
    /// <returns>A value graph that no longer references the element's document. O(values in the element).</returns>
    public static object? Materialize(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return element.GetString();
            case JsonValueKind.Number:
                return MaterializeNumber(element);
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Object:
                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    map[property.Name] = Materialize(property.Value);
                }
                return map;
            case JsonValueKind.Array:
                var list = new List<object?>(element.GetArrayLength());
                foreach (var item in element.EnumerateArray())
                {
                    list.Add(Materialize(item));
                }
                return list;
            default:
                return null;
        }
    }

    // long when the number is integral and fits; otherwise double — unless double would drop digits the
    // payload carried (a decimal amount with 17+ significant digits, an integer beyond long.MaxValue), in
    // which case the exact decimal is returned. "Would drop digits" = the double's shortest round-trip text
    // parses to a different decimal than the payload's; (decimal)double cannot be used for this test because
    // it rounds to 15 digits and would misclassify ordinary doubles such as 0.1 + 0.2. Allocation-free.
    private static object MaterializeNumber(JsonElement element)
    {
        if (element.TryGetInt64(out var integer))
        {
            return integer;
        }

        var real = element.GetDouble();

        // Common case first. A number that is not a long and fits in 16 characters has a '.' or an exponent, so at
        // most 15 significant digits, and double carries 15 digits exactly: the check below cannot fire.
        if (JsonMarshal.GetRawUtf8Value(element).Length <= 16)
        {
            return real;
        }

        Span<char> buffer = stackalloc char[32];
        if (element.TryGetDecimal(out var exact)
            && real.TryFormat(buffer, out var written, "R", CultureInfo.InvariantCulture)
            && decimal.TryParse(buffer[..written], NumberStyles.Float, CultureInfo.InvariantCulture, out var viaDouble)
            && viaDouble != exact)
        {
            return exact;
        }

        return real;
    }
}
