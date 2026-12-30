using System.Data.Common;
using System.Diagnostics;
using System.Net;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.StressHarness.Cli;
using FlowOrchestrator.StressHarness.Flows;
using FlowOrchestrator.StressHarness.Hosting;
using FlowOrchestrator.StressHarness.Replicas;
using FlowOrchestrator.StressHarness.Reporting;
using static FlowOrchestrator.StressHarness.Scenarios.ScenarioSupport;

namespace FlowOrchestrator.StressHarness.Scenarios;

/// <summary>
/// The database goes away for some seconds while N healthy workers run steps, several times, as in a failover. No worker
/// is restarted, so nothing but the running hosts can bring the runs to an end; a cron flow has to keep firing as well.
/// Other runs wait for a signal, which is sent as the database goes, and again until there is an answer: they have to wake.
/// At last the connections are cut again and again while the database stays, and runs are triggered meanwhile.
/// </summary>
/// <remarks>
/// The handlers of these flows do not use the database, so no step has a reason to fail. Up to 2.2 one whose input or output could not be saved was recorded
/// <c>Failed</c>, and a trigger whose run could not be recorded was answered with the id of a run that did not exist. Both need a database that is there again a moment
/// later, which is what the cut connections are for.
/// </remarks>
internal sealed class StoreOutageScenario : IScenario
{
    private const int Outages = 3;
    private static readonly TimeSpan OutageLength = TimeSpan.FromSeconds(12);

    /// <summary>
    /// Between two tries of a caller. Every try goes to each replica several times and opens a connection there; without a pause, those to PostgreSQL use up the ports of the machine.
    /// </summary>
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(3);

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
        var signalFlow = WorkerFlows.OutageSignal();
        var signalsPerOutage = Math.Max(1, runsPerOutage / 2);
        result.Parameters["replicas"] = replicas;
        result.Parameters["runsPerOutage"] = runsPerOutage;
        result.Parameters["signalsPerOutage"] = signalsPerOutage;
        result.Parameters["outages"] = Inv($"{Outages} × {OutageLength.TotalSeconds:0} s");

        var cs = await Databases.CreateFreshAsync(options, "outage", ct).ConfigureAwait(false) ?? throw new InvalidOperationException("no database");
        await DurableLedger.EnsureCreatedAsync(options.Backend, cs).ConfigureAwait(false);
        var (runStore, runtime) = StoreFactory.Create(options.Backend, cs);
        var clock = Stopwatch.StartNew();
        await using var set = await ReplicaSet.StartAsync(options, "outage", cs, replicas).ConfigureAwait(false);

