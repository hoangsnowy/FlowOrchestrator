using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using FlowOrchestrator.StressHarness.Analysis;
using FlowOrchestrator.StressHarness.Cli;
using FlowOrchestrator.StressHarness.Flows;
using FlowOrchestrator.StressHarness.Hosting;
using FlowOrchestrator.StressHarness.Instrumentation;
using FlowOrchestrator.StressHarness.Reporting;
using static FlowOrchestrator.StressHarness.Scenarios.ScenarioSupport;

namespace FlowOrchestrator.StressHarness.Scenarios;

/// <summary>
/// K runs parked in <c>WaitForSignal</c>, then (1 + duplicates) × K concurrent signals through the
/// real HTTP endpoint in random order, then one late signal per run after it resumed. Invariants:
/// every run resumes exactly once, exactly one request per run is told "delivered", no run is left
/// parked, and no step after the wait runs twice.
/// </summary>
internal sealed class SignalFloodScenario : IScenario
{
    /// <inheritdoc/>
    public string Name => "signal-flood";

    /// <inheritdoc/>
    public async Task RunAsync(HarnessOptions options, ScenarioResult result, CancellationToken ct)
    {
        result.Parameters["parkedRuns (K)"] = options.ParkedRuns;
        result.Parameters["duplicatesPerRun"] = options.Duplicates;
        result.Parameters["httpConcurrency"] = options.Concurrency;
        result.Parameters["flow"] = "start → wait(WaitForSignal \"go\") → finish";

        // Warm-up level, discarded: JIT, Kestrel and connection-pool first-use costs would otherwise
        // land on the smallest K and distort the cost-vs-K trend.
        await RunLevelAsync(options, Math.Min(50, options.ParkedRuns.Min()), ct).ConfigureAwait(false);

        var levels = new List<Level>();
        foreach (var k in options.ParkedRuns.Order())
        {
            ct.ThrowIfCancellationRequested();
            var level = await RunLevelAsync(options, k, ct).ConfigureAwait(false);
            levels.Add(level);
            Console.WriteLine(Inv($"  signal-flood K={k}: resume p50={level.ResumeLatency.P50:0.0} ms p99={level.ResumeLatency.P99:0.0} ms, deliver {level.DeliverMeanMicros:0.0} µs/call, stuck={level.Stuck.Count}"));
        }

        result.Metrics["levels"] = levels;

        result.Line("## Signal flood");
        result.Line();
        result.Line("Resume latency = time from sending the request that was answered `delivered` to the first instruction of the step after the wait (`finish`) — what a caller waiting on the flow experiences, including HTTP, the dispatcher and the runtime queue.");
        result.Line();
        result.Line("| K parked | signals sent | signals/s | HTTP p50 / p95 / p99 / max | resume p50 / p95 / p99 / max | `DeliverSignalAsync` µs/call | delivered | 409 | 400 | other | stuck |");
        result.Line("|---:|---:|---:|---|---|---:|---:|---:|---:|---:|---:|");
        foreach (var l in levels)
        {
            l.Codes.TryGetValue(200, out var c200);
            l.Codes.TryGetValue(409, out var c409);
            l.Codes.TryGetValue(400, out var c400);
            var other = l.Codes.Where(kv => kv.Key is not (200 or 409 or 400)).Sum(kv => kv.Value) + l.ClientErrors;
            result.Line(Inv($"| {l.K} | {l.SignalsSent} | {l.SignalsPerSecond:N0} | {l.Http.Brief()} | {l.ResumeLatency.Brief()} | {l.DeliverMeanMicros:0.0} | {c200} | {c409} | {c400} | {other} | {l.Stuck.Count} |"));
        }

        if (levels.Count >= 2)
        {
            var fit = LinearFit.FitPowerLaw(levels.Select(l => (double)l.K).ToList(), levels.Select(l => Math.Max(1e-3, l.DeliverMeanMicros)).ToList());
            result.Metrics["deliverCostScalingExponent"] = fit;
            result.Line();
            result.Line(Inv($"`IFlowSignalStore.DeliverSignalAsync` cost per call scales as K^{fit.Slope:0.00} (±{fit.SlopeCi95:0.00}) — 0 means independent of how many other runs are parked, 1 means it scans every waiter in the store."));
            if (fit.Slope > 0.5)
            {
                result.Observations.Add(Inv($"DeliverSignalAsync cost grows with the number of parked waiters across ALL runs (∝ K^{fit.Slope:0.00}): {levels[0].DeliverMeanMicros:0.0} µs at K={levels[0].K} → {levels[^1].DeliverMeanMicros:0.0} µs at K={levels[^1].K}. A per-signal cost that depends on unrelated runs makes a flood O(K²)."));
            }
        }

        var totalStuck = levels.Sum(l => l.Stuck.Count);
        result.Check("every run resumed (none left parked)", totalStuck == 0, Inv($"{totalStuck} run(s) not completed within {options.SettleTimeout.TotalSeconds:0} s"));
        result.Check("exactly one 'delivered' answer per run", levels.All(l => l.RunsWithWrongDeliveredCount == 0),
            string.Join("; ", levels.Select(l => Inv($"K={l.K}: {l.RunsWithWrongDeliveredCount} run(s) with ≠1"))));
        result.Check("every run resumed exactly once (finish executed once)", levels.All(l => l.DuplicateExecutions == 0 && l.MissingFinish == 0),
            string.Join("; ", levels.Select(l => Inv($"K={l.K}: dup={l.DuplicateExecutions} missing={l.MissingFinish}"))));
        result.Check("late signals to resumed steps never 'delivered'", levels.All(l => l.LateDelivered == 0),
            string.Join("; ", levels.Select(l => Inv($"K={l.K}: {l.LateDelivered} of {l.K}"))));
        result.Check("no 5xx / transport errors", levels.All(l => l.ServerErrors == 0 && l.ClientErrors == 0),
            string.Join("; ", levels.Select(l => Inv($"K={l.K}: 5xx={l.ServerErrors} transport={l.ClientErrors}"))));
        result.Check("run.completed published once per run", levels.All(l => l.DuplicateCompletions == 0),
            string.Join("; ", levels.Select(l => Inv($"K={l.K}: {l.DuplicateCompletions}"))));
        result.Check("no Error-level log entries", levels.All(l => l.ErrorLogs == 0), string.Join("; ", levels.Select(l => Inv($"K={l.K}: {l.ErrorLogs}"))));

        foreach (var l in levels)
        {
            foreach (var s in l.Stuck.Take(5))
            {
                result.Observations.Add(Inv($"K={l.K} stuck: {s}"));
            }
        }

        var slowResume = levels.Where(l => l.ResumeLatency.P99 >= 450).ToList();
        if (slowResume.Count > 0)
        {
            result.Observations.Add("Resume p99 ≥ 450 ms at K = " + string.Join(", ", slowResume.Select(l => l.K)) +
                ". FlowSignalDispatcher delays the resume by 500 ms whenever the parked step's claim is still held when the signal lands; a p99 near that value means that path is being hit.");
        }
    }

