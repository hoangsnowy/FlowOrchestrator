using System.Text.RegularExpressions;

namespace FlowOrchestrator.Docs.Tests;

/// <summary>The documents of the repository and the source that they describe, read once from the checkout that the tests were built in.</summary>
internal static partial class Documentation
{
    /// <summary>The root of the repository.</summary>
    public static string Root { get; } = FindRoot();

    /// <summary>Every document for readers of the library: path from the root with <c>/</c>, and the text with <c>\n</c>.</summary>
    /// <remarks>Without the changelog and the benchmark reports, which describe one day and are not corrected afterwards.</remarks>
    public static IReadOnlyDictionary<string, string> Pages { get; } =
        Directory.GetFiles(Path.Combine(Root, "docs", "articles"), "*.md")
            .Concat(new[] { "README.md", "SECURITY.md", "CONTRIBUTING.md", "docs/index.md", "samples/README.md", "tests/README.md" }.Select(p => Path.Combine(Root, p)))
            .ToDictionary(p => Path.GetRelativePath(Root, p).Replace('\\', '/'), Read, StringComparer.Ordinal);

    /// <summary>All pages in one text, for "is it named anywhere".</summary>
    public static string AllPages { get; } = string.Join('\n', Pages.Values);

    /// <summary>The C# source of the packages: path from the root, and the text.</summary>
    public static IReadOnlyDictionary<string, string> Source { get; } =
        Directory.GetFiles(Path.Combine(Root, "src"), "*.cs", SearchOption.AllDirectories)
            .Select(p => (Full: p, Path: Path.GetRelativePath(Root, p).Replace('\\', '/')))
            .Where(p => !p.Path.Contains("/obj/", StringComparison.Ordinal) && !p.Path.Contains("/bin/", StringComparison.Ordinal))
            .ToDictionary(p => p.Path, p => Read(p.Full), StringComparer.Ordinal);

    /// <summary>The source in one text.</summary>
    public static string AllSource { get; } = string.Join('\n', Source.Values);

    /// <summary>The page without its fenced blocks. The line numbers stay the same.</summary>
    /// <param name="text">The text of a page.</param>
    /// <returns>The text with an empty line for each line of a fenced block.</returns>
    public static string WithoutFences(string text) => Fence().Replace(text, m => new string('\n', m.Value.Count(c => c == '\n')));

    /// <summary>The number of the line that a position is in, from 1.</summary>
    /// <param name="text">The text.</param>
    /// <param name="index">The position.</param>
    /// <returns>The line number.</returns>
    public static int LineOf(string text, int index) => text.AsSpan(0, index).Count('\n') + 1;

    [GeneratedRegex(@"^([ ]*)```.*?^\1```", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex Fence();

    private static string Read(string path) => File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "FlowOrchestrator.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException($"No FlowOrchestrator.slnx above {AppContext.BaseDirectory}.");
    }
}