        var rng = new Random(options.Seed);
        var triggered = 0;
        var signals = new List<Task<bool>>();
        DateTimeOffset? outageMinute = null;
        for (var outage = 1; outage <= Outages; outage++)
        {
            var waiting = await ParkAsync(set, runtime, signalFlow, outage, signalsPerOutage, ct).ConfigureAwait(false);
            if (outage == 2)
            {
                // This one covers a cron tick: the database is gone at the full minute.
                var second = DateTimeOffset.UtcNow.TimeOfDay.TotalSeconds % 60;
                await Task.Delay(TimeSpan.FromSeconds((115 - second) % 60), ct).ConfigureAwait(false);
            }

            var round = outage;
            var answers = await Task.WhenAll(Enumerable.Range(0, runsPerOutage).Select(i => TriggerAsync(set, flow, $"outage-{round}-{i}", ct))).ConfigureAwait(false);
            triggered += answers.Count(a => a is not null);
            await Task.Delay(rng.Next(100, 900), ct).ConfigureAwait(false);
            signals.AddRange(waiting.Select(runId => SignalAsync(set, runId, TimeSpan.FromMilliseconds(rng.Next(0, 400)), ct)));
            await Task.Delay(rng.Next(0, 100), ct).ConfigureAwait(false);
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

        var cutting = Databases.CutConnectionsAsync(options, cs, OutageLength, new Random(options.Seed), ct);
        var flapping = new List<Guid?>();
        while (!cutting.IsCompleted)
        {
            var wave = flapping.Count;
            flapping.AddRange(await Task.WhenAll(Enumerable.Range(0, Math.Max(1, runsPerOutage / 8)).Select(i => TriggerAsync(set, flow, $"cut-{wave}-{i}", ct))).ConfigureAwait(false));
            await Task.Delay(200, ct).ConfigureAwait(false);
        }

        var cuts = await cutting.ConfigureAwait(false);
        triggered += flapping.Count(a => a is not null);
        Console.WriteLine(Inv($"    connections cut {cuts} times until {clock.Elapsed.TotalSeconds:0.0} s, {flapping.Count} runs triggered meanwhile"));

        var back = DateTimeOffset.UtcNow;
        var sinceBack = Stopwatch.StartNew();
        var running = await SettleAsync(runStore, [flow.Id, signalFlow.Id], clock, ct).ConfigureAwait(false);
        var settledAfter = sinceBack.Elapsed;

        // The schedule: the minute that began during the second outage and the first two full minutes after the last one must
        // each have their run; the first of them starts late.
        var firstMinute = new DateTimeOffset(back.UtcDateTime.AddSeconds(-back.Second).AddTicks(-(back.Ticks % TimeSpan.TicksPerSecond)), TimeSpan.Zero).AddMinutes(1);
        var checkAt = firstMinute.AddMinutes(1).AddSeconds(25);
        if (checkAt > DateTimeOffset.UtcNow)
        {
            await Task.Delay(checkAt - DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        }

        var unanswered = (await Task.WhenAll(signals).ConfigureAwait(false)).Count(isAnswered => !isAnswered);
        var signalled = (await runStore.GetRunsPageAsync(signalFlow.Id, null, 0, 10_000, null).ConfigureAwait(false)).Runs;
        var asleep = signalled.Count(r => r.Status == "Running");
        var runs = (await runStore.GetRunsPageAsync(flow.Id, null, 0, 10_000, null).ConfigureAwait(false)).Runs;

        // Nothing in the flow can fail, so the run that a caller was told of has to end well: also when the caller sent the request again, and heard that it is a duplicate.
        var endedWell = runs.Where(r => r.Status == "Succeeded").Select(r => r.Id).ToHashSet();
        var known = runs.Select(r => r.Id).ToHashSet();
        var ghosts = flapping.OfType<Guid>().Count(id => !known.Contains(id));
        var lost = flapping.OfType<Guid>().Count(id => known.Contains(id) && !endedWell.Contains(id));
        var cronRuns = (await runStore.GetRunsPageAsync(cronFlow.Id, null, 0, 1_000, null).ConfigureAwait(false)).Runs;
        for (var since = Stopwatch.StartNew(); cronRuns.Any(r => r.Status == "Running") && since.Elapsed < Quiet;)
        {
            // The schedule goes on, so a run of it can have begun a moment ago. Only one that stays open is stuck.
            await Task.Delay(1_000, ct).ConfigureAwait(false);
            var seen = cronRuns.Select(r => r.Id).ToHashSet();
            cronRuns = (await runStore.GetRunsPageAsync(cronFlow.Id, null, 0, 1_000, null).ConfigureAwait(false)).Runs.Where(r => seen.Contains(r.Id)).ToList();
        }

        var statuses = runs.GroupBy(r => r.Status).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var stuck = new List<string>();
        foreach (var run in runs.Concat(signalled).Where(r => r.Status == "Running").Take(8))
        {
            var steps = await runtime.GetStepStatusesAsync(run.Id).ConfigureAwait(false);
            stuck.Add(Inv($"{run.Id}: {string.Join(" ", steps.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}={s.Value}"))}"));
        }

        var (failed, closed) = await ReadFailuresAsync(runStore, runtime, runs.Concat(signalled).Concat(cronRuns)).ConfigureAwait(false);
        var cronStuck = cronRuns.Count(r => r.Status == "Running");
        var repeated = cronRuns.Where(r => r.BackgroundJobId is not null).GroupBy(r => r.BackgroundJobId).Where(g => g.Count(r => r.Status == "Succeeded") > 1).ToList();
        var missedMinutes = Enumerable.Range(0, 2).Select(m => firstMinute.AddMinutes(m)).Concat(outageMinute is { } during ? [during] : []).Where(m => !cronRuns.Any(r => CronMinute(r) == m)).ToList();
        result.Metrics["runStatuses"] = statuses;
        result.Metrics["stuckRuns"] = stuck;
        result.Metrics["failedRuns"] = failed;
        result.Metrics["runsClosedWithTheirTrigger"] = closed;
        result.Metrics["connectionCuts"] = cuts;
        result.Metrics["runsWithoutARecord"] = ghosts;
        result.Metrics["runsThatDidNotEndWell"] = lost;
        result.Metrics["signalRunStatuses"] = signalled.GroupBy(r => r.Status).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        result.Metrics["cronMinuteDuringOutage"] = outageMinute;
        result.Metrics["settledAfterSeconds"] = settledAfter.TotalSeconds;
        result.Metrics["cronRuns"] = cronRuns.OrderBy(r => r.StartedAt).Select(r => Inv($"{r.StartedAt:HH:mm:ss} {r.Status} {r.BackgroundJobId}")).ToList();

        result.Line("## Store outage");
        result.Line();
        result.Line(Inv($"{triggered} runs on {replicas} replicas; the database was gone {Outages} times for {OutageLength.TotalSeconds:0} s, and then its connections were cut {cuts} times while {flapping.Count} of the runs were triggered. No replica was restarted."));
        result.Line();
        result.Line("| Run status after settle | Runs |");
        result.Line("|---|---:|");
        foreach (var (status, count) in statuses.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            result.Line(Inv($"| {status} | {count} |"));
        }

        result.Line();
        result.Line(Inv($"The last run ended {settledAfter.TotalSeconds:0} s after the last cut. {closed} runs were closed because their trigger failed; the caller sent it again."));
        result.Line();
        result.Line(Inv($"{signals.Count} signals were sent as the database went, each until it was answered: {string.Join(", ", signalled.GroupBy(r => r.Status).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => Inv($"{g.Count()} runs {g.Key}")))}."));
        result.Line();
        foreach (var line in stuck)
        {
            result.Line(Inv($"- stuck: `{line}`"));
        }

        foreach (var line in failed.Take(8))
        {
            result.Line(Inv($"- failed: `{line}`"));
        }

        result.Line(Inv($"Cron runs: {string.Join(", ", cronRuns.OrderBy(r => r.StartedAt).Select(r => Inv($"{r.StartedAt:HH:mm:ss} {r.Status}")))}"));
        await set.ReportWorkersAsync(result, errorsExpected: true).ConfigureAwait(false);

        result.Check("no run left Running", running == 0, Inv($"{running} of {runs.Count + signalled.Count} without progress for {Quiet.TotalSeconds:0} s"));
        result.Check("every signal is answered, and wakes its run", unanswered == 0 && asleep == 0 && signals.Count == Outages * signalsPerOutage, Inv($"{unanswered} unanswered, {asleep} runs asleep, {signals.Count} of {Outages * signalsPerOutage} sent"));
        result.Check("no step failed because the database did", failed.Count == 0, Inv($"{failed.Count} runs failed"));
        result.Check("every trigger that was answered has done its work", ghosts + lost == 0 && flapping.Count > 0, Inv($"of {flapping.Count} runs, {ghosts} do not exist and {lost} did nothing or failed"));
        result.Check("every triggered run exists", runs.Count >= triggered, Inv($"{runs.Count} of {triggered}"));
        result.Check("no cron run left Running", cronStuck == 0, Inv($"{cronStuck} of {cronRuns.Count}"));
        result.Check("the cron schedule fires for the minute of the outage and goes on afterwards", missedMinutes.Count == 0, Inv($"no run at {string.Join(", ", missedMinutes.Select(m => m.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)))}"));
        result.Check("no cron tick completed two runs", repeated.Count == 0, Inv($"{repeated.Count}"));
    }

