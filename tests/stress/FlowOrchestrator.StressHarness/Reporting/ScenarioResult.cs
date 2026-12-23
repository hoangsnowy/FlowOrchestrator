using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FlowOrchestrator.StressHarness.Reporting;

/// <summary>Outcome of one explicit invariant (the only things the harness passes or fails on).</summary>
/// <param name="Name">Short invariant name.</param>
/// <param name="Passed">Whether it held.</param>
/// <param name="Detail">Numbers behind the verdict.</param>
internal sealed record InvariantResult(string Name, bool Passed, string Detail);

/// <summary>
/// Everything one scenario produced: parameters, structured metrics (for the JSON), a Markdown
/// narrative (for humans), invariant verdicts and free-form observations.
/// </summary>
/// <param name="scenario">Scenario name.</param>
internal sealed class ScenarioResult(string scenario)
{
    /// <summary>Scenario name.</summary>
    public string Scenario { get; } = scenario;

    /// <summary><c>PASS</c> / <c>FAIL</c> (an invariant broke) / <c>MEASURED</c> (no invariant) / <c>SKIPPED</c>.</summary>
    public string Verdict => Skipped is not null
        ? "SKIPPED"
        : Invariants.Count == 0 ? "MEASURED" : Invariants.TrueForAll(i => i.Passed) ? "PASS" : "FAIL";

    /// <summary>Why the scenario did not run, when it did not.</summary>
    public string? Skipped { get; set; }

    /// <summary>Wall time of the whole scenario.</summary>
    public double ElapsedSeconds { get; set; }

    /// <summary>Effective parameters.</summary>
    public Dictionary<string, object?> Parameters { get; } = new(StringComparer.Ordinal);

    /// <summary>Structured metrics, scenario-specific.</summary>
    public Dictionary<string, object?> Metrics { get; } = new(StringComparer.Ordinal);

    /// <summary>Invariant verdicts.</summary>
    public List<InvariantResult> Invariants { get; } = [];

    /// <summary>Things that look wrong or notable but are not pass/fail invariants.</summary>
    public List<string> Observations { get; } = [];

    /// <summary>Human-readable body, rendered into the scenario's <c>.md</c>.</summary>
    [JsonIgnore]
    public StringBuilder Markdown { get; } = new();

    /// <summary>Adds an invariant verdict.</summary>
    /// <param name="name">Invariant name.</param>
    /// <param name="passed">Whether it held.</param>
    /// <param name="detail">Supporting numbers.</param>
    public void Check(string name, bool passed, string detail) => Invariants.Add(new InvariantResult(name, passed, detail));

    /// <summary>Appends one Markdown line (invariant culture formatting).</summary>
    /// <param name="line">The line.</param>
    public void Line(FormattableString line) => Markdown.AppendLine(line.ToString(CultureInfo.InvariantCulture));

    /// <summary>Appends one Markdown line.</summary>
    /// <param name="line">The line.</param>
    public void Line(string line = "") => Markdown.AppendLine(line);
}

