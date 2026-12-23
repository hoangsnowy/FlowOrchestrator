using System.Collections.Concurrent;
using System.Diagnostics;
using FlowOrchestrator.StressHarness.Cli;
using FlowOrchestrator.StressHarness.Flows;
using FlowOrchestrator.StressHarness.Hosting;
using FlowOrchestrator.StressHarness.Instrumentation;
using FlowOrchestrator.StressHarness.Reporting;
using static FlowOrchestrator.StressHarness.Scenarios.ScenarioSupport;

namespace FlowOrchestrator.StressHarness.Scenarios;

/// <summary>
/// Closed-loop throughput: <c>--concurrency</c> runs of a <c>--steps</c>-step linear no-op flow kept
/// in flight; each finished run is immediately replaced. Reports runs/s and steps/s per replica,
/// engine overhead per step with the handler excluded, store round trips per step, CPU and
/// allocations per step.
/// </summary>
internal sealed class ThroughputScenario : IScenario
{
    /// <inheritdoc/>
    public string Name => "throughput";

    /// <inheritdoc/>
    public async Task RunAsync(HarnessOptions options, ScenarioResult result, CancellationToken ct)
    {
        var flow = StressFlows.Linear(options.LinearSteps);
        var instruments = new Instruments();
        result.Parameters["flow"] = $"{flow.Name}: {options.LinearSteps} NoOp steps, linear";
        result.Parameters["concurrency (runs in flight)"] = options.Concurrency;
        result.Parameters["mode"] = options.Duration is { } d ? $"closed loop for {d.TotalSeconds:0} s" : $"{options.Runs} runs";
        result.Parameters["warmupRuns"] = options.WarmupRuns;
        result.Parameters["storeDecorators"] = !options.Bare;

        await using var host = await HarnessHost.StartAsync(options, new HostProfile([flow], DecorateStores: !options.Bare, ConnectionString: await Databases.CreateFreshAsync(options, "throughput", ct).ConfigureAwait(false)), instruments, ct).ConfigureAwait(false);

        if (options.WarmupRuns > 0)
        {
            await ClosedLoopAsync(host, flow, options.WarmupRuns, null, options.Concurrency, options.SettleTimeout, null, ct).ConfigureAwait(false);
        }

        instruments.Reset();
        UnobservedFaults.Flush();

        var latency = new LatencyRecorder();
        var sampler = ProcessSampler.Start();
        var loop = await ClosedLoopAsync(host, flow, options.Duration is null ? options.Runs : null, options.Duration, options.Concurrency, options.SettleTimeout, latency, ct).ConfigureAwait(false);
        var delta = sampler.Stop();

        var steps = instruments.Ledger.TotalExecutions;
        var runs = loop.Completed;
        var perReplicaDivisor = Math.Max(1, options.Replicas);
        var overhead = instruments.Engine.Overhead(NoOpStepHandler.TypeName);
        var runLatency = latency.Summarize("ms");
        var store = options.Bare ? [] : PerUnit(instruments.Store.Snapshot(), Math.Max(1, steps));

        result.Metrics["runsCompleted"] = runs;
        result.Metrics["stepsExecuted"] = steps;
        result.Metrics["wallSeconds"] = delta.WallSeconds;
        result.Metrics["runsPerSecond"] = runs / delta.WallSeconds;
        result.Metrics["stepsPerSecond"] = steps / delta.WallSeconds;
        result.Metrics["runsPerSecondPerReplica"] = runs / delta.WallSeconds / perReplicaDivisor;
        result.Metrics["stepsPerSecondPerReplica"] = steps / delta.WallSeconds / perReplicaDivisor;
        result.Metrics["engineOverheadPerStepMicros"] = overhead;
        result.Metrics["engineOverheadByStepType"] = instruments.Engine.OverheadByType();
        result.Metrics["runStepWithoutHandlerByStepType"] = instruments.Engine.NoHandlerByType();
        result.Metrics["runLatencyMs"] = runLatency;
        result.Metrics["cpuMicrosPerStep"] = delta.CpuSeconds * 1e6 / Math.Max(1, steps);
        result.Metrics["allocatedBytesPerStep"] = (double)delta.AllocatedBytes / Math.Max(1, steps);
        result.Metrics["gc"] = new { delta.Gen0, delta.Gen1, delta.Gen2 };
        result.Metrics["storePerStep"] = store;
        result.Metrics["storeCallsPerStep"] = store.Sum(s => s.CallsPerUnit);

        result.Line("## Throughput");
        result.Line();
        result.Line("| Metric | Value |");
        result.Line("|---|---:|");
        result.Line(Inv($"| Runs completed | {runs:N0} in {delta.WallSeconds:0.00} s |"));
        result.Line(Inv($"| **Runs / s / replica** | **{runs / delta.WallSeconds / perReplicaDivisor:N1}** |"));
        result.Line(Inv($"| **Steps / s / replica** | **{steps / delta.WallSeconds / perReplicaDivisor:N0}** |"));
        result.Line(Inv($"| Engine overhead per step, handler excluded (p50 / p95 / p99 / max) | {overhead.Brief()} |"));
        result.Line(Inv($"| Run latency trigger → run.completed (p50 / p95 / p99 / max) | {runLatency.Brief()} |"));
        result.Line(Inv($"| CPU per step (process-wide) | {delta.CpuSeconds * 1e6 / Math.Max(1, steps):N1} µs |"));
        result.Line(Inv($"| Allocated per step (process-wide) | {(double)delta.AllocatedBytes / Math.Max(1, steps):N0} B |"));
        result.Line(Inv($"| GC gen0 / gen1 / gen2 | {delta.Gen0} / {delta.Gen1} / {delta.Gen2} |"));
        if (!options.Bare)
        {
            result.Line(Inv($"| Store round trips per step | {store.Sum(s => s.CallsPerUnit):0.##} |"));
        }

        result.Line();
        result.Line("Engine overhead = wall time of `IFlowOrchestrator.RunStepAsync` minus the time spent inside the NoOp handler. It includes claim, termination check, step-start/complete writes, output save, DAG continuation and dispatch of the successor — i.e. everything FlowOrchestrator adds around user code. It excludes queueing time in the runtime (channel / Hangfire queue), which shows up in run latency instead.");

        if (!options.Bare)
        {
            result.Line();
            result.Line("### Store round trips per executed step");
            result.Line();
            StoreTable(result, store, "step");
        }

        var noHandler = instruments.Engine.NoHandlerByType();
        if (noHandler.Count > 0)
        {
            result.Line();
            result.Line("### RunStepAsync calls in which no handler ran (claim lost / skipped / built-in)");
            result.Line();
            foreach (var (type, dist) in noHandler)
            {
                result.Line(Inv($"- `{type}`: {dist.Count} call(s), {dist.Brief()}"));
            }
        }

        LogSection(result, instruments);

        var expectedSteps = (long)runs * options.LinearSteps;
        result.Check("every run terminal", loop.Stuck.IsEmpty, Inv($"{loop.Stuck.Count} run(s) not completed within {options.SettleTimeout.TotalSeconds:0} s"));
        result.Check("every run Succeeded", loop.Statuses.Keys.All(s => s == "Succeeded"), string.Join(", ", loop.Statuses.Select(kv => $"{kv.Key}={kv.Value}")));
        result.Check("each step executed exactly once", steps == expectedSteps && instruments.Ledger.Duplicates().Count == 0,
            Inv($"executions={steps}, expected={expectedSteps}, duplicated keys={instruments.Ledger.Duplicates().Count}"));
        result.Check("run.completed published once per run", instruments.Runs.DuplicateCompletions().Count == 0,
            Inv($"{instruments.Runs.DuplicateCompletions().Count} run(s) completed more than once"));
        result.Check("no Error-level log entries", instruments.Logs.Errors == 0, Inv($"{instruments.Logs.Errors} error(s)"));

        foreach (var id in loop.Stuck.Take(5))
        {
            result.Observations.Add("stuck: " + await DescribeStuckRunAsync(host.Services, id).ConfigureAwait(false));
        }
    }

