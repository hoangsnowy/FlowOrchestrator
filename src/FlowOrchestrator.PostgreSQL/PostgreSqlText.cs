using System.Text;

namespace FlowOrchestrator.PostgreSQL;

/// <summary>Makes free text fit for a column of the type <c>text</c>.</summary>
internal static class PostgreSqlText
{
    /// <summary>Replaces each NUL, and each half of a surrogate pair, by U+FFFD.</summary>
    /// <param name="text">A text that a handler, a user or the operating system wrote, such as the message of an exception.</param>
    /// <returns>The same text, or a copy that PostgreSQL takes.</returns>
    /// <remarks>
    /// PostgreSQL has no NUL in a text and refuses the whole statement (SQLSTATE 22021); messages of native libraries end with one now and then. Half of a pair is no UTF-8, so Npgsql does not
    /// send it; it is what is left when somebody cuts a text in the middle of an emoji. JSON needs none of this: both are escaped or replaced there.
    /// </remarks>
    public static string? Storable(string? text)
    {
        if (text is null || (!text.Contains('\0') && text.AsSpan().IndexOfAnyInRange('\uD800', '\uDFFF') < 0))
        {
            return text;
        }

        var storable = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            // The enumeration already gives U+FFFD for half of a pair.
            storable.Append(rune.Value == 0 ? Rune.ReplacementChar : rune);
        }

        return storable.ToString();
    }
}
