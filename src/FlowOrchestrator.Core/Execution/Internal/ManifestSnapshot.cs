using System.Buffers;
using System.Collections;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Serialization.Internal;

namespace FlowOrchestrator.Core.Execution.Internal;

/// <summary>
/// The steps of a manifest as text that means the same in every process: what a pinned run is stored under, and executed from.
/// </summary>
/// <remarks>
/// <para>
/// Format <c>fo-manifest/1</c>. Equal steps give equal bytes on every framework, so the hash of the text names the version. Steps and what
/// they run after keep the order of the source; the keys of input objects are sorted; defaults are left out, so that a property added
/// later does not change the hash of a manifest that does not use it. Triggers are not part of it: they mean nothing to a run that has
/// started.
/// </para>
/// <para>
/// Not <c>StepMetadataJsonConverter</c>, which writes what the flow store shows and drops what it does not know. A property that is added
/// to the manifest types has to be handled here; a test fails until it is.
/// </para>
/// <para>Runs at startup and when a version is loaded, never per step.</para>
/// </remarks>
internal sealed class ManifestSnapshot
{
    /// <summary>The value of <c>FlowManifestVersion.FormatVersion</c> for this format.</summary>
    public const byte FormatVersion = 1;

    private const string FormatName = "fo-manifest/1";
    private const string LoopType = "ForEach";

    /// <summary>Levels of nesting inside one input value; a value that contains itself ends here.</summary>
    private const int MaxValueDepth = 60;

    private const int MaxDocumentDepth = 1000;