    /// <summary>Keeps <paramref name="concurrency"/> runs in flight until the budget or deadline is reached.</summary>
    /// <param name="host">Host to trigger on.</param>
    /// <param name="flow">Flow to trigger.</param>
    /// <param name="runBudget">Total runs, or <see langword="null"/> to run until <paramref name="duration"/>.</param>
    /// <param name="duration">Deadline, or <see langword="null"/> to run <paramref name="runBudget"/> runs.</param>
    /// <param name="concurrency">Runs in flight.</param>
    /// <param name="settle">Per-run completion budget.</param>
    /// <param name="latency">Receives trigger → completed latency per run.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Completed count, terminal statuses, stuck runs.</returns>
    internal static async Task<LoopOutcome> ClosedLoopAsync(
        HarnessHost host, StressFlow flow, int? runBudget, TimeSpan? duration, int concurrency, TimeSpan settle, LatencyRecorder? latency, CancellationToken ct)
    {
        long remaining = runBudget ?? long.MaxValue;
        var deadline = duration is { } d ? Stopwatch.GetTimestamp() + (long)(d.TotalSeconds * Stopwatch.Frequency) : long.MaxValue;
        var outcome = new LoopOutcome();

        var workers = new Task[concurrency];
        for (var w = 0; w < concurrency; w++)
        {
            workers[w] = Task.Run(
                async () =>
                {
                    while (!ct.IsCancellationRequested && Interlocked.Decrement(ref remaining) >= 0 && Stopwatch.GetTimestamp() < deadline)
                    {
                        var start = Stopwatch.GetTimestamp();
                        var runId = await host.TriggerAsync(flow, null).ConfigureAwait(false);
                        try
                        {
                            var status = await host.Instruments.Runs.Watch(runId).Completion.WaitAsync(settle, ct).ConfigureAwait(false);
                            latency?.AddElapsedMs(start);
                            outcome.Statuses.AddOrUpdate(status, 1, static (_, n) => n + 1);
                            Interlocked.Increment(ref outcome.CompletedField);
                        }
                        catch (TimeoutException)
                        {
                            outcome.Stuck.Add(runId);
                        }
                    }
                },
                ct);
        }

        await Task.WhenAll(workers).ConfigureAwait(false);
        return outcome;
    }

    /// <summary>Result of <see cref="ClosedLoopAsync"/>.</summary>
    internal sealed class LoopOutcome
    {
        /// <summary>Backing field for <see cref="Completed"/>.</summary>
        internal long CompletedField;

        /// <summary>Runs that reached a terminal status.</summary>
        public long Completed => Interlocked.Read(ref CompletedField);

        /// <summary>Terminal status → count.</summary>
        public ConcurrentDictionary<string, long> Statuses { get; } = new(StringComparer.Ordinal);

        /// <summary>Runs that did not complete within the settle budget.</summary>
        public ConcurrentBag<Guid> Stuck { get; } = [];
    }
}
