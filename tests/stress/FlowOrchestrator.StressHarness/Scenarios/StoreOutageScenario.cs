using System.Diagnostics;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.StressHarness.Cli;
using FlowOrchestrator.StressHarness.Hosting;
using FlowOrchestrator.StressHarness.Replicas;
using FlowOrchestrator.StressHarness.Reporting;
using static FlowOrchestrator.StressHarness.Scenarios.ScenarioSupport;

namespace FlowOrchestrator.StressHarness.Scenarios;

/// <summary>
/// The database goes away for some seconds while N healthy workers run steps, several times, as in a failover. No worker
/// is restarted, so nothing but the running hosts can bring the runs to an end; a cron flow has to keep firing as well.
/// </summary>
/// <remarks>
/// Runs are triggered while the database is up, so every run counted here exists. A step whose input or output could not be
/// saved is recorded <c>Failed</c> with the store's message, which ends its run: a visible outcome an operator can retry. A
/// run that stays <c>Running</c> is not, and that is what this scenario looks for.
/// </remarks>
internal sealed class StoreOutageScenario : IScenario
{
    private const int Outages = 3;
    private static readonly TimeSpan OutageLength = TimeSpan.FromSeconds(12);

    /// <summary>Without progress for this long, what is still Running is stuck: above lease 60 s + sweep 30 s + a delayed redelivery.</summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(180);

    /// <inheritdoc/>
    public string Name => "store-outage";

