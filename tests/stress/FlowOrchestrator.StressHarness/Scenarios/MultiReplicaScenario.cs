using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.StressHarness.Cli;
using FlowOrchestrator.StressHarness.Flows;
using FlowOrchestrator.StressHarness.Hosting;
using FlowOrchestrator.StressHarness.Instrumentation;
using FlowOrchestrator.StressHarness.Replicas;
using FlowOrchestrator.StressHarness.Reporting;
using static FlowOrchestrator.StressHarness.Scenarios.ScenarioSupport;

namespace FlowOrchestrator.StressHarness.Scenarios;

/// <summary>
/// N worker processes (Hangfire on SQL Server) run <c>--scenario-runs</c> runs of a flow that mixes
/// parallel branches, a ForEach whose body polls (Pending twice), a WaitForSignal released through
/// a random replica's HTTP endpoint, and a step that fails once and is retried through the dashboard
/// API — plus a once-a-minute cron flow. Invariants come from the shared durable ledger.
/// </summary>
internal sealed class MultiReplicaScenario : IScenario
{
    private static readonly string[] SingleShotKeys = ["start", "a", "b", "end"];

    /// <inheritdoc/>
    public string Name => "multi-replica-correctness";

    /// <inheritdoc/>
    public async Task RunAsync(HarnessOptions options, ScenarioResult result, CancellationToken ct)
    {
        if (options.Backend == Backend.InMemory || options.Runtime == RuntimeKind.InMemory)
        {
            result.Skipped = "Needs a shared backend (sqlserver / postgresql) and a shared runtime (hangfire / servicebus); the InMemory runtime is per process.";
            return;
        }

        var replicas = options.Replicas == 1 ? 3 : options.Replicas;
        var runs = options.ScenarioRuns ?? 1000;
        var poll = options.HangfireSchedulePolling ?? TimeSpan.FromSeconds(1);
        var effective = options.With(hangfireSchedulePolling: poll);
        var flow = WorkerFlows.Mixed();
        var cron = WorkerFlows.Cron();
        var minimumWindow = TimeSpan.FromMinutes(4);

        result.Parameters["replicas"] = replicas;
        result.Parameters["runs"] = runs;
        result.Parameters["flow"] = "start → (a ∥ b) → ForEach(3 items, limit 2){ c0 → poll(Pending ×2) } → wait(signal) → f(fails once when flaky, retried via API) → end; plus cron '* * * * *'";
        result.Parameters["flakyFraction"] = 0.2;
        result.Parameters["hangfireSchedulePollingInterval"] = $"{poll.TotalMilliseconds:0} ms (Hangfire default 15 s)";
        result.Parameters["httpConcurrency"] = options.Concurrency;

        var cs = await Databases.CreateFreshAsync(options, "multi", ct).ConfigureAwait(false) ?? throw new InvalidOperationException("no database");
        await DurableLedger.EnsureCreatedAsync(options.Backend, cs).ConfigureAwait(false);
        var (runStore, _) = StoreFactory.Create(options.Backend, cs);

        var clock = Stopwatch.StartNew();
        await using var set = await ReplicaSet.StartAsync(effective, "mixed", cs, replicas).ConfigureAwait(false);
        var windowStartUtc = await DurableLedger.ServerUtcNowAsync(options.Backend, cs).ConfigureAwait(false);
        Console.WriteLine(Inv($"    multi: {replicas} replicas ready at {clock.Elapsed.TotalSeconds:0.0} s"));

        var flaky = new ConcurrentDictionary<Guid, bool>();
        var outcomes = new ConcurrentBag<RunOutcome>();
        var e2e = new LatencyRecorder();
        var done = 0;
        await Parallel.ForEachAsync(
            Enumerable.Range(0, runs),
            new ParallelOptions { MaxDegreeOfParallelism = options.Concurrency, CancellationToken = ct },
            async (i, token) =>
            {
                var outcome = await DriveAsync(set, runStore, flow, i, options.SettleTimeout, flaky, e2e, token).ConfigureAwait(false);
                outcomes.Add(outcome);
                if (Interlocked.Increment(ref done) % 100 == 0)
                {
                    Console.WriteLine(Inv($"    multi: {done}/{runs} runs settled at {clock.Elapsed.TotalSeconds:0.0} s"));
                }
            }).ConfigureAwait(false);
        var driveSeconds = clock.Elapsed.TotalSeconds;

        // Cron needs whole minute ticks inside the observation window.
        var elapsedWindow = (await DurableLedger.ServerUtcNowAsync(options.Backend, cs).ConfigureAwait(false)) - windowStartUtc;
        if (elapsedWindow < minimumWindow)
        {
            Console.WriteLine(Inv($"    multi: holding replicas {(minimumWindow - elapsedWindow).TotalSeconds:0} s more for cron ticks"));
            await Task.Delay(minimumWindow - elapsedWindow, ct).ConfigureAwait(false);
        }

        var windowEndUtc = await DurableLedger.ServerUtcNowAsync(options.Backend, cs).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);

