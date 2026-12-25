using System.Diagnostics;
using System.Net;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.StressHarness.Cli;
using FlowOrchestrator.StressHarness.Flows;
using FlowOrchestrator.StressHarness.Hosting;
using FlowOrchestrator.StressHarness.Replicas;
using FlowOrchestrator.StressHarness.Reporting;
using static FlowOrchestrator.StressHarness.Scenarios.ScenarioSupport;

namespace FlowOrchestrator.StressHarness.Scenarios;

/// <summary>
/// A deploy while runs are in flight. Most variants start as <c>s1 → wait → s3 → s4</c>, the <c>loop-*</c> ones as
/// <c>s1 → each{ … } → s4</c>. <c>K</c> runs per variant are parked at <c>wait</c> or busy inside the loop when the
/// replicas move to a v2 manifest that changes the graph; then every run is signalled. Each run must do what
/// docs/articles/versioning.md says, finish, and run no step twice.
/// </summary>
/// <remarks>
/// The default deploy restarts the replicas one by one, so the last startup recovery sees everything the old version
/// did. <c>--surge</c> starts every new replica first and stops the old ones afterwards, as Kubernetes does by default:
/// nothing recovers what the old version did after the new one started. Bugs in that window do not show without it.
/// <para>
/// With <c>--pinned</c> every run must finish on the steps of v1, whatever v2 changed. v2 also lacks the handler of one v1 step: those runs must be parked and
/// listed as blocked, and finish after a third deploy that has the handler again.
/// </para>
/// </remarks>
internal sealed class DeployMidRunScenario : IScenario
{
    private static readonly Dictionary<string, (string Doc, string[] ExpectedSteps)> Expectations = new(StringComparer.Ordinal)
    {
        ["append"] = ("runs `s5` after `s4`", ["s1", "s3", "s4", "s5"]),
        ["insert-middle"] = ("runs `mid`, then `s3`, then `s4`", ["s1", "mid", "s3", "s4"]),
        ["rename"] = ("runs `s3b` and `s4`; `s3` never runs", ["s1", "s3b", "s4"]),
        ["remove"] = ("runs `s4` after `wait`", ["s1", "s4"]),
        ["new-runafter"] = ("runs `side`, then `s4` after `s3` and `side`", ["s1", "s3", "s4", "side"]),
        ["loop-remove"] = ("loop and queued iterations Skipped, run follows the new graph", ["s1", "s4"]),
        ["loop-rename"] = ("old loop Skipped, renamed loop starts from its first item", ["s1", "each2.0.body", "each2.1.body", "each2.2.body", "s4"]),
        ["loop-replace"] = ("loop Skipped, run follows the new graph", ["s1", "s4"]),
        ["wait-remove"] = ("parked step Skipped, run follows the new graph", ["s1", "s3", "s4"]),
        ["loop-body-entry"] = ("new step runs once in every iteration", LoopBody()),
        ["loop-body-append"] = ("new step runs once in every iteration", LoopBody()),
        ["new-entry"] = ("runs `e0` in the in-flight run", ["e0", "s1", "s3", "s4"]),
        ["handler-removed"] = ("runs `s3` with the type v2 gives it", ["s1", "s3", "s4"]),
    };

    /// <summary>What a pinned run executes: the steps of v1.</summary>
    private static (string Doc, string[] ExpectedSteps) ExpectedWhenPinned(string variant)
        => ("pinned: the steps of v1", variant switch
        {
            "loop-remove" or "loop-rename" or "loop-replace" => ["s1", "each.0.body", "each.1.body", "each.2.body", "s4"],
            _ when variant.StartsWith("loop-body-", StringComparison.Ordinal) => [.. LoopBody().Where(static key => !key.EndsWith(".n", StringComparison.Ordinal))],
            _ => ["s1", "s3", "s4"],
        });

    private static string[] LoopBody()
        => ["s1", "s4", .. Enumerable.Range(0, WorkerFlows.LoopBodyItems).SelectMany(i => new[] { $"each.{i}.a", $"each.{i}.b", $"each.{i}.n" })];

    /// <inheritdoc/>
    public string Name => "deploy-mid-run";

