using System.Text.RegularExpressions;

namespace FlowOrchestrator.Tests.Shared;

/// <summary>The SQL that the documentation tells its readers to run. The tests run these very statements, so that they cannot go out of date.</summary>
internal static class DocumentedSql
{
    /// <summary>The one block of a page whose first line begins with a text.</summary>
    /// <param name="page">The page in <c>docs/articles</c>.</param>
    /// <param name="firstLine">What the first line begins with.</param>
    /// <returns>The statements.</returns>
    public static string Block(string page, string firstLine)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory!.FullName, "FlowOrchestrator.slnx")))
        {
            directory = directory.Parent;
        }

        var text = File.ReadAllText(Path.Combine(directory.FullName, "docs", "articles", page)).Replace("\r\n", "\n", StringComparison.Ordinal);
        return Regex.Matches(text, "^(?<indent> *)```sql\n(?<sql>.*?)^ *```", RegexOptions.Multiline | RegexOptions.Singleline)
            .Select(m => Regex.Replace(m.Groups["sql"].Value, "^" + m.Groups["indent"].Value, "", RegexOptions.Multiline)).Single(sql => sql.StartsWith(firstLine, StringComparison.Ordinal));
    }
}
