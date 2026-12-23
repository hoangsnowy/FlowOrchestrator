using System.Diagnostics;
using FlowOrchestrator.StressHarness.Analysis;
using FlowOrchestrator.StressHarness.Cli;
using FlowOrchestrator.StressHarness.Flows;
using FlowOrchestrator.StressHarness.Hosting;
using FlowOrchestrator.StressHarness.Instrumentation;
using FlowOrchestrator.StressHarness.Reporting;
using static FlowOrchestrator.StressHarness.Scenarios.ScenarioSupport;

namespace FlowOrchestrator.StressHarness.Scenarios;

/// <summary>
/// The O(n²) detector. One <c>ForEach</c> run per (size, limit, repetition), each on a fresh host so
/// no earlier run's rows inflate a later measurement. The pass condition is a flat per-iteration
/// cost: if any work on the step-completion path is O(steps in the run), the cost of an iteration
/// grows with the run's size, and a 2000-item run costs more per item than a 100-item run.
/// </summary>
internal sealed class ForEachScalingScenario : IScenario
{
    /// <inheritdoc/>
    public string Name => "foreach-scaling";

    /// <inheritdoc/>
    public async Task RunAsync(HarnessOptions options, ScenarioResult result, CancellationToken ct)
    {
        var sizes = options.Sizes.Order().ToList();
        result.Parameters["sizes"] = sizes;
        result.Parameters["concurrencyLimits"] = options.Limits;
        result.Parameters["bodySteps"] = options.BodySteps;
        result.Parameters["repeat"] = options.Repeat;
        result.Parameters["flatRatioThreshold"] = options.FlatRatio;
        result.Parameters["flow"] = $"prepare → ForEach(@triggerBody()?.items){{ c0 → … → c{options.BodySteps - 1} }} → done";

        // Warm-up: JIT and tiering are process-wide, so one discarded run makes the first measured
        // size comparable with the rest instead of paying every first-call cost.
        await MeasureAsync(options, options.Limits[0], Math.Min(sizes[0], 100), ct).ConfigureAwait(false);

        var all = new List<Sample>();
        foreach (var limit in options.Limits)
        {
            foreach (var size in sizes)
            {
                for (var rep = 0; rep < options.Repeat; rep++)
                {
                    ct.ThrowIfCancellationRequested();
                    var s = await MeasureAsync(options, limit, size, ct).ConfigureAwait(false);
                    all.Add(s);
                    Console.WriteLine(Inv($"  foreach L={limit} n={size} rep={rep + 1}: {s.WallMs:0} ms, {s.PerIterationMicros:0} µs/iter, status rows/iter={s.StatusRowsPerIteration:0.#}, {s.Status}"));
                }
            }
        }

        result.Metrics["samples"] = all;
        result.Line("## Per-iteration cost vs loop size");
        result.Line();
        result.Line("Per-iteration cost = wall time from trigger to `run.completed` ÷ items. Status rows/iteration = rows returned by both `GetStepStatusesAsync` overloads (the whole-run status map and the keyed frontier read) ÷ items — the deterministic per-step read signal, independent of machine speed; flat in items means O(1) status rows per step.");

        foreach (var limit in options.Limits)
        {
            var rows = all.Where(s => s.Limit == limit).ToList();
            var bySize = sizes.Select(n => (Size: n, Samples: rows.Where(r => r.Size == n).ToList())).ToList();

            result.Line();
            result.Line(Inv($"### ConcurrencyLimit = {limit}"));
            result.Line();
            result.Line("| Items | wall ms (median) | µs / iteration (median) | ×  vs smallest | late/early iteration gap (median) | store calls / iter | status rows / iter | KB alloc / iter | CPU µs / iter |");
            result.Line("|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
            var basePerIter = Median(bySize[0].Samples.Select(s => s.PerIterationMicros));
            foreach (var (size, samples) in bySize)
            {
                var perIter = Median(samples.Select(s => s.PerIterationMicros));
                result.Line(Inv($"| {size} | {Median(samples.Select(s => s.WallMs)):0} | {perIter:0.0} | {perIter / basePerIter:0.00}× | {Median(samples.Select(s => s.LateEarlyGapRatio)):0.00}× | {Median(samples.Select(s => s.StoreCallsPerIteration)):0.0} | {Median(samples.Select(s => s.StatusRowsPerIteration)):0.0} | {Median(samples.Select(s => s.AllocatedBytesPerIteration)) / 1024:0.0} | {Median(samples.Select(s => s.CpuMicrosPerIteration)):0.0} |"));
            }

            var smallest = bySize[0];
            var largest = bySize[^1];
            var ratio = Median(largest.Samples.Select(s => s.PerIterationMicros)) / Median(smallest.Samples.Select(s => s.PerIterationMicros));
            var rowsRatio = Median(largest.Samples.Select(s => s.StatusRowsPerIteration)) / Math.Max(1e-9, Median(smallest.Samples.Select(s => s.StatusRowsPerIteration)));
            var fit = LinearFit.FitPowerLaw(rows.Select(r => (double)r.Size).ToList(), rows.Select(r => r.WallMs).ToList());
            var rowsFit = LinearFit.FitPowerLaw(rows.Select(r => (double)r.Size).ToList(), rows.Select(r => Math.Max(1e-9, r.StatusRowsPerIteration * r.Size)).ToList());

            result.Metrics[$"limit{limit}"] = new
            {
                perIterationRatioLargestVsSmallest = ratio,
                statusRowsPerIterationRatio = rowsRatio,
                wallTimeScalingExponent = fit,
                statusRowsScalingExponent = rowsFit,
            };

            result.Line();
            result.Line(Inv($"- **Per-iteration cost ratio, {largest.Size} vs {smallest.Size} items: {ratio:0.00}×** (pass ≤ {options.FlatRatio:0.00}×)."));
            result.Line(Inv($"- Wall-time scaling exponent k (wall ∝ items^k, OLS on log–log over {fit.N} runs): **k = {fit.Slope:0.000} ± {fit.SlopeCi95:0.000}** (95 % CI), R² = {fit.RSquared:0.000}. k ≈ 1 is linear (flat per-iteration cost); k ≈ 2 is O(n²)."));
            result.Line(Inv($"- Status rows read, total per run, scale as items^{rowsFit.Slope:0.00}; per-iteration ratio {largest.Size} vs {smallest.Size}: {rowsRatio:0.0}× (1.0× = O(1) reads per step)."));

            result.Check(
                Inv($"L={limit}: per-iteration cost flat ({largest.Size} vs {smallest.Size} ≤ {options.FlatRatio:0.0}×)"),
                ratio <= options.FlatRatio,
                Inv($"ratio={ratio:0.00}×, exponent k={fit.Slope:0.000}±{fit.SlopeCi95:0.000}"));

            if (rowsRatio > 2)
            {
                result.Observations.Add(Inv($"L={limit}: every step completion reads the whole status map — rows read per iteration grow {rowsRatio:0.0}× from {smallest.Size} to {largest.Size} items (total rows ∝ items^{rowsFit.Slope:0.00}). This is the per-run incremental status cache item (#189 P0-1): on a SQL backend each of those rows crosses the wire."));
            }
        }

        var stuck = all.Where(s => s.Status != "Succeeded").ToList();
        var dupes = all.Sum(s => s.DuplicateExecutions);
        var missing = all.Where(s => s.Executions != s.ExpectedExecutions).ToList();
        result.Check("every run Succeeded", stuck.Count == 0, Inv($"{stuck.Count} run(s) not Succeeded: {string.Join(", ", stuck.Select(s => $"L{s.Limit}/n{s.Size}={s.Status}"))}"));
        result.Check("each step executed exactly once", dupes == 0 && missing.Count == 0, Inv($"duplicate executions={dupes}, runs with wrong execution count={missing.Count}"));
        result.Check("no Error-level log entries", all.Sum(s => s.ErrorLogs) == 0, Inv($"{all.Sum(s => s.ErrorLogs)} error(s)"));
        foreach (var group in all.SelectMany(s => s.LogGroups).GroupBy(g => g[..g.IndexOf('×', StringComparison.Ordinal)], StringComparer.Ordinal))
        {
            result.Observations.Add(Inv($"log ({group.Count()} run(s)): {group.First()}"));
        }

        result.Line();
        result.Line("### How to read this");
        result.Line();
        result.Line(Inv($"PASS = the median per-iteration cost at the largest size is at most {options.FlatRatio:0.0}× the median at the smallest size. The exponent and its 95 % CI are reported alongside so a borderline ratio can be judged: if the CI excludes 1.0 the growth is real, not noise. `late/early iteration gap` compares the mean time between consecutive iteration starts in the last quarter of a run with the first quarter of the same run — a within-run view of the same trend that needs no second run to compare against."));
    }

    private static async Task<Sample> MeasureAsync(HarnessOptions options, int limit, int size, CancellationToken ct)
    {
        var flow = StressFlows.ForEach(limit, options.BodySteps);
        var instruments = new Instruments();
        await using var host = await HarnessHost.StartAsync(options, new HostProfile([flow], ConnectionString: await Databases.CreateFreshAsync(options, $"foreach_l{limit}_n{size}", ct).ConfigureAwait(false)), instruments, ct).ConfigureAwait(false);

        UnobservedFaults.Flush();
        var sampler = ProcessSampler.Start();
        var start = Stopwatch.GetTimestamp();
        var runId = await host.TriggerAsync(flow, new { items = Enumerable.Range(0, size).ToArray() }).ConfigureAwait(false);
        string status;
        try
        {
            status = await host.Instruments.Runs.Watch(runId).Completion.WaitAsync(options.SettleTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            status = "STUCK: " + await DescribeStuckRunAsync(host.Services, runId).ConfigureAwait(false);
        }

        var wallMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var delta = sampler.Stop();

        // Iteration start times from the ledger (first body step of each iteration), in start order.
        var starts = new List<long>(size);
        for (var i = 0; i < size; i++)
        {
            if (instruments.Ledger.FirstTimestamp(runId, $"loop.{i}.c0") is { } ts)
            {
                starts.Add(ts);
            }
        }

        starts.Sort();
        var gaps = new List<double>(Math.Max(0, starts.Count - 1));
        for (var i = 1; i < starts.Count; i++)
        {
            gaps.Add((starts[i] - starts[i - 1]) * 1_000_000d / Stopwatch.Frequency);
        }

        var quarter = Math.Max(1, gaps.Count / 4);
        var early = gaps.Count >= 4 ? gaps.Take(quarter).Average() : double.NaN;
        var late = gaps.Count >= 4 ? gaps.Skip(gaps.Count - quarter).Average() : double.NaN;

        var ops = instruments.Store.Snapshot();
        var statusOp = ops.FirstOrDefault(o => o.Op == CountingFlowRunRuntimeStore.GetStepStatusesOp);
        var expected = 2L + ((long)size * options.BodySteps);

        return new Sample(
            limit, size, status, wallMs, wallMs * 1000 / size,
            late / early,
            ops.Sum(o => o.Calls) / (double)size,
            (statusOp?.Rows ?? 0) / (double)size,
            (statusOp?.Calls ?? 0) / (double)size,
            delta.AllocatedBytes / (double)size,
            delta.CpuSeconds * 1e6 / size,
            instruments.Ledger.TotalExecutions, expected,
            instruments.Ledger.Duplicates().Count,
            instruments.Logs.Errors,
            instruments.Logs.Groups().Select(g => $"{g.Level} {g.Category} {g.ExceptionType} ×{g.Count}: {g.FirstMessage}").ToList());
    }

    private static double Median(IEnumerable<double> values)
    {
        var a = values.Where(v => !double.IsNaN(v)).ToArray();
        return a.Length == 0 ? double.NaN : Distribution.Percentile(a.Order().ToArray(), 0.5);
    }

    /// <summary>One measured loop run.</summary>
    /// <param name="Limit">ConcurrencyLimit.</param>
    /// <param name="Size">Items.</param>
    /// <param name="Status">Terminal status (or STUCK with details).</param>
    /// <param name="WallMs">Trigger → run.completed.</param>
    /// <param name="PerIterationMicros">Wall ÷ items, in µs.</param>
    /// <param name="LateEarlyGapRatio">Mean gap between iteration starts, last quarter ÷ first quarter.</param>
    /// <param name="StoreCallsPerIteration">All store calls ÷ items.</param>
    /// <param name="StatusRowsPerIteration">Rows returned by GetStepStatusesAsync ÷ items.</param>
    /// <param name="StatusReadsPerIteration">GetStepStatusesAsync calls ÷ items.</param>
    /// <param name="AllocatedBytesPerIteration">Process allocations ÷ items.</param>
    /// <param name="CpuMicrosPerIteration">Process CPU ÷ items.</param>
    /// <param name="Executions">Handler executions recorded in the ledger.</param>
    /// <param name="ExpectedExecutions">2 + items × body steps.</param>
    /// <param name="DuplicateExecutions">Ledger keys executed more than once.</param>
    /// <param name="ErrorLogs">Error-level log entries.</param>
    /// <param name="LogGroups">Warning+ log groups of this run's host.</param>
    internal sealed record Sample(
        int Limit, int Size, string Status, double WallMs, double PerIterationMicros, double LateEarlyGapRatio,
        double StoreCallsPerIteration, double StatusRowsPerIteration, double StatusReadsPerIteration,
        double AllocatedBytesPerIteration, double CpuMicrosPerIteration,
        long Executions, long ExpectedExecutions, int DuplicateExecutions, long ErrorLogs, List<string> LogGroups);
}
