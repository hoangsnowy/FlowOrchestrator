using System.Text.Json;
using FlowOrchestrator.Serialization.Internal;

namespace FlowOrchestrator.Core.Execution.Internal;

/// <summary>The items in a header that a loop runs over: a JSON array, or texts with commas between them, as HTTP writes a header with several values.</summary>
/// <param name="value">The header.</param>
/// <remarks>
/// Every iteration asks for its item, so an item is read without the others: O(length of the header) and an allocation of the item only. Servers limit the headers of a request to some ten kilobytes.
/// </remarks>
internal sealed class HeaderItems(string value)
{
    private bool IsJson => value.AsSpan().TrimStart().StartsWith("[");

    /// <summary>
    /// Whether the header is a list. One that begins like a JSON array and is none is not, and neither is a text with quotation marks or braces: a comma can belong to a value there, and
    /// the loop would run on pieces of it.
    /// </summary>
    public bool IsList
    {
        get
        {
            if (!IsJson)
            {
                return value.AsSpan().IndexOfAny('"', '{', '}') < 0;
            }

            try
            {
                using var document = JsonDocument.Parse(value);
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }

    /// <summary>All items of a list.</summary>
    /// <returns>The items; none for a blank header.</returns>
    public List<object?> ToList()
    {
        if (IsJson)
        {
            using var document = JsonDocument.Parse(value);
            return [.. document.RootElement.EnumerateArray().Select(JsonValueMaterializer.Materialize)];
        }

        var items = new List<object?>();
        foreach (var part in value.AsSpan().Split(','))
        {
            var item = value.AsSpan(part).Trim();
            if (item.Length > 0)
            {
                items.Add(item.ToString());
            }
        }

        return items;
    }

    /// <summary>One item.</summary>
    /// <param name="index">Its position, from 0.</param>
    /// <param name="item">The item.</param>
    /// <returns><see langword="false"/> when there is none at this position, or the header is no list.</returns>
    public bool TryGetItemAt(int index, out object? item)
    {
        item = null;
        if (IsJson)
        {
            try
            {
                using var document = JsonDocument.Parse(value);
                if (index >= document.RootElement.GetArrayLength())
                {
                    return false;
                }

                item = JsonValueMaterializer.Materialize(document.RootElement[index]);
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        foreach (var part in value.AsSpan().Split(','))
        {
            var text = value.AsSpan(part).Trim();
            if (text.Length > 0 && index-- == 0)
            {
                item = text.ToString();
                return true;
            }
        }

        return false;
    }
}