    private static async Task<Level> RunLevelAsync(HarnessOptions options, int k, CancellationToken ct)
    {
        var flow = StressFlows.Signal();
        var instruments = new Instruments();
        await using var host = await HarnessHost.StartAsync(options, new HostProfile([flow], ConnectionString: await Databases.CreateFreshAsync(options, $"signal_k{k}", ct).ConfigureAwait(false)), instruments, ct).ConfigureAwait(false);
        using var http = HttpClients.Create(host.BaseAddress, options.Concurrency);

        // 1. Park K runs.
        var phaseClock = Stopwatch.StartNew();
        var runIds = new ConcurrentBag<Guid>();
        await Parallel.ForEachAsync(
            Enumerable.Range(0, k),
            new ParallelOptions { MaxDegreeOfParallelism = options.Concurrency, CancellationToken = ct },
            async (_, _) => runIds.Add(await host.TriggerAsync(flow, null).ConfigureAwait(false))).ConfigureAwait(false);

        // Logical events, not polling: K waiters registered AND K WaitForSignal executions returned
        // (the second one covers the engine's Pending bookkeeping after the handler registered).
        Progress(k, "triggered", phaseClock);
        await Phase(instruments.Store.WhenCalls(CountingFlowSignalStore.RegisterWaiterOp, k), "waiting for K waiter registrations",
            () => Inv($"{instruments.Store.Calls(CountingFlowSignalStore.RegisterWaiterOp)} of {k} registered"), options, ct).ConfigureAwait(false);
        await Phase(instruments.Engine.WhenCompleted(Core.Execution.WaitForSignalHandler.StepTypeName, k), "waiting for K parked WaitForSignal executions",
            () => "see engine timer", options, ct).ConfigureAwait(false);
        Progress(k, "parked", phaseClock);
        var deliverBaseline = instruments.Store.Snapshot().FirstOrDefault(o => o.Op == CountingFlowSignalStore.DeliverSignalOp);

        // 2. Flood: (1 + duplicates) signals per run, shuffled, bounded concurrency.
        var rng = new Random(options.Seed ^ k);
        var requests = runIds.SelectMany(id => Enumerable.Repeat(id, 1 + options.Duplicates)).ToArray();
        rng.Shuffle(requests);

        var outcomes = new ConcurrentBag<SignalOutcome>();
        var httpLatency = new LatencyRecorder();
        var floodStart = Stopwatch.GetTimestamp();
        await Parallel.ForEachAsync(
            requests,
            new ParallelOptions { MaxDegreeOfParallelism = options.Concurrency, CancellationToken = ct },
            async (runId, _) => outcomes.Add(await SendSignalAsync(http, runId, httpLatency).ConfigureAwait(false))).ConfigureAwait(false);
        var floodSeconds = Stopwatch.GetElapsedTime(floodStart).TotalSeconds;
        Progress(k, "flood sent", phaseClock);

        // 3. Every run must complete.
        var stuck = await AwaitAllAsync(host, runIds, options.SettleTimeout, ct).ConfigureAwait(false);
        Progress(k, "runs completed", phaseClock);

        // 4. Late wave: one more signal per (now resumed) run.
        var late = new ConcurrentBag<SignalOutcome>();
        await Parallel.ForEachAsync(
            runIds,
            new ParallelOptions { MaxDegreeOfParallelism = options.Concurrency, CancellationToken = ct },
            async (runId, _) => late.Add(await SendSignalAsync(http, runId, null).ConfigureAwait(false))).ConfigureAwait(false);
        await Phase(instruments.Http.WhenIdle(), "waiting for the server to go idle after the late wave",
            () => Inv($"{instruments.Http.InFlight} request(s) in flight"), options, ct).ConfigureAwait(false);
        Progress(k, "late wave done", phaseClock);

        // 5. Derive.
        var resume = new LatencyRecorder();
        var wrongDelivered = 0;
        var missingFinish = 0;
        var byRun = outcomes.GroupBy(o => o.RunId).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var id in runIds)
        {
            var delivered = byRun.TryGetValue(id, out var list) ? list.Where(o => o.Status == HttpStatusCode.OK).ToList() : [];
            if (delivered.Count != 1)
            {
                wrongDelivered++;
            }

            if (instruments.Ledger.FirstTimestamp(id, "finish") is { } finishTs && delivered.Count >= 1)
            {
                resume.Add((finishTs - delivered[0].SendTimestamp) * 1000d / Stopwatch.Frequency);
            }
            else
            {
                missingFinish++;
            }
        }