    /// <summary>Waits until no run of these flows is Running any more, or none has ended for <see cref="Quiet"/>.</summary>
    /// <returns>How many are still Running.</returns>
    private static async Task<int> SettleAsync(IFlowRunStore runStore, Guid[] flowIds, Stopwatch clock, CancellationToken ct)
    {
        var lastProgress = Stopwatch.GetTimestamp();
        var last = -1;
        while (true)
        {
            var running = 0;
            foreach (var flowId in flowIds)
            {
                running += (await runStore.GetRunsPageAsync(flowId, "Running", 0, 1, null).ConfigureAwait(false)).TotalCount;
            }

            if (running != last)
            {
                last = running;
                lastProgress = Stopwatch.GetTimestamp();
                Console.WriteLine(Inv($"    outage: {running} running at {clock.Elapsed.TotalSeconds:0.0} s"));
            }

            if (running == 0 || Stopwatch.GetElapsedTime(lastProgress) > Quiet)
            {
                return running;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }
    }

    /// <summary>Tells the runs with a step that failed from those that were only closed.</summary>
    /// <remarks>A run of a trigger that failed is closed as Failed, too, or as Cancelled. It has no step that failed, and the caller has got another one.</remarks>
    /// <returns>A line for each run with a failed step, and the number of the others.</returns>
    private static async Task<(List<string> Failed, int Closed)> ReadFailuresAsync(IFlowRunStore runStore, IFlowRunRuntimeStore runtime, IEnumerable<FlowRunRecord> runs)
    {
        var failed = new List<string>();
        var closed = 0;
        foreach (var run in runs.Where(r => r.Status is "Failed" or "Cancelled"))
        {
            var steps = await runtime.GetStepStatusesAsync(run.Id).ConfigureAwait(false);
            if (steps.FirstOrDefault(s => s.Value == StepStatus.Failed).Key is not { } key)
            {
                closed++;
                continue;
            }

            var reason = (await runStore.GetStepAsync(run.Id, key).ConfigureAwait(false))?.ErrorMessage;
            failed.Add(Inv($"{run.Id}: {key}: {reason?.Split('\n')[0].Trim()}"));
        }

        return (failed, closed);
    }

    /// <summary>Triggers runs and waits until they sleep, so that the signal finds them.</summary>
    private static async Task<List<Guid>> ParkAsync(ReplicaSet set, IFlowRunRuntimeStore runtime, StressFlow flow, int outage, int count, CancellationToken ct)
    {
        var answers = await Task.WhenAll(Enumerable.Range(0, count).Select(i => TriggerAsync(set, flow, $"signal-{outage}-{i}", ct))).ConfigureAwait(false);
        var runs = answers.OfType<Guid>().ToList();
        var parked = new List<Guid>();
        for (var since = Stopwatch.StartNew(); parked.Count < runs.Count && since.Elapsed < TimeSpan.FromSeconds(60);)
        {
            await Task.Delay(500, ct).ConfigureAwait(false);
            parked.Clear();
            try
            {
                foreach (var runId in runs)
                {
                    if ((await runtime.GetStepStatusesAsync(runId).ConfigureAwait(false)).TryGetValue("wait", out var status) && status == StepStatus.Pending)
                    {
                        parked.Add(runId);
                    }
                }
            }
            catch (DbException)
            {
                // The server is still busy with everybody who comes back after the last outage.
            }
        }

        return parked;
    }

    /// <summary>Triggers a run, again and again while the replicas recover from the last outage. The idempotency key keeps it one run.</summary>
    private static async Task<Guid?> TriggerAsync(ReplicaSet set, StressFlow flow, string requestId, CancellationToken ct)
    {
        for (var since = Stopwatch.StartNew(); since.Elapsed < TimeSpan.FromSeconds(60);)
        {
            if (await set.TriggerAsync(flow, requestId).ConfigureAwait(false) is { } runId)
            {
                return runId;
            }

            await Task.Delay(Pause, ct).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>Sends the signal to a run, again and again while nobody answers. "Already delivered" and "the run is over" are answers.</summary>
    private static async Task<bool> SignalAsync(ReplicaSet set, Guid runId, TimeSpan after, CancellationToken ct)
    {
        await Task.Delay(after, ct).ConfigureAwait(false);
        for (var since = Stopwatch.StartNew(); since.Elapsed < TimeSpan.FromMinutes(3);)
        {
            var (status, _) = await set.PostAsync($"flows/api/runs/{runId}/signals/{StressFlows.SignalName}", "{}").ConfigureAwait(false);
            if (status is HttpStatusCode.OK or HttpStatusCode.Conflict or HttpStatusCode.BadRequest)
            {
                return true;
            }

            await Task.Delay(Pause, ct).ConfigureAwait(false);
        }

        return false;
    }
}