        // ── Ledger invariants ──
        var ledger = await DurableLedger.ReadAllAsync(options.Backend, cs).ConfigureAwait(false);
        var starts = ledger.Where(r => r.Phase == "start").GroupBy(r => (r.RunId, r.StepKey)).ToDictionary(g => g.Key, g => g.Count());
        var runIds = outcomes.Where(o => o.RunId is not null).Select(o => o.RunId!.Value).ToList();

        var wrongSingle = new List<string>();
        var wrongPoll = new List<string>();
        var wrongFlaky = new List<string>();
        foreach (var runId in runIds)
        {
            foreach (var key in SingleShotKeys.Concat(Enumerable.Range(0, WorkerFlows.MixedLoopItems).Select(i => $"loop.{i}.c0")))
            {
                var n = starts.GetValueOrDefault((runId, key));
                if (n != 1)
                {
                    wrongSingle.Add(Inv($"{runId}/{key}×{n}"));
                }
            }

            for (var i = 0; i < WorkerFlows.MixedLoopItems; i++)
            {
                var n = starts.GetValueOrDefault((runId, $"loop.{i}.poll"));
                if (n != PollTwiceStepHandler.PendingPolls + 1)
                {
                    wrongPoll.Add(Inv($"{runId}/loop.{i}.poll×{n}"));
                }
            }

            var expectedF = flaky.GetValueOrDefault(runId) ? 2 : 1;
            var nf = starts.GetValueOrDefault((runId, "f"));
            if (nf != expectedF)
            {
                wrongFlaky.Add(Inv($"{runId}/f×{nf} (expected {expectedF})"));
            }
        }

        // No step started again after an end row that said Succeeded.
        var reexecutedAfterSuccess = new List<string>();
        foreach (var g in ledger.GroupBy(r => (r.RunId, r.StepKey)))
        {
            var success = g.FirstOrDefault(r => r.Phase == "end" && r.Outcome == "Succeeded");
            if (success is not null && g.Any(r => r.Phase == "start" && r.Id > success.Id))
            {
                reexecutedAfterSuccess.Add(Inv($"{g.Key.RunId}/{g.Key.StepKey}"));
            }
        }

        // Cron: exactly one run per whole minute strictly inside the window.
        var (cronRuns, _) = await runStore.GetRunsPageAsync(cron.Id, null, 0, 10_000, null).ConfigureAwait(false);
        var firstTick = new DateTime(windowStartUtc.Ticks - (windowStartUtc.Ticks % TimeSpan.TicksPerMinute), DateTimeKind.Utc).AddMinutes(2);
        var lastTick = new DateTime(windowEndUtc.Ticks - (windowEndUtc.Ticks % TimeSpan.TicksPerMinute), DateTimeKind.Utc).AddMinutes(-1);
        var perMinute = cronRuns.GroupBy(r => new DateTime(r.StartedAt.UtcTicks - (r.StartedAt.UtcTicks % TimeSpan.TicksPerMinute), DateTimeKind.Utc))
            .ToDictionary(g => g.Key, g => g.Count());
        var cronViolations = new List<string>();
        var ticksChecked = 0;
        for (var t = firstTick; t <= lastTick; t = t.AddMinutes(1))
        {
            ticksChecked++;
            var n = perMinute.GetValueOrDefault(t);
            if (n != 1)
            {
                cronViolations.Add(Inv($"{t:HH:mm} ×{n}"));
            }
        }

        var statusCounts = outcomes.GroupBy(o => o.FinalStatus).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var stepsByReplica = ledger.Where(r => r.Phase == "start").GroupBy(r => r.Replica).OrderBy(g => g.Key).ToDictionary(g => g.Key, g => g.Count());
        var totalStarts = ledger.Count(r => r.Phase == "start");
        var latency = e2e.Summarize("s");