        var deliverNow = instruments.Store.Snapshot().FirstOrDefault(o => o.Op == CountingFlowSignalStore.DeliverSignalOp);
        var deliverCalls = (deliverNow?.Calls ?? 0) - (deliverBaseline?.Calls ?? 0);
        var deliverMs = (deliverNow?.TotalMs ?? 0) - (deliverBaseline?.TotalMs ?? 0);

        return new Level(
            k,
            requests.Length,
            requests.Length / floodSeconds,
            httpLatency.Summarize("ms"),
            resume.Summarize("ms"),
            deliverCalls == 0 ? 0 : deliverMs * 1000 / deliverCalls,
            outcomes.Where(o => o.Status is not null).GroupBy(o => (int)o.Status!.Value).ToDictionary(g => g.Key, g => g.Count()),
            outcomes.Count(o => o.Status is null),
            outcomes.Count(o => o.Status is { } s && (int)s >= 500),
            wrongDelivered,
            missingFinish,
            instruments.Ledger.Duplicates().Count,
            late.Count(o => o.Status == HttpStatusCode.OK),
            late.Where(o => o.Status is not null).GroupBy(o => (int)o.Status!.Value).ToDictionary(g => g.Key, g => g.Count()),
            stuck,
            instruments.Runs.DuplicateCompletions().Count,
            instruments.Logs.Errors);
    }

    private static void Progress(int k, string phase, Stopwatch clock)
        => Console.WriteLine(Inv($"    K={k}: {phase} at {clock.Elapsed.TotalSeconds:0.0} s"));

    private static async Task Phase(Task wait, string what, Func<string> state, HarnessOptions options, CancellationToken ct)
    {
        try
        {
            await wait.WaitAsync(options.SettleTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException(Inv($"Timed out after {options.SettleTimeout.TotalSeconds:0} s {what} ({state()})."), ex);
        }
    }

    private static async Task<SignalOutcome> SendSignalAsync(HttpClient http, Guid runId, LatencyRecorder? latency)
    {
        var start = Stopwatch.GetTimestamp();
        try
        {
            using var content = new StringContent("{\"approved\":true}", Encoding.UTF8, "application/json");
            using var response = await http.PostAsync($"flows/api/runs/{runId}/signals/{StressFlows.SignalName}", content).ConfigureAwait(false);
            await response.Content.LoadIntoBufferAsync().ConfigureAwait(false);
            latency?.AddElapsedMs(start);
            return new SignalOutcome(runId, start, response.StatusCode);
        }
        catch (HttpRequestException)
        {
            return new SignalOutcome(runId, start, null);
        }
    }

    private sealed record SignalOutcome(Guid RunId, long SendTimestamp, HttpStatusCode? Status);

    /// <summary>Results for one K.</summary>
    /// <param name="K">Parked runs.</param>
    /// <param name="SignalsSent">Flood requests.</param>
    /// <param name="SignalsPerSecond">Flood requests / flood wall time.</param>
    /// <param name="Http">HTTP round trip of flood requests.</param>
    /// <param name="ResumeLatency">Delivered request sent → finish handler entered.</param>
    /// <param name="DeliverMeanMicros">Mean <c>DeliverSignalAsync</c> time during the flood.</param>
    /// <param name="Codes">Flood status codes.</param>
    /// <param name="ClientErrors">Flood requests that failed at the transport level.</param>
    /// <param name="ServerErrors">Flood 5xx responses.</param>
    /// <param name="RunsWithWrongDeliveredCount">Runs with ≠ 1 "delivered" answer.</param>
    /// <param name="MissingFinish">Runs whose finish step never ran (or no delivered answer).</param>
    /// <param name="DuplicateExecutions">Ledger keys executed more than once.</param>
    /// <param name="LateDelivered">Late-wave signals answered "delivered".</param>
    /// <param name="LateCodes">Late-wave status codes.</param>
    /// <param name="Stuck">Descriptions of runs that never completed.</param>
    /// <param name="DuplicateCompletions">Runs with more than one run.completed.</param>
    /// <param name="ErrorLogs">Error-level log entries.</param>
    internal sealed record Level(
        int K, int SignalsSent, double SignalsPerSecond, Distribution Http, Distribution ResumeLatency, double DeliverMeanMicros,
        Dictionary<int, int> Codes, int ClientErrors, int ServerErrors, int RunsWithWrongDeliveredCount, int MissingFinish,
        int DuplicateExecutions, int LateDelivered, Dictionary<int, int> LateCodes, List<string> Stuck, int DuplicateCompletions, long ErrorLogs);
}

/// <summary>HttpClient factory for the scenarios: pooled connections, no client-side timeout (scenarios own cancellation).</summary>
internal static class HttpClients
{
    /// <summary>Creates a client bound to <paramref name="baseAddress"/>.</summary>
    /// <param name="baseAddress">Host root.</param>
    /// <param name="connections">Max connections per server.</param>
    /// <returns>The client.</returns>
    public static HttpClient Create(Uri baseAddress, int connections) => new(new SocketsHttpHandler
    {
        MaxConnectionsPerServer = connections,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(30),
    })
    {
        BaseAddress = baseAddress,
        Timeout = Timeout.InfiniteTimeSpan,
    };
}
