using System.Buffers.Text;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace FlowOrchestrator.Core.Serialization;

/// <summary>
/// Replaces the escapes of single halves of a surrogate pair (<c>\ud83d</c> without its <c>\ude80</c>) in a JSON text by <c>\ufffd</c>. A sender produces them when it cuts a text in the
/// middle of an emoji.
/// </summary>
/// <remarks>
/// JSON allows them (RFC 8259 §8.2), and System.Text.Json parses them, but throws an <see cref="InvalidOperationException"/> later, whenever such a string, or the name of a property next to the
/// one that is looked for, is read. That can be long after the sender has got its answer: in a <c>When</c> clause it left the run without anybody who goes on with it. So they are replaced where
/// JSON comes in. Compiled into Core, the dashboard and the Service Bus runtime, which do not share internals.
/// </remarks>
internal static class JsonHalves
{
    private const int EscapeLength = 6;

    /// <summary>Replaces the halves in place: the replacement has the same length.</summary>
    /// <param name="json">A JSON text in UTF-8.</param>
    /// <returns>Whether there was one.</returns>
    public static bool Replace(Span<byte> json)
    {
        var replaced = false;
        for (var at = NextHalf(json, 0); at >= 0; at = NextHalf(json, at + EscapeLength))
        {
            "\\ufffd"u8.CopyTo(json[at..]);
            replaced = true;
        }

        return replaced;
    }

    /// <summary>The same for a text that must not change, because a signature covers it.</summary>
    /// <param name="json">A JSON text in UTF-8.</param>
    /// <returns><paramref name="json"/> itself, or a copy without halves when it has any.</returns>
    public static byte[] Clean(byte[] json)
    {
        if (NextHalf(json, 0) < 0)
        {
            return json;
        }

        var copy = json.AsSpan().ToArray();
        Replace(copy);
        return copy;
    }

    /// <summary>The same for a value that has been parsed.</summary>
    /// <param name="element">The value.</param>
    /// <returns><paramref name="element"/> itself, or a copy without halves when it has any.</returns>
    /// <remarks>O(length), without an allocation unless there is something to replace.</remarks>
    public static JsonElement Clean(JsonElement element)
    {
        if (element.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.String) || NextHalf(JsonMarshal.GetRawUtf8Value(element), 0) < 0)
        {
            return element;
        }

        var json = JsonMarshal.GetRawUtf8Value(element).ToArray();
        Replace(json);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>The position of the next escape of a half, or -1.</summary>
    private static int NextHalf(ReadOnlySpan<byte> json, int from)
    {
        // Most texts have no escape of this kind at all. A backslash only occurs in strings, and always with what it escapes, so they are read in pairs from the first one.
        if (json[from..].IndexOf("\\u"u8) < 0)
        {
            return -1;
        }

        for (var at = from; ;)
        {
            var next = json[at..].IndexOf((byte)'\\');
            if (next < 0)
            {
                return -1;
            }

            at += next;
            if (!TryReadEscape(json[at..], out var unit))
            {
                at += 2;
                if (at >= json.Length)
                {
                    return -1;
                }

                continue;
            }

            if (char.IsHighSurrogate(unit) && TryReadEscape(json[(at + EscapeLength)..], out var second) && char.IsLowSurrogate(second))
            {
                at += 2 * EscapeLength;
                continue;
            }

            if (char.IsSurrogate(unit))
            {
                return at;
            }

            at += EscapeLength;
        }
    }

    private static bool TryReadEscape(ReadOnlySpan<byte> text, out char unit)
    {
        unit = default;
        if (text.Length < EscapeLength || text[0] != '\\' || text[1] != 'u' || !Utf8Parser.TryParse(text[2..EscapeLength], out ushort value, out var read, 'x') || read != 4)
        {
            return false;
        }

        unit = (char)value;
        return true;
    }
}