    /// <inheritdoc/>
    public async Task RunAsync(HarnessOptions options, ScenarioResult result, CancellationToken ct)
    {
        if (options.Backend == Backend.InMemory)
        {
            result.Skipped = "Needs a database backend: the scenario restarts the process that holds the runs.";
            return;
        }

        var replicas = options.Runtime == RuntimeKind.InMemory ? 1 : Math.Max(2, options.Replicas);
        var k = options.ScenarioRuns ?? 10;
        var v1 = WorkerFlows.DeployVariants.Select((v, i) => (Variant: v, Flow: WorkerFlows.Deploy(v, i, 1))).ToList();

        result.Parameters["replicas"] = replicas;
        result.Parameters["runsPerVariant"] = k;
        result.Parameters["variants"] = WorkerFlows.DeployVariants;
        result.Parameters["deploy"] = options.Surge ? "surge: start every new replica, 5 s overlap, stop the old ones" : "rolling: stop and restart one replica at a time";
        result.Parameters["pinned"] = options.Pinned;
        result.Parameters["procedure"] = "trigger on v1, wait until every run is parked at `wait` or inside its loop, deploy v2, signal every run, settle";

        var cs = await Databases.CreateFreshAsync(options, "deploy", ct).ConfigureAwait(false) ?? throw new InvalidOperationException("no database");
        await DurableLedger.EnsureCreatedAsync(options.Backend, cs).ConfigureAwait(false);
        var (runStore, runtime) = StoreFactory.Create(options.Backend, cs);
        var opts = options.With(manifestVersion: 1);

        var clock = Stopwatch.StartNew();
        await using var set = await ReplicaSet.StartAsync(opts, "deploy", cs, replicas).ConfigureAwait(false);
        void Note(string what) => Console.WriteLine(Inv($"    deploy: {what} at {clock.Elapsed.TotalSeconds:0.0} s"));

        var runs = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
        foreach (var (variant, flow) in v1)
        {
            runs[variant] = [];
            for (var i = 0; i < k; i++)
            {
                if (await set.TriggerAsync(flow, $"deploy-{variant}-{i}").ConfigureAwait(false) is { } id)
                {
                    runs[variant].Add(id);
                }
            }
        }

        var all = runs.Values.SelectMany(x => x).ToList();
        Note($"{all.Count} runs triggered on v1");

        // Parked = the WaitForSignal step has been invoked once for every run (engine decorator ledger row),
        // plus a short grace for its Pending bookkeeping. Measurement settle, not an assertion timer.
        var parkDeadline = Stopwatch.GetTimestamp() + (long)(options.SettleTimeout.TotalSeconds * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < parkDeadline)
        {
            var ledgerNow = await DurableLedger.ReadAllAsync(options.Backend, cs).ConfigureAwait(false);
            if (all.All(id => ledgerNow.Any(r => r.RunId == id && (r.StepKey == "wait" || r.StepKey == "each.0.wait") && r.Phase == "invoke") || ledgerNow.Any(r => r.RunId == id && r.StepKey == "each.0.a")))
            {
                break;
            }

            await Task.Delay(1000, ct).ConfigureAwait(false);
        }

        await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        Note("all runs parked");

        set.UseOptions(opts.With(manifestVersion: 2));
        if (options.Surge)
        {
            await set.SurgeAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }

        for (var r = 0; r < replicas && !options.Surge; r++)
        {
            await set.StopReplicaAsync(r).ConfigureAwait(false);
            await set.StartReplicaAsync(r).ConfigureAwait(false);
        }

        Note("deployed v2 on every replica");

        var signalCodes = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in all)
        {
            var (status, _) = await set.PostAsync($"flows/api/runs/{id}/signals/{StressFlows.SignalName}", "{}").ConfigureAwait(false);
            var key = status is { } s ? ((int)s).ToString(System.Globalization.CultureInfo.InvariantCulture) : "no answer";
            signalCodes[key] = signalCodes.GetValueOrDefault(key) + 1;
        }

        Note("all runs signalled");