        result.Metrics["runStatuses"] = statusCounts;
        result.Metrics["driveSeconds"] = driveSeconds;
        result.Metrics["runsPerSecond"] = runs / driveSeconds;
        result.Metrics["handlerExecutionsPerSecond"] = totalStarts / driveSeconds;
        result.Metrics["handlerExecutionsByReplica"] = stepsByReplica;
        result.Metrics["runLatencySeconds"] = latency;
        result.Metrics["signalAttempts"] = outcomes.Sum(o => o.SignalAttempts);
        result.Metrics["retriesIssued"] = outcomes.Count(o => o.Retried);
        result.Metrics["cronTicksChecked"] = ticksChecked;
        result.Metrics["cronPerMinute"] = perMinute.OrderBy(kv => kv.Key).ToDictionary(kv => kv.Key.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), kv => kv.Value);

        result.Line("## Multi-replica correctness");
        result.Line();
        result.Line(Inv($"{runs} runs driven with {options.Concurrency} concurrent drivers across {replicas} replicas in {driveSeconds:0.0} s ({runs / driveSeconds:0.0} runs/s, {totalStarts / driveSeconds:0.0} handler executions/s in total, {totalStarts / driveSeconds / replicas:0.0} per replica)."));
        result.Line(Inv($"Run latency trigger → terminal, including signal and retry round trips (p50 / p95 / p99 / max): {latency.Brief()}."));
        result.Line();
        result.Line("Final run statuses: " + string.Join(", ", statusCounts.Select(kv => Inv($"{kv.Key}={kv.Value}"))));
        result.Line("Handler executions by replica: " + string.Join(", ", stepsByReplica.Select(kv => Inv($"r{kv.Key}={kv.Value}"))));
        result.Line(Inv($"Cron: {ticksChecked} whole-minute ticks checked; per minute: {string.Join(", ", perMinute.OrderBy(kv => kv.Key).Select(kv => Inv($"{kv.Key:HH:mm}={kv.Value}")))}"));
        await set.ReportWorkersAsync(result, failureExpected: $"Step f failed: {FlakyStepHandler.Reason}").ConfigureAwait(false);

        result.Check("every run terminal and Succeeded", statusCounts.Keys.All(k => k == "Succeeded") && runIds.Count == runs,
            string.Join(", ", statusCounts.Select(kv => Inv($"{kv.Key}={kv.Value}"))) + Inv($"; triggered={runIds.Count}/{runs}"));
        result.Check("single-shot steps executed exactly once", wrongSingle.Count == 0, Inv($"{wrongSingle.Count}: {string.Join(", ", wrongSingle.Take(5))}"));
        result.Check("poll steps executed exactly 3× (2 Pending + 1)", wrongPoll.Count == 0, Inv($"{wrongPoll.Count}: {string.Join(", ", wrongPoll.Take(5))}"));
        result.Check("flaky step: once, or twice when retried", wrongFlaky.Count == 0, Inv($"{wrongFlaky.Count}: {string.Join(", ", wrongFlaky.Take(5))}"));
        result.Check("no step re-executed after it succeeded", reexecutedAfterSuccess.Count == 0, Inv($"{reexecutedAfterSuccess.Count}: {string.Join(", ", reexecutedAfterSuccess.Take(5))}"));
        result.Check("cron fired exactly once per tick", cronViolations.Count == 0 && ticksChecked > 0, Inv($"{ticksChecked} ticks; violations: {string.Join(", ", cronViolations)}"));
    }

    private static async Task<RunOutcome> DriveAsync(
        ReplicaSet set, IFlowRunStore runStore, StressFlow flow, int i, TimeSpan settle,
        ConcurrentDictionary<Guid, bool> flakyRuns, LatencyRecorder e2e, CancellationToken ct)
    {
        var isFlaky = i % 5 == 0;
        var start = Stopwatch.GetTimestamp();
        var runId = await set.TriggerAsync(flow, $"multi-{i}", new Dictionary<string, object?>
        {
            ["items"] = Enumerable.Range(0, WorkerFlows.MixedLoopItems).ToArray(),
            ["flaky"] = isFlaky,
        }).ConfigureAwait(false);
        if (runId is not { } id)
        {
            return new RunOutcome(null, "trigger-failed", 0, false);
        }

        flakyRuns[id] = isFlaky;
        var deadline = Stopwatch.GetTimestamp() + (long)(settle.TotalSeconds * Stopwatch.Frequency);

        // Load driver, not an assertion: keep offering the signal until a replica says delivered (200)
        // or already delivered (409). 404 = the waiter is not registered yet.
        var signalAttempts = 0;
        while (Stopwatch.GetTimestamp() < deadline)
        {
            signalAttempts++;
            var (status, _) = await set.PostAsync($"flows/api/runs/{id}/signals/{StressFlows.SignalName}", "{\"ok\":true}").ConfigureAwait(false);
            if (status is HttpStatusCode.OK or HttpStatusCode.Conflict)
            {
                break;
            }

            if (status == HttpStatusCode.BadRequest && await TerminalAsync(runStore, id).ConfigureAwait(false) is not null)
            {
                break;
            }

            await Task.Delay(300, ct).ConfigureAwait(false);
        }

        var retried = false;
        string? final;
        while (true)
        {
            final = await WaitTerminalAsync(runStore, id, deadline, ct).ConfigureAwait(false);
            if (final == "Failed" && isFlaky && !retried)
            {
                retried = true;
                await set.PostAsync($"flows/api/runs/{id}/steps/f/retry", "{}").ConfigureAwait(false);
                await Task.Delay(500, ct).ConfigureAwait(false);
                continue;
            }

            break;
        }

        e2e.Add(Stopwatch.GetElapsedTime(start).TotalSeconds);
        return new RunOutcome(id, final ?? "Running (stuck)", signalAttempts, retried);
    }

    private static async Task<string?> WaitTerminalAsync(IFlowRunStore runStore, Guid id, long deadline, CancellationToken ct)
    {
        while (Stopwatch.GetTimestamp() < deadline)
        {
            if (await TerminalAsync(runStore, id).ConfigureAwait(false) is { } s)
            {
                return s;
            }

            await Task.Delay(500, ct).ConfigureAwait(false);
        }

        return null;
    }

    private static async Task<string?> TerminalAsync(IFlowRunStore runStore, Guid id)
    {
        var run = await runStore.GetRunAsync(id).ConfigureAwait(false);
        return run is null || run.Status == "Running" ? null : run.Status;
    }

    private sealed record RunOutcome(Guid? RunId, string FinalStatus, int SignalAttempts, bool Retried);
}
