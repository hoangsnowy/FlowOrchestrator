using System.Text.Json;
using System.Text.Json.Nodes;
using FlowOrchestrator.Serialization.Internal;

namespace FlowOrchestrator.Core.Execution.Internal;

/// <summary>
/// Resolves the iteration source value for a <c>ForEach</c> step. Handles three cases:
/// <list type="bullet">
///   <item>A literal collection passed via the static manifest.</item>
///   <item>A <c>@triggerBody()</c> expression bound to the run's trigger payload.</item>
///   <item>A <c>@triggerHeaders()['name']</c> expression bound to the run's HTTP headers.</item>
/// </list>
/// </summary>
/// <remarks>
/// Carries a local copy of the trigger-expression <i>parser</i> rather than delegating to
/// <see cref="Expressions.TriggerExpressionResolver"/>. Both parsers apply the same
/// <c>Length &gt;= 4</c> guard for header-key brackets (so malformed accessors such as
/// <c>@triggerHeaders()[']</c> resolve to a clean unrecognised result instead of throwing);
/// unifying the two into a single shared parser is a follow-up PR. Path <i>navigation</i> is
/// already shared — it goes through <see cref="Expressions.ExpressionPathHelper"/>.
/// </remarks>
internal static class ForEachSourceResolver
{
    /// <summary>
    /// Resolves <paramref name="value"/> against the run's trigger context.
    /// Returns <paramref name="value"/> unchanged when it is not an expression string.
    /// </summary>
    public static object? Resolve(object? value, object? triggerData, IReadOnlyDictionary<string, string>? triggerHeaders)
    {
        if (value is not string expression)
        {
            return value;
        }

        // Short-circuit: the body parser serialises the whole trigger payload when it is not
        // already a JsonElement, so running it after the headers parser has already matched — or
        // running the headers parser once the body has matched — is pure waste on a path called
        // once per loop-child execution.
        if (TryResolveTriggerBodyExpression(expression, triggerData, out var resolvedBody))
        {
            return resolvedBody;
        }

        if (TryResolveTriggerHeadersExpression(expression, triggerHeaders, out var resolvedHeaders))
        {
            return resolvedHeaders;
        }

        return value;
    }

    /// <summary>
    /// Materialises an arbitrary source value into a list of items the handler can iterate.
    /// Returns an empty list for <see langword="null"/> or non-enumerable inputs.
    /// </summary>
    /// <remarks>The items are the caller's own: literal ones are copied (<see cref="CopyContainers"/>).</remarks>
    public static List<object?> ToItemList(object? source)
    {
        if (source is null)
        {
            return [];
        }

        if (source is JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            // Materialise each item into a plain CLR value graph rather than leaving it as a
            // JsonElement. The item becomes __loopItem on each child step, which a runtime may
            // serialise into its job envelope. Before 2.0 the Hangfire envelope went through
            // Newtonsoft.Json, which cannot round-trip a JsonElement, so such an item silently
            // failed the child job and hung the run. Plain primitives / Dictionary / List
            // round-trip through every envelope serializer and the handler input binder.
            return element.EnumerateArray()
                .Select(JsonValueMaterializer.Materialize)
                .ToList();
        }

        if (source is IEnumerable<object?> objectSequence)
        {
            return objectSequence.Select(CopyContainers).ToList();
        }

        if (source is System.Collections.IEnumerable sequence and not string)
        {
            var list = new List<object?>();
            foreach (var item in sequence)
            {
                list.Add(CopyContainers(item));
            }
            return list;
        }

        return [];
    }