        // Settle: terminal, or no change for 60 s.
        var lastChange = Stopwatch.GetTimestamp();
        var lastRunning = -1;
        var lastSteps = -1;
        var blockedCount = -1;
        while (true)
        {
            var running = 0;
            foreach (var id in all)
            {
                var run = await runStore.GetRunAsync(id).ConfigureAwait(false);
                running += run?.Status is null or "Running" ? 1 : 0;
            }

            var steps = (await DurableLedger.ReadAllAsync(options.Backend, cs).ConfigureAwait(false)).Count;
            if (steps != lastSteps)
            {
                lastSteps = steps;
                lastChange = Stopwatch.GetTimestamp();
            }

            if (running != lastRunning)
            {
                lastRunning = running;
                lastChange = Stopwatch.GetTimestamp();
                Note($"{running} run(s) Running");
            }

            if (options.Pinned)
            {
                // Each iteration of a v1 loop waits for a signal of its own.
                foreach (var id in new[] { "loop-remove", "loop-rename", "loop-replace" }.SelectMany(variant => runs[variant]))
                {
                    var run = await runStore.GetRunAsync(id).ConfigureAwait(false);
                    if (run?.Status == "Running")
                    {
                        await set.PostAsync($"flows/api/runs/{id}/signals/{StressFlows.SignalName}", "{}").ConfigureAwait(false);
                    }
                }

                if (blockedCount < 0 && running == k)
                {
                    blockedCount = await CountBlockedAsync(set, runs["handler-removed"]).ConfigureAwait(false);
                    if (blockedCount == k)
                    {
                        Note($"{blockedCount} run(s) blocked; deploying the handler again");
                        set.UseOptions(opts.With(manifestVersion: WorkerFlows.VersionWithoutRetiredHandler + 1));
                        if (options.Surge)
                        {
                            await set.SurgeAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        }

                        for (var r = 0; r < replicas && !options.Surge; r++)
                        {
                            await set.StopReplicaAsync(r).ConfigureAwait(false);
                            await set.StartReplicaAsync(r).ConfigureAwait(false);
                        }

                        lastChange = Stopwatch.GetTimestamp();
                    }
                    else
                    {
                        blockedCount = -1; // not all parked yet
                    }
                }
            }

            if (running == 0 || Stopwatch.GetElapsedTime(lastChange) > TimeSpan.FromSeconds(60))
            {
                break;
            }

            await Task.Delay(2000, ct).ConfigureAwait(false);
        }

        var ledger = await DurableLedger.ReadAllAsync(options.Backend, cs).ConfigureAwait(false);
        var duplicates = ledger.Where(r => r.Phase == "start").GroupBy(r => (r.RunId, r.StepKey)).Where(g => g.Count() > 1).Select(g => Inv($"{g.Key.RunId}/{g.Key.StepKey}×{g.Count()}")).ToList();