    /// <inheritdoc/>
    public async Task RunAsync(HarnessOptions options, ScenarioResult result, CancellationToken ct)
    {
        if (options.Backend == Backend.InMemory || options.Runtime == RuntimeKind.InMemory)
        {
            result.Skipped = "Needs a database (sqlserver / postgresql) and a runtime that delivers a failed message again (hangfire / servicebus).";
            return;
        }

        var replicas = Math.Max(2, options.Replicas);
        var runsPerOutage = Math.Max(1, (options.ScenarioRuns ?? 240) / Outages);
        var flow = WorkerFlows.Outage();
        var cronFlow = WorkerFlows.OutageCron();
        result.Parameters["replicas"] = replicas;
        result.Parameters["runsPerOutage"] = runsPerOutage;
        result.Parameters["outages"] = Inv($"{Outages} × {OutageLength.TotalSeconds:0} s");

        var cs = await Databases.CreateFreshAsync(options, "outage", ct).ConfigureAwait(false) ?? throw new InvalidOperationException("no database");
        await DurableLedger.EnsureCreatedAsync(options.Backend, cs).ConfigureAwait(false);
        var (runStore, runtime) = StoreFactory.Create(options.Backend, cs);
        var clock = Stopwatch.StartNew();
        await using var set = await ReplicaSet.StartAsync(options, "outage", cs, replicas).ConfigureAwait(false);

        var rng = new Random(options.Seed);
        var triggered = 0;
        DateTimeOffset? outageMinute = null;
        for (var outage = 1; outage <= Outages; outage++)
        {
            if (outage == 2)
            {
                // This one covers a cron tick: the database is gone at the full minute.
                var second = DateTimeOffset.UtcNow.TimeOfDay.TotalSeconds % 60;
                await Task.Delay(TimeSpan.FromSeconds((115 - second) % 60), ct).ConfigureAwait(false);
            }

            var round = outage;
            var answers = await Task.WhenAll(Enumerable.Range(0, runsPerOutage).Select(i => set.TriggerAsync(flow, $"outage-{round}-{i}"))).ConfigureAwait(false);
            triggered += answers.Count(a => a is not null);
            await Task.Delay(rng.Next(100, 900), ct).ConfigureAwait(false);
            await Databases.SetAvailableAsync(options, cs, available: false, ct).ConfigureAwait(false);
            var gone = DateTimeOffset.UtcNow;
            var nextMinute = new DateTimeOffset(gone.UtcDateTime.AddTicks(-(gone.Ticks % TimeSpan.TicksPerMinute)), TimeSpan.Zero).AddMinutes(1);
            if (outage == 2 && nextMinute - gone < OutageLength)
            {
                outageMinute = nextMinute;
            }

            Console.WriteLine(Inv($"    outage {outage}: database gone at {clock.Elapsed.TotalSeconds:0.0} s, {triggered} runs triggered so far"));
            await Task.Delay(OutageLength, ct).ConfigureAwait(false);
            await Databases.SetAvailableAsync(options, cs, available: true, ct).ConfigureAwait(false);
            Console.WriteLine(Inv($"    outage {outage}: database back at {clock.Elapsed.TotalSeconds:0.0} s"));
            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }

        var back = DateTimeOffset.UtcNow;
        var sinceBack = Stopwatch.StartNew();
        var lastProgress = Stopwatch.GetTimestamp();
        var last = -1;
        int running;
        while (true)
        {
            running = (await runStore.GetRunsPageAsync(flow.Id, "Running", 0, 1, null).ConfigureAwait(false)).TotalCount;
            if (running != last)
            {
                last = running;
                lastProgress = Stopwatch.GetTimestamp();
                Console.WriteLine(Inv($"    outage: {running} running at {clock.Elapsed.TotalSeconds:0.0} s"));
            }

            if (running == 0 || Stopwatch.GetElapsedTime(lastProgress) > Quiet)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }

        var settledAfter = sinceBack.Elapsed;

        // The schedule: the minute that began during the second outage and the first two full minutes after the last one must
        // each have their run; the first of them starts late.
        var firstMinute = new DateTimeOffset(back.UtcDateTime.AddSeconds(-back.Second).AddTicks(-(back.Ticks % TimeSpan.TicksPerSecond)), TimeSpan.Zero).AddMinutes(1);
        var checkAt = firstMinute.AddMinutes(1).AddSeconds(25);
        if (checkAt > DateTimeOffset.UtcNow)
        {
            await Task.Delay(checkAt - DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        }

        var runs = (await runStore.GetRunsPageAsync(flow.Id, null, 0, 10_000, null).ConfigureAwait(false)).Runs;
        var cronRuns = (await runStore.GetRunsPageAsync(cronFlow.Id, null, 0, 1_000, null).ConfigureAwait(false)).Runs;
        var statuses = runs.GroupBy(r => r.Status).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var stuck = new List<string>();
        foreach (var run in runs.Where(r => r.Status == "Running").Take(8))
        {
            var steps = await runtime.GetStepStatusesAsync(run.Id).ConfigureAwait(false);
            stuck.Add(Inv($"{run.Id}: {string.Join(" ", steps.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}={s.Value}"))}"));
        }

        var cronStuck = cronRuns.Count(r => r.Status == "Running");
        var repeated = cronRuns.Where(r => r.BackgroundJobId is not null).GroupBy(r => r.BackgroundJobId).Where(g => g.Count(r => r.Status == "Succeeded") > 1).ToList();
        var missedMinutes = Enumerable.Range(0, 2).Select(m => firstMinute.AddMinutes(m)).Concat(outageMinute is { } during ? [during] : []).Where(m => !cronRuns.Any(r => r.StartedAt >= m && r.StartedAt < m.AddMinutes(1))).ToList();
        result.Metrics["runStatuses"] = statuses;
        result.Metrics["stuckRuns"] = stuck;
        result.Metrics["cronMinuteDuringOutage"] = outageMinute;
        result.Metrics["settledAfterSeconds"] = settledAfter.TotalSeconds;
        result.Metrics["cronRuns"] = cronRuns.OrderBy(r => r.StartedAt).Select(r => Inv($"{r.StartedAt:HH:mm:ss} {r.Status} {r.BackgroundJobId}")).ToList();

        result.Line("## Store outage");
        result.Line();
        result.Line(Inv($"{triggered} runs on {replicas} replicas; the database was gone {Outages} times for {OutageLength.TotalSeconds:0} s. No replica was restarted."));
        result.Line();
        result.Line("| Run status after settle | Runs |");
        result.Line("|---|---:|");
        foreach (var (status, count) in statuses.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            result.Line(Inv($"| {status} | {count} |"));
        }

        result.Line();
        result.Line(Inv($"The last run ended {settledAfter.TotalSeconds:0} s after the last outage. Failed runs contain a step whose input or output could not be saved."));
        result.Line();
        foreach (var line in stuck)
        {
            result.Line(Inv($"- stuck: `{line}`"));
        }

        result.Line(Inv($"Cron runs: {string.Join(", ", cronRuns.OrderBy(r => r.StartedAt).Select(r => Inv($"{r.StartedAt:HH:mm:ss} {r.Status}")))}"));
        await set.ReportWorkersAsync(result, errorsExpected: true).ConfigureAwait(false);

        result.Check("no run left Running", running == 0, Inv($"{running} of {runs.Count} without progress for {Quiet.TotalSeconds:0} s"));
        result.Check("every triggered run exists", runs.Count >= triggered, Inv($"{runs.Count} of {triggered}"));
        result.Check("no cron run left Running", cronStuck == 0, Inv($"{cronStuck} of {cronRuns.Count}"));
        result.Check("the cron schedule fires for the minute of the outage and goes on afterwards", missedMinutes.Count == 0, Inv($"no run at {string.Join(", ", missedMinutes.Select(m => m.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)))}"));
        result.Check("no cron tick completed two runs", repeated.Count == 0, Inv($"{repeated.Count}"));
    }
}