    /// <summary>
    /// Says what a source is that is not a list of items, such as a payload field that holds one object, or an expression with a typing error, which stays the text it is.
    /// </summary>
    /// <param name="source">The resolved iteration source.</param>
    /// <returns>The kind of the value; <see langword="null"/> for a list, and for nothing at all, which is a loop without iterations.</returns>
    public static string? DescribeIfNotAList(object? source) => source switch
    {
        null or JsonElement { ValueKind: JsonValueKind.Array or JsonValueKind.Null or JsonValueKind.Undefined } => null,
        JsonElement { ValueKind: JsonValueKind.String } json when string.IsNullOrWhiteSpace(json.GetRawText().Trim('"')) => null,
        JsonElement { ValueKind: JsonValueKind.String } => "a text",
        JsonElement { ValueKind: JsonValueKind.Object } => "an object",
        JsonElement => "a single value",
        string text when string.IsNullOrWhiteSpace(text) => null,
        string => "a text",
        System.Collections.IEnumerable => null,
        _ => "a single value",
    };

    /// <summary>The items in a header: a JSON array, or texts with commas between them, as HTTP writes a header with several values.</summary>
    /// <remarks>Read again for each iteration; a header is a few kilobytes at the most.</remarks>
    private static object ItemsOfHeader(string value)
    {
        if (value.AsSpan().TrimStart().StartsWith("["))
        {
            try
            {
                return JsonSerializer.Deserialize<JsonElement>(value);
            }
            catch (JsonException)
            {
                // Not JSON after all: "[a], [b]" is a list of two texts.
            }
        }

        return value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    /// Materialises the single item at <paramref name="index"/> without building the whole list.
    /// </summary>
    /// <param name="source">The resolved iteration source (a <see cref="JsonElement"/> array, a list, or any enumerable).</param>
    /// <param name="index">The zero-based iteration index.</param>
    /// <param name="item">The materialised item on success, the caller's own copy; <see langword="null"/> otherwise.</param>
    /// <returns><see langword="false"/> when the source is not a collection or the index is out of range.</returns>
    /// <remarks>
    /// <see cref="LoopScopeInputs"/> calls this once per loop-child execution, so materialising the
    /// entire source each time would make a loop of N items cost O(N²) across its own iterations.
    /// The two shapes that actually reach it — a <see cref="JsonElement"/> array from the trigger
    /// payload and an <see cref="IList{T}"/> from a manifest literal — both index in O(1); anything
    /// else falls back to <see cref="ToItemList"/>.
    /// </remarks>
    public static bool TryGetItemAt(object? source, int index, out object? item)
    {
        item = null;
        if (source is null || index < 0)
        {
            return false;
        }

        if (source is JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Array || index >= element.GetArrayLength())
            {
                return false;
            }

            item = JsonValueMaterializer.Materialize(element[index]);
            return true;
        }

        // The NON-generic IList is the right test: generic interfaces are invariant, so a
        // List<string> is not an IList<object?> and would otherwise fall through to ToItemList and
        // materialise all N items on every one of the loop's own N iterations — the exact O(N^2)
        // this method exists to avoid. List<T> and T[] both implement the non-generic IList.
        if (source is System.Collections.IList list)
        {
            if (index >= list.Count)
            {
                return false;
            }

            item = CopyContainers(list[index]);
            return true;
        }

        var items = ToItemList(source);
        if (index >= items.Count)
        {
            return false;
        }

        item = items[index];
        return true;
    }

    /// <summary>
    /// Copies a loop item, so that a handler that changes it changes neither the manifest, which every later run reads, nor the item
    /// of another step.
    /// </summary>
    /// <param name="value">An item, or a value inside one.</param>
    /// <returns>
    /// A copy of dictionaries, lists, arrays and <see cref="JsonNode"/>s, however deeply nested. Values that cannot change are returned
    /// as they are, and so are objects of any other type: they cannot be copied faithfully.
    /// </returns>
    /// <remarks>O(values in the item).</remarks>
    public static object? CopyContainers(object? value)
    {
        switch (value)
        {
            case Dictionary<string, object?> map:
                var mapCopy = new Dictionary<string, object?>(map.Count, map.Comparer);
                foreach (var (key, entry) in map)
                {
                    mapCopy[key] = CopyContainers(entry);
                }

                return mapCopy;
            case List<object?> list:
                var listCopy = new List<object?>(list.Count);
                foreach (var entry in list)
                {
                    listCopy.Add(CopyContainers(entry));
                }

                return listCopy;
            case object?[] array:
                // Clone() keeps the element type, which a caller may cast to.
                var arrayCopy = (object?[])array.Clone();
                for (var i = 0; i < arrayCopy.Length; i++)
                {
                    arrayCopy[i] = CopyContainers(arrayCopy[i]);
                }

                return arrayCopy;
            case Array values:
                return values.Clone();
            case JsonNode node:
                return node.DeepClone();
            default:
                return value;
        }
    }