        result.Line("## Deploy mid-run");
        result.Line();
        result.Line(Inv($"Signals after the deploy: {string.Join(", ", signalCodes.Select(kv => $"{kv.Key}: {kv.Value}"))}."));
        result.Line();
        result.Line("| Variant | v2 change | Run status | Steps executed (ledger, per run) | Step statuses (typical run) | Expected (docs/articles/versioning.md) | As expected? |");
        result.Line("|---|---|---|---|---|---|---|");
        var perVariant = new Dictionary<string, object>(StringComparer.Ordinal);
        var deviating = 0;
        foreach (var (variant, _) in v1)
        {
            var ids = runs[variant];
            var statuses = new Dictionary<string, int>(StringComparer.Ordinal);
            var shapes = new Dictionary<string, int>(StringComparer.Ordinal);
            string? typical = null;
            foreach (var id in ids)
            {
                var run = await runStore.GetRunAsync(id).ConfigureAwait(false);
                var s = run?.Status ?? "missing";
                statuses[s] = statuses.GetValueOrDefault(s) + 1;
                var executed = string.Join("+", ledger.Where(r => r.RunId == id && r.Phase == "start").Select(r => r.StepKey).Distinct().Order(StringComparer.Ordinal));
                shapes[executed] = shapes.GetValueOrDefault(executed) + 1;
                typical ??= string.Join(", ", (await runtime.GetStepStatusesAsync(id).ConfigureAwait(false)).OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
            }

            var (doc, expected) = options.Pinned ? ExpectedWhenPinned(variant) : Expectations[variant];
            var expectedShape = string.Join("+", expected.Order(StringComparer.Ordinal));
            var matches = shapes.Count == 1 && shapes.ContainsKey(expectedShape) && statuses.GetValueOrDefault("Succeeded") == ids.Count ? "yes" : "**no**";
            deviating += matches == "yes" ? 0 : 1;
            perVariant[variant] = new { statuses, executedShapes = shapes, typicalStepStatuses = typical, doc, matchesDoc = matches };
            result.Line(Inv($"| {variant} | {Describe(variant)} | {string.Join(", ", statuses.Select(kv => $"{kv.Key}={kv.Value}"))} | {string.Join("; ", shapes.Select(kv => $"`{kv.Key}` ×{kv.Value}"))} | {typical} | {doc} | {matches} |"));
            if (matches == "**no**")
            {
                result.Observations.Add(Inv($"deploy-mid-run/{variant}: in-flight runs did not behave as versioning.md says — expected steps `{expectedShape}` and Succeeded, observed {string.Join("; ", shapes.Select(kv => $"`{kv.Key}`×{kv.Value}"))}, statuses {string.Join(", ", statuses.Select(kv => $"{kv.Key}={kv.Value}"))}."));
            }

            if (statuses.GetValueOrDefault("Running") > 0)
            {
                result.Observations.Add(Inv($"deploy-mid-run/{variant}: {statuses["Running"]} of {ids.Count} runs left Running after the deploy (no progress for 60 s)."));
            }
        }

        result.Metrics["variants"] = perVariant;
        result.Metrics["signalAnswers"] = signalCodes;
        var stillBlocked = options.Pinned ? await CountBlockedAsync(set, all).ConfigureAwait(false) : 0;
        await set.ReportWorkersAsync(result).ConfigureAwait(false);

        if (options.Pinned)
        {
            result.Check("runs whose handler was removed were listed as blocked", blockedCount == k, Inv($"{Math.Max(0, blockedCount)} of {k}"));
            result.Check("nothing is blocked at the end", stillBlocked == 0, Inv($"{stillBlocked}"));
        }

        result.Check("every variant behaves as docs/articles/versioning.md says", deviating == 0, Inv($"{deviating} of {v1.Count} do not"));
        result.Check("no run left Running after the deploy", lastRunning == 0, Inv($"{lastRunning} run(s) still Running"));
        result.Check("no step executed twice across the deploy", duplicates.Count == 0, Inv($"{duplicates.Count}: {string.Join(", ", duplicates.Take(5))}"));
    }

    /// <summary>How many of <paramref name="runs"/> the dashboard lists as blocked, reported or not.</summary>
    private static async Task<int> CountBlockedAsync(ReplicaSet set, IReadOnlyCollection<Guid> runs)
    {
        var (_, body) = await set.SendAsync(HttpMethod.Get, "flows/api/runs/blocked?all=true", "{}").ConfigureAwait(false);
        using var page = System.Text.Json.JsonDocument.Parse(body ?? throw new InvalidOperationException("The list of blocked runs could not be read."));
        return page.RootElement.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("runId").GetGuid()).Distinct().Count(runs.Contains);
    }

    private static string Describe(string variant) => variant switch
    {
        "handler-removed" => "`s3` has another type, and the old type has no handler",
        "append" => "`s5` after `s4`",
        "insert-middle" => "`mid` between `wait` and `s3`",
        "rename" => "`s3` → `s3b`",
        "remove" => "`s3` removed, `s4` after `wait`",
        "new-runafter" => "`side` after `s1`; `s4` after `s3`+`side`",
        "loop-body-entry" => "entry step `n` added to the body of a running loop",
        "loop-body-append" => "`n` after `b` added to the body of a running loop",
        "loop-remove" => "loop `each` removed",
        "loop-rename" => "loop `each` → `each2`",
        "loop-replace" => "loop `each` → plain step",
        "wait-remove" => "parked `wait` removed",
        "new-entry" => "new entry step `e0`",
        _ => variant,
    };
}