    // Spelled out, because the framework's default encoder may change what it escapes between versions, and with it every hash.
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.BasicLatin),
        MaxDepth = MaxDocumentDepth
    };

    private ManifestSnapshot(string json, StepCollection steps)
    {
        Json = json;
        Hash = HashOf(json);
        Steps = steps;
    }

    /// <summary>The text.</summary>
    public string Json { get; }

    /// <summary>SHA-256 of the UTF-8 text, in 64 lower-case hexadecimal digits.</summary>
    public string Hash { get; }

    /// <summary>The steps as read back from the text, which is what a pinned run executes.</summary>
    public StepCollection Steps { get; }

    /// <summary>Takes a snapshot of <paramref name="steps"/>.</summary>
    /// <param name="steps">The steps of a registered manifest.</param>
    /// <param name="errors">What cannot be stored without changing it, each with the step, the path and the type; empty on success.</param>
    /// <returns>The snapshot, or <see langword="null"/> when there are errors.</returns>
    public static ManifestSnapshot? TryCreate(StepCollection steps, out IReadOnlyList<string> errors)
    {
        var found = new List<string>();
        errors = found;
        var json = Write(steps, found);
        if (found.Count > 0)
        {
            return null;
        }

        // A second net under the checks above: whatever is read back has to say the same.
        var readBack = Read(json);
        var again = Write(readBack, found);
        if (found.Count == 0 && !string.Equals(json, again, StringComparison.Ordinal))
        {
            found.Add("the steps read back from the snapshot are not the steps that were written.");
        }

        return found.Count == 0 ? new ManifestSnapshot(json, readBack) : null;
    }

    /// <summary>Reads the steps back from the text of a snapshot.</summary>
    /// <param name="json">The text.</param>
    /// <returns>The steps. Integers are <see langword="long"/>, objects dictionaries, and arrays lists.</returns>
    /// <exception cref="JsonException">The text is not a snapshot in this format.</exception>
    public static StepCollection Read(string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = MaxDocumentDepth });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("format", out var format) || !format.ValueEquals(FormatName))
        {
            throw new JsonException($"Not a manifest snapshot in the format '{FormatName}'.");
        }

        return ReadSteps(Required(root, "steps", JsonValueKind.Array));
    }

    /// <summary>The name of the version that <paramref name="json"/> describes.</summary>
    /// <param name="json">The text of a snapshot.</param>
    /// <returns>64 lower-case hexadecimal digits.</returns>
    public static string HashOf(string json) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));

    private static string Write(StepCollection steps, List<string> errors)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("format", FormatName);
            WriteSteps(writer, steps, parentPath: null, errors);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteSteps(Utf8JsonWriter writer, StepCollection steps, string? parentPath, List<string> errors)
    {
        writer.WriteStartArray("steps");
        foreach (var (key, step) in steps)
        {
            WriteStep(writer, key, step, parentPath is null ? key : $"{parentPath}.{key}", errors);
        }

        writer.WriteEndArray();
    }

    private static void WriteStep(Utf8JsonWriter writer, string key, StepMetadata? step, string path, List<string> errors)
    {
        var loop = step as LoopStepMetadata;
        if (step is null || (loop is null && step.GetType() != typeof(StepMetadata)))
        {
            errors.Add($"step '{path}' is {(step is null ? "null" : $"a '{step.GetType()}', whose own properties would be lost")}.");
            return;
        }

        if (loop is not null && !string.Equals(loop.Type, LoopType, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"step '{path}' is a loop of the type '{loop.Type}'; only '{LoopType}' loops can be pinned.");
            return;
        }

        CheckText(key, $"step '{path}': its key", errors);
        CheckText(step.Type, $"step '{path}': its type", errors);

        writer.WriteStartObject();
        writer.WriteString("key", key);
        writer.WriteString("type", step.Type);
        WriteRunAfter(writer, step.RunAfter, path, errors);
        if (step.Inputs is { Count: > 0 } inputs)
        {
            writer.WritePropertyName("inputs");
            WriteValue(writer, Normalize(inputs, path, "inputs", 0, errors));
        }

        if (loop is not null)
        {
            if (loop.ForEach is not null)
            {
                writer.WritePropertyName("forEach");
                WriteValue(writer, Normalize(loop.ForEach, path, "forEach", 0, errors));
            }

            if (loop.ConcurrencyLimit != 1)
            {
                writer.WriteNumber("concurrencyLimit", loop.ConcurrencyLimit);
            }

            // Always there, also when empty: it is what tells a loop from a step.
            WriteSteps(writer, loop.Steps ?? [], path, errors);
        }

        writer.WriteEndObject();
    }

    private static void WriteRunAfter(Utf8JsonWriter writer, RunAfterCollection? runAfter, string path, List<string> errors)
    {
        if (runAfter is not { Count: > 0 })
        {
            return;
        }

        writer.WriteStartArray("runAfter");
        foreach (var (key, condition) in runAfter)
        {
            CheckText(key, $"step '{path}': a key in runAfter", errors);
            writer.WriteStartObject();
            writer.WriteString("key", key);
            if (condition?.Statuses is { Length: > 0 } statuses)
            {
                writer.WriteStartArray("statuses");
                foreach (var status in statuses)
                {
                    if (!Enum.IsDefined(status))
                    {
                        errors.Add($"step '{path}': runAfter '{key}' names a status that does not exist ({status}).");
                    }

                    writer.WriteStringValue(status.ToString());
                }

                writer.WriteEndArray();
            }

            if (!string.IsNullOrEmpty(condition?.When))
            {
                CheckText(condition.When, $"step '{path}': the When clause of runAfter '{key}'", errors);
                writer.WriteString("when", condition.When);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    /// <summary>
    /// Turns an input value into the form it is stored in and handed to handlers: text, truth values, <see langword="long"/>,
    /// <see langword="double"/>, <see langword="decimal"/>, sorted dictionaries, and lists. Anything else is an error.
    /// </summary>
    private static object? Normalize(object? value, string step, string path, int depth, List<string> errors)
    {
        if (depth > MaxValueDepth)
        {
            errors.Add($"step '{step}': {path} is nested too deeply, or contains itself.");
            return null;
        }

        switch (value)
        {
            case null or bool:
                return value;
            case string text:
                CheckText(text, $"step '{step}': {path}", errors);
                return text;
            case JsonElement element:
                return Normalize(JsonValueMaterializer.Materialize(element), step, path, depth + 1, errors);
            case JsonNode node:
                return Normalize(JsonSerializer.SerializeToElement(node), step, path, depth + 1, errors);
            case sbyte or byte or short or ushort or int or uint or long:
                return Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
            case float.NaN or float.PositiveInfinity or float.NegativeInfinity or double.NaN or double.PositiveInfinity or double.NegativeInfinity:
                errors.Add($"step '{step}': {path} is {value}, which JSON has no number for.");
                return null;
            case ulong or float or double or decimal:
                return NormalizeNumber(value);
            case byte[]:
                // As a list of numbers, a handler that binds its input to byte[] could not read it.
                return Reject(value, step, path, errors);
            case IDictionary map when TryGetTextKeys(map, out var keys):
                var sorted = new Dictionary<string, object?>(keys.Count, StringComparer.Ordinal);
                foreach (var key in keys)
                {
                    CheckText(key, $"step '{step}': a key in {path}", errors);
                    sorted[key] = Normalize(map[key], step, $"{path}.{key}", depth + 1, errors);
                }

                return sorted;
            case IList and not IDictionary:
                var list = new List<object?>(((IList)value).Count);
                foreach (var item in (IList)value)
                {
                    list.Add(Normalize(item, step, $"{path}[{list.Count}]", depth + 1, errors));
                }

                return list;
            default:
                return Reject(value, step, path, errors);
        }
    }

    /// <summary>One form for each number: whole ones are <see langword="long"/> where they fit, whatever they were written as.</summary>
    private static object NormalizeNumber(object value)
    {
        const double longRange = 9223372036854775808d;
        var number = value is double or decimal ? value : null;
        if (number is not double)
        {
            // As the text says it: 0.1f is 0.1 and not 0.10000000149011612, and a decimal is only kept where double would round it.
            number = JsonValueMaterializer.Materialize(JsonSerializer.SerializeToElement(value, value.GetType()));
        }

        return number switch
        {
            double real when real == Math.Truncate(real) && real is >= -longRange and < longRange => (long)real,
            decimal exact when exact == decimal.Truncate(exact) && exact is >= long.MinValue and <= long.MaxValue => (long)exact,
            _ => number!
        };
    }

    /// <summary>
    /// The keys of <paramref name="map"/> in ordinal order, when it is a <see cref="Dictionary{TKey,TValue}"/> with string keys that tells
    /// keys apart as the stored form does.
    /// </summary>
    private static bool TryGetTextKeys(IDictionary map, out List<string> keys)
    {
        keys = [];
        var type = map.GetType();
        if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(Dictionary<,>) || type.GenericTypeArguments[0] != typeof(string))
        {
            return false;
        }

        var comparer = type.GetProperty(nameof(Dictionary<string, object>.Comparer))!.GetValue(map);
        if (!StringComparer.Ordinal.Equals(comparer) && !EqualityComparer<string>.Default.Equals(comparer))
        {
            return false;
        }

        keys.AddRange(map.Keys.Cast<string>());
        keys.Sort(StringComparer.Ordinal);
        return true;
    }

    private static object? Reject(object value, string step, string path, List<string> errors)
    {
        var advice = value is IDictionary
            ? "use a Dictionary<string, object?> with the default comparer"
            : "use text, numbers, true or false, dictionaries with text keys and lists, or let the handler look the value up";
        errors.Add($"step '{step}': {path} is a '{value.GetType()}', which cannot be stored without changing it; {advice}.");
        return null;
    }

    private static void CheckText(string? text, string what, List<string> errors)
    {
        if (text is null)
        {
            errors.Add($"{what} is null.");
            return;
        }

        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i]))
            {
                continue;
            }

            if (!char.IsSurrogatePair(text, i))
            {
                errors.Add($"{what} is not valid text: it has half a surrogate pair at position {i}.");
                return;
            }

            i++;
        }
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case bool truth:
                writer.WriteBooleanValue(truth);
                break;
            case string text:
                writer.WriteStringValue(text);
                break;
            case long whole:
                writer.WriteNumberValue(whole);
                break;
            case double real:
                writer.WriteNumberValue(real);
                break;
            case decimal exact:
                writer.WriteNumberValue(exact);
                break;
            case Dictionary<string, object?> map:
                writer.WriteStartObject();
                foreach (var (key, entry) in map)
                {
                    writer.WritePropertyName(key);
                    WriteValue(writer, entry);
                }

                writer.WriteEndObject();
                break;
            default:
                writer.WriteStartArray();
                foreach (var item in (List<object?>)value)
                {
                    WriteValue(writer, item);
                }

                writer.WriteEndArray();
                break;
        }
    }

    private static StepCollection ReadSteps(JsonElement array)
    {
        var steps = new StepCollection();
        foreach (var element in array.EnumerateArray())
        {
            var step = element.TryGetProperty("steps", out _)
                ? new LoopStepMetadata
                {
                    ForEach = element.TryGetProperty("forEach", out var source) ? JsonValueMaterializer.Materialize(source) : null,
                    ConcurrencyLimit = element.TryGetProperty("concurrencyLimit", out var limit) ? limit.GetInt32() : 1,
                    Steps = ReadSteps(Required(element, "steps", JsonValueKind.Array))
                }
                : new StepMetadata();
            step.Type = Required(element, "type", JsonValueKind.String).GetString()!;
            if (element.TryGetProperty("runAfter", out var runAfter))
            {
                step.RunAfter = ReadRunAfter(runAfter);
            }

            if (element.TryGetProperty("inputs", out var inputs))
            {
                step.Inputs = JsonValueMaterializer.Materialize(inputs) as Dictionary<string, object?>
                    ?? throw new JsonException("The inputs of a step are not an object.");
            }

            steps.Add(Required(element, "key", JsonValueKind.String).GetString()!, step);
        }

        return steps;
    }

    private static RunAfterCollection ReadRunAfter(JsonElement array)
    {
        var runAfter = new RunAfterCollection();
        foreach (var element in array.EnumerateArray())
        {
            runAfter.Add(Required(element, "key", JsonValueKind.String).GetString()!, new RunAfterCondition
            {
                Statuses = element.TryGetProperty("statuses", out var statuses)
                    ? [.. statuses.EnumerateArray().Select(static status => Enum.Parse<StepStatus>(status.GetString()!))]
                    : null,
                When = element.TryGetProperty("when", out var when) ? when.GetString() : null
            });
        }

        return runAfter;
    }

    private static JsonElement Required(JsonElement element, string name, JsonValueKind kind)
        => element.TryGetProperty(name, out var value) && value.ValueKind == kind
            ? value
            : throw new JsonException($"A manifest snapshot has no '{name}' where one is expected.");
}
