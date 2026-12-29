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
/// "Parked for days" in minutes: <c>WaitForSignal</c> with the safety-net park interval shortened to
/// <c>--park-interval</c> (default 20 s) so a parked step is re-invoked many times, while the
/// coordinator (a) hard-kills and restarts every replica, (b) rolls out a compatible manifest change
/// replica by replica, and (c) signals timeout-bound waits just before and just after their expiry.
/// </summary>
/// <remarks>
/// Groups, <c>K</c> runs each: <b>A</b> no timeout, signalled late (after several park cycles, the
/// crash and the deploy); <b>B</b> 60 s timeout, never signalled; <b>C</b> 60 s timeout, signalled
/// 8 s before expiry; <b>D</b> 60 s timeout, signalled 8 s after expiry.
/// </remarks>
internal sealed class LongWaitScenario : IScenario
{
    private const int TimeoutS = WorkerFlows.LongWaitTimeoutSeconds;

    /// <inheritdoc/>
    public string Name => "long-wait";

    /// <inheritdoc/>
    public async Task RunAsync(HarnessOptions options, ScenarioResult result, CancellationToken ct)
    {
        if (options.Backend == Backend.InMemory)
        {
            result.Skipped = "Needs a database backend: the scenario restarts the process that holds the runs.";
            return;
        }

        var replicas = options.Runtime == RuntimeKind.InMemory ? 1 : Math.Max(2, options.Replicas);
        var k = options.ScenarioRuns ?? 20;
        var park = options.ParkInterval ?? TimeSpan.FromSeconds(20);
        var opts = options.With(parkInterval: park, manifestVersion: 1);
        var indefinite = WorkerFlows.LongWaitIndefinite(1);
        var timed = WorkerFlows.LongWaitTimeout(1);

        result.Parameters["replicas"] = replicas;
        result.Parameters["runsPerGroup"] = k;
        result.Parameters["indefiniteParkInterval"] = $"{park.TotalSeconds:0} s (library default 24 h)";
        result.Parameters["waitTimeoutSeconds (groups B/C/D)"] = TimeoutS;
        result.Parameters["timeline"] = "t+15 s hard-kill all replicas, restart after 3 s; t+35 s rolling deploy to v2 (finish inputs changed, 'post' appended); each C run signalled 8 s before ITS waiter's ExpiresAt, each D run 8 s after; A signalled at t+100 s";
        result.Parameters["hangfireSchedulePolling"] = options.HangfireSchedulePolling is { } p ? $"{p.TotalMilliseconds:0} ms" : "Hangfire default (15 s)";

        var cs = await Databases.CreateFreshAsync(options, "longwait", ct).ConfigureAwait(false) ?? throw new InvalidOperationException("no database");
        await DurableLedger.EnsureCreatedAsync(options.Backend, cs).ConfigureAwait(false);
        var (runStore, _) = StoreFactory.Create(options.Backend, cs);

        var clock = Stopwatch.StartNew();
        await using var set = await ReplicaSet.StartAsync(opts, "longwait", cs, replicas).ConfigureAwait(false);
        void Note(string what) => Console.WriteLine(Inv($"    long-wait: {what} at {clock.Elapsed.TotalSeconds:0.0} s"));
        Note($"{replicas} replica(s) ready");

        // ── Trigger the four groups ──
        var groups = new Dictionary<string, List<Guid>>(StringComparer.Ordinal) { ["A"] = [], ["B"] = [], ["C"] = [], ["D"] = [] };
        var triggerFailures = 0;
        foreach (var (g, flow) in new[] { ("A", indefinite), ("B", timed), ("C", timed), ("D", timed) })
        {
            for (var i = 0; i < k; i++)
            {
                if (await set.TriggerAsync(flow, $"lw-{g}-{i}").ConfigureAwait(false) is { } id)
                {
                    groups[g].Add(id);
                }
                else
                {
                    triggerFailures++;
                }
            }
        }

        var t0 = clock.Elapsed;
        Note("4 groups triggered");
        var signalOutcomes = new ConcurrentDictionary<Guid, SignalRecord>();

        async Task SignalOneAsync(string g, Guid id, CancellationToken token)
        {
            var sentAt = await DurableLedger.ServerUtcNowAsync(options.Backend, cs).ConfigureAwait(false);
            HttpStatusCode? status = null;
            for (var attempt = 0; attempt < 20; attempt++)
            {
                (status, _) = await set.PostAsync($"flows/api/runs/{id}/signals/{StressFlows.SignalName}", "{\"ok\":true}").ConfigureAwait(false);
                if (status is not null)
                {
                    break;
                }

                await Task.Delay(500, token).ConfigureAwait(false);
            }

            signalOutcomes[id] = new SignalRecord(g, sentAt, status);
        }

        // C and D are timed against each run's OWN waiter expiry, read back from the store: the timeout
        // clock starts when the step parks, which on a busy (or serial) runtime can be seconds after the
        // trigger. Timing them from the trigger made "8 s after expiry" land before it.
        async Task SignalRelativeToExpiryAsync(string g, double offsetSeconds)
        {
            await Parallel.ForEachAsync(groups[g], new ParallelOptions { MaxDegreeOfParallelism = 64, CancellationToken = ct }, async (id, token) =>
            {
                DateTimeOffset? expiry = null;
                var deadline = DateTimeOffset.UtcNow + options.SettleTimeout;
                while (DateTimeOffset.UtcNow < deadline && (expiry = await StoreFactory.GetWaiterExpiryAsync(options.Backend, cs, id, "wait").ConfigureAwait(false)) is null)
                {
                    await Task.Delay(500, token).ConfigureAwait(false);
                }

                if (expiry is { } expiresAt)
                {
                    var wait = expiresAt + TimeSpan.FromSeconds(offsetSeconds) - DateTimeOffset.UtcNow;
                    if (wait > TimeSpan.Zero)
                    {
                        await Task.Delay(wait, token).ConfigureAwait(false);
                    }
                }

                await SignalOneAsync(g, id, token).ConfigureAwait(false);
            }).ConfigureAwait(false);
            Note($"group {g} signalled ({offsetSeconds:+0;-0} s vs its waiter's expiry)");
        }

        async Task SignalGroupAsync(string g)
        {
            await Parallel.ForEachAsync(groups[g], new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = ct }, async (id, token) =>
            {
                var sentAt = await DurableLedger.ServerUtcNowAsync(options.Backend, cs).ConfigureAwait(false);
                HttpStatusCode? status = null;
                for (var attempt = 0; attempt < 20; attempt++)
                {
                    (status, _) = await set.PostAsync($"flows/api/runs/{id}/signals/{StressFlows.SignalName}", "{\"ok\":true}").ConfigureAwait(false);
                    if (status is not null)
                    {
                        break;
                    }

                    await Task.Delay(500, token).ConfigureAwait(false);
                }

                signalOutcomes[id] = new SignalRecord(g, sentAt, status);
            }).ConfigureAwait(false);
            Note($"group {g} signalled");
        }

