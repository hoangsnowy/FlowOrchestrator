using System.Globalization;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.StressHarness.Cli;
using FlowOrchestrator.StressHarness.Instrumentation;
using FlowOrchestrator.StressHarness.Reporting;

namespace FlowOrchestrator.StressHarness.Scenarios;

/// <summary>One selectable scenario.</summary>
internal interface IScenario
{
    /// <summary>CLI name (<c>--scenario</c>).</summary>
    string Name { get; }

    /// <summary>Runs the scenario and fills <paramref name="result"/>.</summary>
    /// <param name="options">Command line.</param>
    /// <param name="result">Result to fill.</param>
    /// <param name="ct">Cancellation (Ctrl+C).</param>
    /// <returns>A task that completes when the scenario is done.</returns>
    Task RunAsync(HarnessOptions options, ScenarioResult result, CancellationToken ct);
}

/// <summary>Rendering and bookkeeping shared by the scenarios.</summary>
internal static class ScenarioSupport
{
    /// <summary>Formats with invariant culture.</summary>
    /// <param name="value">A formattable string.</param>
    /// <returns>The text.</returns>
    public static string Inv(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>The minute a cron run is for.</summary>
    /// <param name="run">The run.</param>
    /// <returns>
    /// The time in the id of its tick, where the runtime gives it one (Service Bus); otherwise the minute it started in. A broker delivers a
    /// tick by its own clock: where that is seconds ahead of the host's, the run starts in the minute before.
    /// </returns>
    public static DateTimeOffset CronMinute(FlowRunRecord run)
    {
        const int length = 28; // 2026-12-26T04:40:00.0000000Z
        var time = run.BackgroundJobId is { Length: > length } id
            && DateTimeOffset.TryParseExact(id.AsSpan(id.Length - length), "O", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var tick) ? tick : run.StartedAt;
        return new DateTimeOffset(time.UtcTicks - (time.UtcTicks % TimeSpan.TicksPerMinute), TimeSpan.Zero);
    }

    /// <summary>Store operations normalised to one unit of work (a step, an iteration, a signal).</summary>
    /// <param name="ops">Counter snapshot.</param>
    /// <param name="units">Units of work in the interval.</param>
    /// <returns>Per-unit rows, most frequent first.</returns>
    public static List<StorePerUnit> PerUnit(IReadOnlyList<StoreOpSnapshot> ops, double units)
    {
        var list = new List<StorePerUnit>(ops.Count);
        foreach (var op in ops)
        {
            list.Add(new StorePerUnit(op.Op, op.Calls / units, op.Rows / units, op.MeanMicros, op.TotalMs * 1000 / units));
        }

        return list;
    }

    /// <summary>Renders <see cref="PerUnit"/> as a Markdown table.</summary>
    /// <param name="result">Target.</param>
    /// <param name="rows">Rows.</param>
    /// <param name="unit">Name of the unit ("step", "iteration", …).</param>
    public static void StoreTable(ScenarioResult result, IReadOnlyList<StorePerUnit> rows, string unit)
    {
        result.Line($"| Store operation | calls / {unit} | rows / {unit} | µs / call | µs / {unit} |");
        result.Line("|---|---:|---:|---:|---:|");
        double calls = 0, micros = 0, rowsTotal = 0;
        foreach (var r in rows)
        {
            calls += r.CallsPerUnit;
            micros += r.MicrosPerUnit;
            rowsTotal += r.RowsPerUnit;
            result.Line($"| `{r.Op}` | {r.CallsPerUnit:0.###} | {(r.RowsPerUnit > 0 ? r.RowsPerUnit.ToString("0.#", CultureInfo.InvariantCulture) : "-")} | {r.MeanMicrosPerCall:0.##} | {r.MicrosPerUnit:0.##} |");
        }

        result.Line($"| **total** | **{calls:0.##}** | **{rowsTotal:0.#}** | | **{micros:0.##}** |");
    }

    /// <summary>Renders the Warning+ log groups and server-side HTTP outcome.</summary>
    /// <param name="result">Target.</param>
    /// <param name="instruments">Instruments of the host.</param>
    public static void LogSection(ScenarioResult result, Hosting.Instruments instruments)
    {
        var groups = instruments.Logs.Groups();
        result.Metrics["logGroups"] = groups;
        result.Line();
        result.Line($"### Host log (Warning+): {instruments.Logs.Errors} error(s), {instruments.Logs.Warnings} warning(s)");
        if (groups.Count == 0)
        {
            return;
        }

        result.Line();
        result.Line("| Level | Category | Exception | Count | First message |");
        result.Line("|---|---|---|---:|---|");
        foreach (var g in groups)
        {
            var msg = (g.FirstMessage ?? string.Empty).ReplaceLineEndings(" ").Replace("|", "\\|", StringComparison.Ordinal);
            result.Line($"| {g.Level} | `{g.Category}` | `{g.ExceptionType}` | {g.Count} | {msg} |");
        }
    }

    /// <summary>
    /// Waits (one shared budget, not one per run) for every run to publish <c>run.completed</c>.
    /// </summary>
    /// <param name="host">Host whose tracker the runs report into.</param>
    /// <param name="runIds">Runs to wait for.</param>
    /// <param name="settle">Total budget.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Descriptions of the runs that did not complete (empty when all did).</returns>
    public static async Task<List<string>> AwaitAllAsync(Hosting.HarnessHost host, IEnumerable<Guid> runIds, TimeSpan settle, CancellationToken ct)
    {
        var ids = runIds.ToList();
        var all = ids.Select(id => host.Instruments.Runs.Watch(id).Completion).ToArray();
        try
        {
            await Task.WhenAll(all).WaitAsync(settle, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Reported below, per run.
        }

        var stuck = new List<string>();
        foreach (var id in ids.Where(id => !host.Instruments.Runs.Watch(id).Completion.IsCompleted))
        {
            stuck.Add(await DescribeStuckRunAsync(host.Services, id).ConfigureAwait(false));
        }

        return stuck;
    }

    /// <summary>Describes the statuses of a run that did not finish, for the report.</summary>
    /// <param name="services">Host services.</param>
    /// <param name="runId">The stuck run.</param>
    /// <returns>A compact description.</returns>
    public static async Task<string> DescribeStuckRunAsync(IServiceProvider services, Guid runId)
    {
        var runtime = services.GetRequiredService<IFlowRunRuntimeStore>();
        var statuses = await runtime.GetStepStatusesAsync(runId).ConfigureAwait(false);
        var runStatus = await runtime.GetRunStatusAsync(runId).ConfigureAwait(false);
        var nonTerminal = statuses.Where(kv => kv.Value is Core.Abstractions.StepStatus.Running or Core.Abstractions.StepStatus.Pending)
            .Select(kv => $"{kv.Key}={kv.Value}").Take(8);
        return $"{runId} run={runStatus ?? "?"} steps={statuses.Count} non-terminal=[{string.Join(", ", nonTerminal)}]";
    }
}

/// <summary>Store cost normalised to one unit of work.</summary>
/// <param name="Op">Operation.</param>
/// <param name="CallsPerUnit">Calls per unit.</param>
/// <param name="RowsPerUnit">Rows returned per unit.</param>
/// <param name="MeanMicrosPerCall">Mean µs per call.</param>
/// <param name="MicrosPerUnit">µs spent in this operation per unit.</param>
internal sealed record StorePerUnit(string Op, double CallsPerUnit, double RowsPerUnit, double MeanMicrosPerCall, double MicrosPerUnit);