/// <summary>Writes <c>&lt;scenario&gt;.json</c>, <c>&lt;scenario&gt;.md</c> and a combined <c>summary.md</c>.</summary>
internal static class ReportWriter
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Writes the files for one scenario.</summary>
    /// <param name="directory">Output directory (created when missing).</param>
    /// <param name="meta">Run metadata.</param>
    /// <param name="result">Scenario result.</param>
    /// <returns>Path of the Markdown file.</returns>
    public static string Write(string directory, RunMetadata meta, ScenarioResult result)
    {
        Directory.CreateDirectory(directory);
        var json = JsonSerializer.Serialize(new { meta, result }, Json);
        File.WriteAllText(Path.Combine(directory, result.Scenario + ".json"), json);

        var md = new StringBuilder();
        md.AppendLine(CultureInfo.InvariantCulture, $"# {result.Scenario} — {result.Verdict}");
        md.AppendLine();
        AppendMeta(md, meta);
        md.AppendLine();
        if (result.Skipped is not null)
        {
            md.AppendLine(CultureInfo.InvariantCulture, $"**Skipped:** {result.Skipped}");
        }
        else
        {
            md.AppendLine("## Parameters");
            md.AppendLine();
            foreach (var (k, v) in result.Parameters)
            {
                md.AppendLine(CultureInfo.InvariantCulture, $"- `{k}` = {Format(v)}");
            }

            md.AppendLine();
            md.Append(result.Markdown);
            md.AppendLine();
            if (result.Invariants.Count > 0)
            {
                md.AppendLine("## Invariants");
                md.AppendLine();
                md.AppendLine("| Invariant | Result | Detail |");
                md.AppendLine("|---|---|---|");
                foreach (var inv in result.Invariants)
                {
                    md.AppendLine(CultureInfo.InvariantCulture, $"| {inv.Name} | {(inv.Passed ? "PASS" : "**FAIL**")} | {inv.Detail.Replace("|", "\\|", StringComparison.Ordinal)} |");
                }

                md.AppendLine();
            }

            if (result.Observations.Count > 0)
            {
                md.AppendLine("## Observations");
                md.AppendLine();
                foreach (var o in result.Observations)
                {
                    md.AppendLine(CultureInfo.InvariantCulture, $"- {o}");
                }
            }
        }

        var path = Path.Combine(directory, result.Scenario + ".md");
        File.WriteAllText(path, md.ToString());
        return path;
    }

    /// <summary>Writes <c>summary.md</c> with one line per scenario.</summary>
    /// <param name="directory">Output directory.</param>
    /// <param name="meta">Run metadata.</param>
    /// <param name="results">Every scenario result.</param>
    public static void WriteSummary(string directory, RunMetadata meta, IReadOnlyList<ScenarioResult> results)
    {
        var md = new StringBuilder();
        md.AppendLine("# FlowOrchestrator stress harness — summary");
        md.AppendLine();
        AppendMeta(md, meta);
        md.AppendLine();
        md.AppendLine("| Scenario | Verdict | Elapsed | Failed invariants |");
        md.AppendLine("|---|---|---:|---|");
        foreach (var r in results)
        {
            var failed = string.Join("; ", r.Invariants.Where(i => !i.Passed).Select(i => i.Name));
            md.AppendLine(CultureInfo.InvariantCulture, $"| [{r.Scenario}]({r.Scenario}.md) | {r.Verdict} | {r.ElapsedSeconds:0.0} s | {(failed.Length == 0 ? "-" : failed)} |");
        }

        File.WriteAllText(Path.Combine(directory, "summary.md"), md.ToString());
    }

    private static void AppendMeta(StringBuilder md, RunMetadata meta)
    {
        md.AppendLine("| | |");
        md.AppendLine("|---|---|");
        md.AppendLine(CultureInfo.InvariantCulture, $"| Started (UTC) | {meta.StartedAtUtc:yyyy-MM-dd HH:mm:ss} |");
        md.AppendLine(CultureInfo.InvariantCulture, $"| Commit | `{meta.GitSha}` ({meta.GitBranch}) |");
        md.AppendLine(CultureInfo.InvariantCulture, $"| Backend / runtime / replicas | {meta.Backend} / {meta.Runtime} / {meta.Replicas} |");
        md.AppendLine(CultureInfo.InvariantCulture, $"| Machine | {meta.Cpu}, {meta.LogicalCores} logical cores, {meta.MemoryGiB} GiB, {meta.Os} |");
        md.AppendLine(CultureInfo.InvariantCulture, $"| .NET | {meta.DotnetRuntime}, Server GC = {meta.ServerGc}, {meta.Configuration} |");
        md.AppendLine(CultureInfo.InvariantCulture, $"| Command | `{meta.CommandLine}` |");
    }

    private static string Format(object? v) => v switch
    {
        null => "null",
        string s => s,
        System.Collections.IEnumerable e => string.Join(", ", e.Cast<object?>().Select(x => Convert.ToString(x, CultureInfo.InvariantCulture))),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? string.Empty,
    };
}
