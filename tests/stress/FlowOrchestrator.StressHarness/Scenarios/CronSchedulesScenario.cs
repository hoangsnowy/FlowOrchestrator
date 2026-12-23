using System.Diagnostics;
using System.Net;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.StressHarness.Cli;
using FlowOrchestrator.StressHarness.Hosting;
using FlowOrchestrator.StressHarness.Replicas;
using FlowOrchestrator.StressHarness.Reporting;
using static FlowOrchestrator.StressHarness.Scenarios.ScenarioSupport;

namespace FlowOrchestrator.StressHarness.Scenarios;

/// <summary>
/// Cron under N replicas, minute by minute: (1) once per tick, (2) change the cron at runtime through
/// one replica's dashboard API, (3) pause then resume the schedule, (4) restart every replica twice
/// (graceful a few seconds before a tick, then hard-kill) and check no tick fires twice. Each phase's
/// expected tick set is computed from the database clock, and the fired runs are counted by the minute
/// their run started in.
/// </summary>
internal sealed class CronSchedulesScenario : IScenario
{
    /// <inheritdoc/>
    public string Name => "cron-schedules";

    /// <inheritdoc/>
    public async Task RunAsync(HarnessOptions options, ScenarioResult result, CancellationToken ct)
    {
        if (options.Backend == Backend.InMemory || options.Runtime == RuntimeKind.InMemory)
        {
            result.Skipped = "Needs a shared backend and a shared runtime (hangfire / servicebus): per-process cron would fire once per replica by design.";
            return;
        }

        var replicas = Math.Max(2, options.Replicas == 1 ? 3 : options.Replicas);
        var cron = WorkerFlows.Cron();
        var jobId = RecurringTriggerJobId.Create(cron.Id, "tick");
        result.Parameters["replicas"] = replicas;
        result.Parameters["flow"] = "StressCronFlow, trigger 'tick' = '* * * * *', one Work step";
        result.Parameters["jobId"] = jobId;

        var cs = await Databases.CreateFreshAsync(options, "cron", ct).ConfigureAwait(false) ?? throw new InvalidOperationException("no database");
        await DurableLedger.EnsureCreatedAsync(options.Backend, cs).ConfigureAwait(false);
        var (runStore, _) = StoreFactory.Create(options.Backend, cs);
        var clock = Stopwatch.StartNew();
        await using var set = await ReplicaSet.StartAsync(options, "cron", cs, replicas).ConfigureAwait(false);
        void Note(string what) => Console.WriteLine(Inv($"    cron: {what} at {clock.Elapsed.TotalSeconds:0.0} s"));
        Note($"{replicas} replicas ready");

        async Task<DateTime> NowAsync() => await DurableLedger.ServerUtcNowAsync(options.Backend, cs).ConfigureAwait(false);
        static DateTime Minute(DateTime t) => new(t.Ticks - (t.Ticks % TimeSpan.TicksPerMinute), DateTimeKind.Utc);
        async Task UntilSecondAsync(int second)
        {
            var now = await NowAsync().ConfigureAwait(false);
            var target = Minute(now).AddSeconds(second);
            if (target <= now)
            {
                target = target.AddMinutes(1);
            }

            await Task.Delay(target - now, ct).ConfigureAwait(false);
        }

        var phases = new List<Phase>();
        async Task<Phase> ObserveAsync(string name, int minutes, Func<DateTime, bool> expectedFire, DateTime? fromMinute = null)
        {
            DateTime from;
            if (fromMinute is { } f)
            {
                from = f;
            }
            else
            {
                await UntilSecondAsync(5).ConfigureAwait(false);
                from = Minute(await NowAsync().ConfigureAwait(false)).AddMinutes(1);
            }

            var to = from.AddMinutes(minutes - 1);
            await Task.Delay((to.AddMinutes(1).AddSeconds(20)) - await NowAsync().ConfigureAwait(false), ct).ConfigureAwait(false);
            var p = new Phase(name, from, to, expectedFire);
            phases.Add(p);
            Note($"phase '{name}' observed {from:HH:mm}–{to:HH:mm}");
            return p;
        }

        // (1) baseline
        await ObserveAsync("baseline, '* * * * *'", 3, _ => true).ConfigureAwait(false);

        // (2) cron change at runtime through one replica
        var (changeStatus, changeBody) = await set.SendAsync(HttpMethod.Put, $"flows/api/schedules/{jobId}/cron", "{\"cronExpression\":\"*/2 * * * *\"}").ConfigureAwait(false);
        Note($"PUT cron '*/2 * * * *' → {(int?)changeStatus}");
        await ObserveAsync("after PUT cron '*/2 * * * *'", 4, t => t.Minute % 2 == 0).ConfigureAwait(false);

        // (3) pause, then resume
        var (pauseStatus, _) = await set.PostAsync($"flows/api/schedules/{jobId}/pause", "{}").ConfigureAwait(false);
        Note($"pause → {(int?)pauseStatus}");
        await ObserveAsync("paused", 3, _ => false).ConfigureAwait(false);
        var (resumeStatus, _) = await set.PostAsync($"flows/api/schedules/{jobId}/resume", "{}").ConfigureAwait(false);
        Note($"resume → {(int?)resumeStatus}");
        await ObserveAsync("resumed (cron still '*/2 * * * *')", 4, t => t.Minute % 2 == 0).ConfigureAwait(false);

        // (4) restore per-minute, then restart everything just before a tick: graceful, then hard kill.
        var (restoreStatus, _) = await set.SendAsync(HttpMethod.Put, $"flows/api/schedules/{jobId}/cron", "{\"cronExpression\":\"* * * * *\"}").ConfigureAwait(false);
        Note($"PUT cron '* * * * *' → {(int?)restoreStatus}");
        await UntilSecondAsync(50).ConfigureAwait(false);
        // Both ticks right after a restart are double-fire candidates: observe from the first of them on.
        var tickAfterRestart = Minute(await NowAsync().ConfigureAwait(false)).AddMinutes(1);
        for (var r = 0; r < replicas; r++)
        {
            await set.StopReplicaAsync(r).ConfigureAwait(false);
            await set.StartReplicaAsync(r).ConfigureAwait(false);
        }

        Note("graceful restart of every replica done");
        await UntilSecondAsync(52).ConfigureAwait(false);
        set.KillAll();
        await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        await Task.WhenAll(Enumerable.Range(0, replicas).Select(set.StartReplicaAsync)).ConfigureAwait(false);
        Note("hard kill + restart of every replica done");
        await ObserveAsync("after graceful restart + hard kill, '* * * * *'", 5, _ => true, tickAfterRestart).ConfigureAwait(false);

        // ── Count fired runs by minute ──
        var (runs, _) = await runStore.GetRunsPageAsync(cron.Id, null, 0, 100_000, null).ConfigureAwait(false);
        var perMinute = runs.GroupBy(r => Minute(r.StartedAt.UtcDateTime)).ToDictionary(g => g.Key, g => g.Count());
        result.Line("## Cron schedules");
        result.Line();
        result.Line(Inv($"API answers: PUT */2 → {(int?)changeStatus} {Trunc(changeBody)}; pause → {(int?)pauseStatus}; resume → {(int?)resumeStatus}; PUT * → {(int?)restoreStatus}."));
        result.Line();
        result.Line("| Phase | Minutes | Expected fires | Observed (per minute) | Missing ticks | Extra / double fires |");
        result.Line("|---|---|---:|---|---:|---:|");
        var metrics = new List<object>();
        foreach (var p in phases)
        {
            var expected = 0;
            var missing = 0;
            var extra = 0;
            var observed = new List<string>();
            for (var t = p.From; t <= p.To; t = t.AddMinutes(1))
            {
                var n = perMinute.GetValueOrDefault(t);
                var want = p.ExpectedFire(t) ? 1 : 0;
                expected += want;
                observed.Add(Inv($"{t:HH:mm}={n}"));
                if (n < want)
                {
                    missing += want - n;
                }
                else if (n > want)
                {
                    extra += n - want;
                }
            }

            metrics.Add(new { p.Name, from = p.From, to = p.To, expected, missing, extra, observed });
            result.Line(Inv($"| {p.Name} | {p.From:HH:mm}–{p.To:HH:mm} | {expected} | {string.Join(", ", observed)} | {missing} | {extra} |"));
            result.Check(Inv($"cron: {p.Name} — fires exactly as scheduled"), missing == 0 && extra == 0, Inv($"expected {expected}, missing {missing}, extra {extra}"));
        }

        result.Metrics["phases"] = metrics;
        result.Metrics["allRunsPerMinute"] = perMinute.OrderBy(kv => kv.Key).ToDictionary(kv => kv.Key.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), kv => kv.Value);
        await set.ReportWorkersAsync(result).ConfigureAwait(false);
    }

    private static string Trunc(string? s) => s is null ? string.Empty : s.Length <= 120 ? s : s[..120];

    private sealed record Phase(string Name, DateTime From, DateTime To, Func<DateTime, bool> ExpectedFire);
}