        async Task At(double seconds) // relative to t0
        {
            var wait = t0 + TimeSpan.FromSeconds(seconds) - clock.Elapsed;
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }
        }

        // C and D run on their own clocks (relative to trigger) in parallel with the chaos below.
        var cTask = Task.Run(() => SignalRelativeToExpiryAsync("C", -8), ct);
        var dTask = Task.Run(() => SignalRelativeToExpiryAsync("D", +8), ct);

        // (a) hard kill + restart of every replica.
        await At(15).ConfigureAwait(false);
        var killed = set.KillAll();
        Note($"killed all replicas ({string.Join(",", killed)})");
        await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        await Task.WhenAll(Enumerable.Range(0, replicas).Select(set.StartReplicaAsync)).ConfigureAwait(false);
        var restartedAt = await DurableLedger.ServerUtcNowAsync(options.Backend, cs).ConfigureAwait(false);
        Note("all replicas restarted");

        // (b) rolling deploy to manifest v2, one replica at a time.
        await At(35).ConfigureAwait(false);
        set.UseOptions(opts.With(manifestVersion: 2));
        for (var r = 0; r < replicas; r++)
        {
            await set.StopReplicaAsync(r).ConfigureAwait(false);
            await set.StartReplicaAsync(r).ConfigureAwait(false);
        }

        Note("rolling deploy to v2 done");

        await At(100).ConfigureAwait(false);
        await SignalGroupAsync("A").ConfigureAwait(false);
        await Task.WhenAll(cTask, dTask).ConfigureAwait(false);

        // ── Settle: every run terminal, or no progress for 2 park intervals + 60 s ──
        var all = groups.Values.SelectMany(x => x).ToList();
        var quiet = (park * 2) + TimeSpan.FromSeconds(60);
        var lastChange = Stopwatch.GetTimestamp();
        var lastRunning = -1;
        Dictionary<Guid, FlowRunRecord?> final = [];
        while (true)
        {
            final = new Dictionary<Guid, FlowRunRecord?>();
            foreach (var id in all)
            {
                final[id] = await runStore.GetRunAsync(id).ConfigureAwait(false);
            }

            var running = final.Values.Count(r => r is null || r.Status == "Running");
            if (running != lastRunning)
            {
                lastRunning = running;
                lastChange = Stopwatch.GetTimestamp();
                Note($"{running} run(s) still Running");
            }

            if (running == 0 || Stopwatch.GetElapsedTime(lastChange) > quiet || clock.Elapsed > options.SettleTimeout + TimeSpan.FromMinutes(5))
            {
                break;
            }

            await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        }

        // ── Analyse ──
        var ledger = await DurableLedger.ReadAllAsync(options.Backend, cs).ConfigureAwait(false);
        int Starts(Guid id, string key) => ledger.Count(r => r.RunId == id && r.StepKey == key && r.Phase == "start");
        int Invokes(Guid id) => ledger.Count(r => r.RunId == id && r.StepKey == "wait" && r.Phase == "invoke");
        DateTime? FirstStart(Guid id, string key) => ledger.FirstOrDefault(r => r.RunId == id && r.StepKey == key && r.Phase == "start")?.At;

        var perGroup = new Dictionary<string, object>(StringComparer.Ordinal);
        var resumeLatency = new LatencyRecorder();
        var duplicateSteps = new List<string>();
        var timeoutReasons = new Dictionary<string, int>(StringComparer.Ordinal);
        var invokeCounts = new Dictionary<string, Distribution>(StringComparer.Ordinal);
        var postExecuted = 0;
        foreach (var (g, ids) in groups)
        {
            var statuses = ids.GroupBy(id => final.GetValueOrDefault(id)?.Status ?? "missing").ToDictionary(x => x.Key, x => x.Count(), StringComparer.Ordinal);
            perGroup[g] = statuses;
            invokeCounts[g] = Distribution.From(ids.Select(id => (double)Invokes(id)).ToArray(), "invocations");
            foreach (var id in ids)
            {
                duplicateSteps.AddRange(new[] { "start", "finish", "post" }
                    .Where(key => Starts(id, key) > 1)
                    .Select(key => Inv($"{g}/{id}/{key}×{Starts(id, key)}")));

                postExecuted += Starts(id, "post") > 0 ? 1 : 0;
                if (g is "A" or "C" && signalOutcomes.TryGetValue(id, out var sig) && FirstStart(id, "finish") is { } fin)
                {
                    resumeLatency.Add((fin - sig.SentAtUtc).TotalSeconds);
                }

                if (g is "B" or "D" && final.GetValueOrDefault(id)?.Status == "Failed")
                {
                    var step = await runStore.GetStepAsync(id, "wait").ConfigureAwait(false);
                    var reason = step?.ErrorMessage is { } e && e.Contains("not received within", StringComparison.Ordinal) ? "timeout reason" : $"other: {Trunc(step?.ErrorMessage)}";
                    timeoutReasons[reason] = timeoutReasons.GetValueOrDefault(reason) + 1;
                }
            }
        }

        int Count(string g, string status) => groups[g].Count(id => final.GetValueOrDefault(id)?.Status == status);
        var stuck = all.Where(id => final.GetValueOrDefault(id) is null or { Status: "Running" }).ToList();
        var stuckDetails = new List<string>();
        foreach (var id in stuck.Take(6))
        {
            var g = groups.First(x => x.Value.Contains(id)).Key;
            var (_, rt) = StoreFactory.Create(options.Backend, cs);
            var st = await rt.GetStepStatusesAsync(id).ConfigureAwait(false);
            stuckDetails.Add(Inv($"{g}/{id}: {string.Join(", ", st.Select(kv => $"{kv.Key}={kv.Value}"))}; wait invocations={Invokes(id)}"));
        }

        var signalCodes = signalOutcomes.Values.GroupBy(s => $"{s.Group} {(s.Status is { } c ? ((int)c).ToString(System.Globalization.CultureInfo.InvariantCulture) : "no answer")}")
            .OrderBy(x => x.Key, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Count());
        var latency = resumeLatency.Summarize("s");

        result.Metrics["statusByGroup"] = perGroup;
        result.Metrics["waitInvocationsByGroup"] = invokeCounts;
        result.Metrics["signalAnswers"] = signalCodes;
        result.Metrics["resumeLatencySeconds"] = latency;
        result.Metrics["timeoutFailureReasons"] = timeoutReasons;
        result.Metrics["stuckRuns"] = stuckDetails;
        result.Metrics["inflightRunsThatRanTheAppendedV2Step"] = postExecuted;
        result.Metrics["restartedAtUtc"] = restartedAt;

        result.Line("## Long wait");
        result.Line();
        result.Line("| Group | Expectation | Succeeded | Failed | Running (stuck) | WaitForSignal invocations p50 / max |");
        result.Line("|---|---|---:|---:|---:|---|");
        foreach (var (g, what) in new[] { ("A", "no timeout, signalled at t+100 s → Succeeded"), ("B", "60 s timeout, no signal → Failed (timeout)"), ("C", "signalled 8 s before expiry → Succeeded"), ("D", "signalled 8 s after expiry → Failed (timeout)") })
        {
            result.Line(Inv($"| {g} | {what} | {Count(g, "Succeeded")} | {Count(g, "Failed")} | {groups[g].Count(id => final.GetValueOrDefault(id) is null or { Status: "Running" })} | {invokeCounts[g].P50:0} / {invokeCounts[g].Max:0} |"));
        }

        result.Line();
        result.Line(Inv($"Signal answers: {string.Join(", ", signalCodes.Select(kv => $"{kv.Key}: {kv.Value}"))}."));
        result.Line(Inv($"Resume latency, signal sent → `finish` started, groups A and C (p50 / p95 / p99 / max): {latency.Brief()}."));
        result.Line(Inv($"Failure reasons on B/D: {string.Join(", ", timeoutReasons.Select(kv => $"{kv.Key}: {kv.Value}"))}."));
        result.Line(Inv($"In-flight (v1-triggered) runs that executed the step appended in v2 (`post`): {postExecuted}. The latest manifest wins for a run in flight (docs/articles/versioning.md)."));
        foreach (var sd in stuckDetails)
        {
            result.Line(Inv($"- stuck: `{sd}`"));
        }

        await set.ReportWorkersAsync(result, failureExpected: Inv($"Step wait failed: Signal '{StressFlows.SignalName}' not received within {TimeoutS}s.")).ConfigureAwait(false);

        result.Check("A: every signalled run resumed and Succeeded", Count("A", "Succeeded") == k, Inv($"{Count("A", "Succeeded")}/{k}"));
        result.Check("C: signal before expiry → Succeeded", Count("C", "Succeeded") == k, Inv($"{Count("C", "Succeeded")}/{k}"));
        result.Check("B: unsignalled timeout run → Failed with the timeout reason", Count("B", "Failed") == k && groups["B"].All(id => Starts(id, "finish") == 0),
            Inv($"Failed {Count("B", "Failed")}/{k}; finish ran in {groups["B"].Count(id => Starts(id, "finish") > 0)}"));
        result.Check("D: signal after expiry never resumes the run", groups["D"].All(id => Starts(id, "finish") == 0) && Count("D", "Failed") == k,
            Inv($"Failed {Count("D", "Failed")}/{k}; resumed (finish ran) in {groups["D"].Count(id => Starts(id, "finish") > 0)}"));
        result.Check("every timeout failure carries the timeout reason", timeoutReasons.Keys.All(r => r == "timeout reason"), string.Join(", ", timeoutReasons.Select(kv => $"{kv.Key}: {kv.Value}")));
        result.Check("no run left Running", stuck.Count == 0, Inv($"{stuck.Count} stuck"));
        result.Check("no step executed twice", duplicateSteps.Count == 0, Inv($"{duplicateSteps.Count}: {string.Join(", ", duplicateSteps.Take(5))}"));
        result.Check("no trigger lost", triggerFailures == 0, Inv($"{triggerFailures}"));
    }

    private static string Trunc(string? s) => s is null ? "null" : s.Length <= 80 ? s : s[..80];

    private sealed record SignalRecord(string Group, DateTime SentAtUtc, HttpStatusCode? Status);
}