    /// <summary>
    /// Fast-path check shared by the trigger-body and trigger-headers resolvers:
    /// every <c>@trigger…()</c> token starts with <c>@</c>, possibly preceded by
    /// whitespace. Skip the <see cref="string.Trim()"/> allocation and the prefix
    /// <see cref="string.StartsWith(string, StringComparison)"/> call when the first
    /// non-whitespace character isn't <c>@</c>.
    /// </summary>
    private static bool StartsWithAt(string? expression)
    {
        if (string.IsNullOrEmpty(expression))
        {
            return false;
        }

        for (var i = 0; i < expression.Length; i++)
        {
            var c = expression[i];
            if (char.IsWhiteSpace(c))
            {
                continue;
            }
            return c == '@';
        }

        return false;
    }

    private static bool TryResolveTriggerBodyExpression(string? expression, object? triggerData, out object? resolved)
    {
        resolved = null;
        if (!StartsWithAt(expression))
        {
            return false;
        }

        const string prefix = "@triggerBody()";
        var trimmed = expression!.Trim();
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var remainder = trimmed[prefix.Length..].Trim();
        if (string.IsNullOrEmpty(remainder))
        {
            resolved = triggerData;
            return true;
        }

        if (remainder.StartsWith("?.", StringComparison.Ordinal))
        {
            remainder = remainder[2..];
        }
        else if (remainder.StartsWith(".", StringComparison.Ordinal))
        {
            remainder = remainder[1..];
        }
        else
        {
            return false;
        }

        if (triggerData is null)
        {
            resolved = null;
            return true;
        }

        var payload = triggerData is JsonElement jsonElement
            ? jsonElement
            : JsonSerializer.SerializeToElement(triggerData);

        if (Expressions.ExpressionPathHelper.TryResolvePath(payload, remainder, out var target))
        {
            resolved = target;
            return true;
        }

        resolved = null;
        return true;
    }

    private static bool TryResolveTriggerHeadersExpression(string? expression, IReadOnlyDictionary<string, string>? headers, out object? resolved)
    {
        resolved = null;
        if (!StartsWithAt(expression))
        {
            return false;
        }

        const string prefix = "@triggerHeaders()";
        var trimmed = expression!.Trim();
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var remainder = trimmed[prefix.Length..].Trim();
        if (string.IsNullOrEmpty(remainder))
        {
            resolved = headers;
            return true;
        }

        string? headerName = null;
        // `['x']` / `["x"]` need at least 4 chars; without this guard, `"[']"` (length 3)
        // satisfies both StartsWith and EndsWith and the `[2..^2]` slice throws.
        if (remainder.Length >= 4 && remainder.StartsWith("['", StringComparison.Ordinal) && remainder.EndsWith("']", StringComparison.Ordinal))
            headerName = remainder[2..^2];
        else if (remainder.Length >= 4 && remainder.StartsWith("[\"", StringComparison.Ordinal) && remainder.EndsWith("\"]", StringComparison.Ordinal))
            headerName = remainder[2..^2];

        if (headerName is not null)
        {
            resolved = headers is not null && headers.TryGetValue(headerName, out var value) ? ItemsOfHeader(value) : null;
            return true;
        }

        return false;
    }

}
