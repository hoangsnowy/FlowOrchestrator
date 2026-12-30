namespace FlowOrchestrator.PostgreSQL;

/// <summary>Makes free text fit for a column of the type <c>text</c>.</summary>
internal static class PostgreSqlText
{
    /// <summary>Replaces each NUL by U+FFFD.</summary>
    /// <param name="text">A text that a handler, a user or the operating system wrote, such as the message of an exception.</param>
    /// <returns>The same text, or a copy without a NUL.</returns>
    /// <remarks>
    /// PostgreSQL has no NUL in a text and refuses the whole statement (SQLSTATE 22021). Messages of native libraries end with one now and then. JSON needs none of this: a NUL is escaped there.
    /// </remarks>
    public static string? Storable(string? text) => text is not null && text.Contains('\0') ? text.Replace('\0', '\uFFFD') : text;
}
