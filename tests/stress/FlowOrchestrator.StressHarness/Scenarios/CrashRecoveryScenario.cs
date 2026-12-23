using System.Diagnostics;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.StressHarness.Cli;
using FlowOrchestrator.StressHarness.Hosting;
using FlowOrchestrator.StressHarness.Instrumentation;
using FlowOrchestrator.StressHarness.Replicas;
using FlowOrchestrator.StressHarness.Reporting;
using static FlowOrchestrator.StressHarness.Scenarios.ScenarioSupport;

namespace FlowOrchestrator.StressHarness.Scenarios;

/// <summary>
/// N worker processes (Hangfire runtime, SQL Server storage) run a 5-step flow whose steps each
/// sleep 20–150 ms, while the coordinator kills random replicas hard (<c>Process.Kill</c>, no
/// graceful shutdown) and restarts them. Reports counts — stuck runs, re-executions after a crash,
/// true duplicate executions, time to recovery — not pass/fail. Before step leases (RFC C1) it exposed
/// the claim-without-lease defect; with leases a killed worker's claim expires and is taken over, so the
/// numbers to read are stuck = 0, never re-executed = 0 and the kill-to-re-execution time.
/// </summary>
internal sealed class CrashRecoveryScenario : IScenario
{
    /// <inheritdoc/>
    public string Name => "crash-recovery";

    /// <inheritdoc/>
    public async Task RunAsync(HarnessOptions options, ScenarioResult result, CancellationToken ct)
    {
        if (options.Backend == Backend.InMemory || options.Runtime == RuntimeKind.InMemory)
        {
            result.Skipped = "Needs a shared backend (sqlserver / postgresql) and a shared runtime (hangfire / servicebus): the InMemory runtime cannot redeliver a dead replica's work.";
            return;
        }

        var replicas = Math.Max(2, options.Replicas == 1 ? 3 : options.Replicas);
        var runs = options.ScenarioRuns ?? 300;
        var invisibility = options.HangfireInvisibility ?? TimeSpan.FromSeconds(60);
        var effective = WithInvisibility(options, invisibility);
        var driveSeconds = Math.Max(20, options.Duration?.TotalSeconds ?? 40);
        var flow = WorkerFlows.Crash();

        result.Parameters["replicas"] = replicas;
        result.Parameters["runs"] = runs;
        result.Parameters["kills"] = options.Kills;
        result.Parameters["driveSeconds"] = driveSeconds;
        result.Parameters["flow"] = "w1 → w2 → w3 → w4 → w5, each Work step sleeps 20–150 ms";
        result.Parameters["hangfireInvisibilityTimeout"] = $"{invisibility.TotalSeconds:0} s (Hangfire.SqlServer default 5 min, Hangfire.PostgreSql 30 min; n/a for Service Bus, whose lock duration comes from the entity)";

        var cs = await Databases.CreateFreshAsync(options, "crash", ct).ConfigureAwait(false) ?? throw new InvalidOperationException("no database");
        await DurableLedger.EnsureCreatedAsync(options.Backend, cs).ConfigureAwait(false);
        var (runStore, runtime) = StoreFactory.Create(options.Backend, cs);

        var clock = Stopwatch.StartNew();
        await using var set = await ReplicaSet.StartAsync(effective, "crash", cs, replicas).ConfigureAwait(false);
        Console.WriteLine(Inv($"    crash: {replicas} replicas ready at {clock.Elapsed.TotalSeconds:0.0} s"));

        // ── Drive: runs spread evenly over driveSeconds; kills spread over the same window ──
        var runIds = new System.Collections.Concurrent.ConcurrentBag<Guid>();
        var requestOf = new System.Collections.Concurrent.ConcurrentDictionary<Guid, string>();
        var triggerFailures = 0;
        var kills = new List<KillRecord>();
        var rng = new Random(options.Seed);

        var drive = Task.Run(async () =>
        {
            var interval = TimeSpan.FromSeconds(driveSeconds / runs);
            var tasks = new List<Task>();
            var start = Stopwatch.GetTimestamp();
            for (var i = 0; i < runs; i++)
            {
                var due = start + (long)(interval.TotalSeconds * i * Stopwatch.Frequency);
                var wait = due - Stopwatch.GetTimestamp();
                if (wait > 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds((double)wait / Stopwatch.Frequency), ct).ConfigureAwait(false);
                }

                var id = $"crash-{i}";
                tasks.Add(Task.Run(async () =>
                {
                    if (await set.TriggerAsync(flow, id).ConfigureAwait(false) is { } runId)
                    {
                        runIds.Add(runId);
                        requestOf[runId] = id;
                    }
                    else
                    {
                        Interlocked.Increment(ref triggerFailures);
                    }
                }, ct));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }, ct);

        var chaos = Task.Run(async () =>
        {
            var spacing = driveSeconds / (options.Kills + 1);
            for (var k = 0; k < options.Kills; k++)
            {
                await Task.Delay(TimeSpan.FromSeconds(spacing * (0.6 + (0.8 * rng.NextDouble()))), ct).ConfigureAwait(false);
                var alive = set.AliveIds();
                if (alive.Count <= 1)
                {
                    continue;
                }

                var victim = alive[rng.Next(alive.Count)];
                var at = await DurableLedger.ServerUtcNowAsync(options.Backend, cs).ConfigureAwait(false);
                var pid = set.Kill(victim);
                lock (kills)
                {
                    kills.Add(new KillRecord(victim, pid, at));
                }

                Console.WriteLine(Inv($"    crash: killed replica {victim} (pid {pid}) at {clock.Elapsed.TotalSeconds:0.0} s"));
                await Task.Delay(TimeSpan.FromSeconds(1 + (2 * rng.NextDouble())), ct).ConfigureAwait(false);
                await set.StartReplicaAsync(victim).ConfigureAwait(false);
                Console.WriteLine(Inv($"    crash: restarted replica {victim} at {clock.Elapsed.TotalSeconds:0.0} s"));
            }
        }, ct);

        await Task.WhenAll(drive, chaos).ConfigureAwait(false);
        var driveDone = Stopwatch.GetTimestamp();
        Console.WriteLine(Inv($"    crash: drive + chaos done at {clock.Elapsed.TotalSeconds:0.0} s; {runIds.Count} runs triggered"));

        // ── Settle: until nothing is Running, or no run has finished for the quiet period ──
        // A measurement settle on observed progress, not an assertion timer. The quiet period must exceed
        // the slowest recovery path: a redelivered Hangfire job only becomes visible again after the
        // invisibility timeout, and a step whose worker was killed is recovered once its lease expires
        // (StepLeaseDuration 60 s) and the lease sweep (every 30 s) re-dispatches it, plus the runtime's
        // redelivery. Hence max(invisibility + 60 s, MinQuiet).
        var quiet = invisibility + TimeSpan.FromSeconds(60) > MinQuiet ? invisibility + TimeSpan.FromSeconds(60) : MinQuiet;
        result.Parameters["quietPeriod"] = Inv($"{quiet.TotalSeconds:0} s (max(invisibility + 60 s, {MinQuiet.TotalSeconds:0} s): above lease 60 s + sweep 30 s + redelivery)");
        var lastProgress = Stopwatch.GetTimestamp();
        var lastTerminal = -1;
        var deadline = Stopwatch.GetTimestamp() + (long)(Math.Max(options.SettleTimeout.TotalSeconds, quiet.TotalSeconds * 2) * Stopwatch.Frequency);
        int running;
        while (true)
        {
            running = (await runStore.GetRunsPageAsync(flow.Id, "Running", 0, 1, null).ConfigureAwait(false)).TotalCount;
            var terminal = runIds.Count - running;
            if (terminal != lastTerminal)
            {
                lastTerminal = terminal;
                lastProgress = Stopwatch.GetTimestamp();
                Console.WriteLine(Inv($"    crash: {running} running at {clock.Elapsed.TotalSeconds:0.0} s"));
            }

            if (running == 0 || Stopwatch.GetElapsedTime(lastProgress) > quiet || Stopwatch.GetTimestamp() > deadline)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }

        // ── Client re-delivery of lost runs ──
        // A trigger killed between registering its idempotency key and creating its run leaves the key pointing
        // at a run that never exists; the client's immediate retry (SendAsync moves to another replica) is
        // answered "duplicate" of it, because the reservation is younger than IdempotencyReservationTimeout
        // (30 s by default). The 2.0 takeover only helps a re-delivery that arrives after that timeout, so the
        // harness re-sends each lost request once, with the same Idempotency-Key, at least ReDeliveryDelay after
        // the drive ended, and reports what the re-delivery got. The first-answer "missing" count stays reported.
        var redeliveries = new List<string>();
        var lostBefore = 0;
        var lostAfter = 0;
        foreach (var runId in runIds)
        {
            if (await runStore.GetRunAsync(runId).ConfigureAwait(false) is not null)
            {
                continue;
            }

            lostBefore++;
            var sinceDrive = Stopwatch.GetElapsedTime(driveDone);
            if (sinceDrive < ReDeliveryDelay)
            {
                await Task.Delay(ReDeliveryDelay - sinceDrive, ct).ConfigureAwait(false);
            }

            var requestId = requestOf.GetValueOrDefault(runId) ?? "?";
            var newRunId = await set.TriggerAsync(flow, requestId).ConfigureAwait(false);
            var final = "no answer";
            if (newRunId is { } nr && nr != runId)
            {
                var waitUntil = Stopwatch.GetTimestamp() + (long)(240 * Stopwatch.Frequency);
                while (true)
                {
                    var rerun = await runStore.GetRunAsync(nr).ConfigureAwait(false);
                    final = rerun?.Status ?? "missing";
                    if (final is not ("Running" or "missing") || Stopwatch.GetTimestamp() > waitUntil)
                    {
                        break;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                }
            }
            else if (newRunId == runId)
            {
                final = "answered duplicate of the lost run again (no takeover)";
            }

            if (final != "Succeeded")
            {
                lostAfter++;
            }

            redeliveries.Add(Inv($"{requestId}: lost run {runId} → re-delivery got {(newRunId?.ToString() ?? "null")}, final {final}"));
        }

        // ── Analyse ──
        var ledger = await DurableLedger.ReadAllAsync(options.Backend, cs).ConfigureAwait(false);
        var killedPids = kills.ToDictionary(k => k.Pid);
        var byKey = ledger.GroupBy(r => (r.RunId, r.StepKey)).ToDictionary(g => g.Key, g => g.ToList());

        var interruptedThenReexecuted = 0;
        var trueDuplicates = new List<string>();
        var rerunAfterKilledHandlerEnd = new List<string>();
        var interruptedNeverRerun = 0;
        var ttr = new LatencyRecorder();
        foreach (var ((runId, key), rows) in byKey)
        {
            var starts = rows.Where(r => r.Phase == "start").ToList();
            var ends = rows.Where(r => r.Phase == "end").ToList();
            if (starts.Count > 1)
            {
                // Every start before the last must have been interrupted by a kill of its own process;
                // a start whose execution reached its end row and was then started again is a true duplicate.
                var firstEnd = ends.FirstOrDefault();
                if (firstEnd is not null && starts.Any(s => s.Id > firstEnd.Id))
                {
                    // The handler reached its end row, then the step ran again. Re-executing a step whose
                    // completion was never recorded (its process was killed between handler end and
                    // RecordStepComplete, so the store still had it Running) is the at-least-once contract;
                    // re-executing a step the store had already completed is a true duplicate. The store decides:
                    // the step's first attempt row has a CompletedAt only when that completion was recorded.
                    // Reported apart, never merged.
                    var rerun = starts.First(s => s.Id > firstEnd.Id);
                    var detail = await runStore.GetRunDetailAsync(runId).ConfigureAwait(false);
                    var attempts = detail?.Steps?.FirstOrDefault(st => st.StepKey == key)?.Attempts?.OrderBy(a => a.Attempt).ToList();
                    var firstAttemptCompleted = attempts is { Count: > 0 } && attempts[0].CompletedAt is not null;
                    if (attempts is { Count: > 1 } && !firstAttemptCompleted)
                    {
                        var killNote = killedPids.TryGetValue(firstEnd.Pid, out var endKill)
                            ? Inv($"handler end on killed pid {firstEnd.Pid}, re-run {(rerun.At - endKill.AtUtc).TotalSeconds:0.0} s after the kill")
                            : Inv($"handler end on pid {firstEnd.Pid} (not a killed pid)");
                        rerunAfterKilledHandlerEnd.Add(Inv($"{runId}/{key}: {killNote}; store attempt 1 = {attempts[0].Status}, never completed"));
                        if (endKill is not null)
                        {
                            ttr.Add((rerun.At - endKill.AtUtc).TotalSeconds);
                        }
                    }
                    else
                    {
                        trueDuplicates.Add(Inv($"{runId}/{key}: {starts.Count} starts, first end at row {firstEnd.Id} (pid {firstEnd.Pid}), store attempts={attempts?.Count ?? 0}, attempt 1 completed={firstAttemptCompleted}"));
                    }
                }
                else
                {
                    interruptedThenReexecuted++;
                    if (killedPids.TryGetValue(starts[0].Pid, out var kill))
                    {
                        ttr.Add((starts[1].At - kill.AtUtc).TotalSeconds);
                    }
                }
            }
            else if (starts.Count == 1 && ends.Count == 0 && killedPids.ContainsKey(starts[0].Pid))
            {
                interruptedNeverRerun++;
            }
        }

        var statusCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var stuckClasses = new Dictionary<string, int>(StringComparer.Ordinal);
        var stuckExamples = new List<string>();
        foreach (var runId in runIds)
        {
            var run = await runStore.GetRunAsync(runId).ConfigureAwait(false);
            var status = run?.Status ?? "missing";
            statusCounts[status] = statusCounts.GetValueOrDefault(status) + 1;
            if (status != "Running")
            {
                continue;
            }

            var (cls, detail) = await ClassifyStuckAsync(runStore, runtime, byKey, killedPids, runId).ConfigureAwait(false);
            stuckClasses[cls] = stuckClasses.GetValueOrDefault(cls) + 1;
            if (stuckExamples.Count < 8)
            {
                stuckExamples.Add(Inv($"{runId}: {detail}"));
            }
        }

        var executionsByReplica = ledger.Where(r => r.Phase == "start").GroupBy(r => r.Replica).OrderBy(g => g.Key).ToDictionary(g => g.Key, g => g.Count());
        var recovery = ttr.Summarize("s");

        result.Metrics["runStatuses"] = statusCounts;
        result.Metrics["stuckRunClasses"] = stuckClasses;
        result.Metrics["stuckRunExamples"] = stuckExamples;
        result.Metrics["kills"] = kills;
        result.Metrics["triggerFailures"] = triggerFailures;
        result.Metrics["lostRunsAtFirstAnswer"] = lostBefore;
        result.Metrics["lostRunsAfterOneReDelivery"] = lostAfter;
        result.Metrics["reDeliveries"] = redeliveries;
        result.Metrics["stepsInterruptedThenReexecuted"] = interruptedThenReexecuted;
        result.Metrics["stepsInterruptedNeverReexecuted"] = interruptedNeverRerun;
        result.Metrics["trueDuplicateExecutions"] = trueDuplicates;
        result.Metrics["rerunAfterHandlerEndOnKilledReplica"] = rerunAfterKilledHandlerEnd;
        result.Metrics["timeToReexecutionSeconds"] = recovery;
        result.Metrics["handlerStartsByReplica"] = executionsByReplica;

        result.Line("## Crash recovery");
        result.Line();
        result.Line(Inv($"{runIds.Count} runs triggered over {driveSeconds:0} s across {replicas} replicas; {kills.Count} hard kills (each followed by a restart 1–3 s later); {triggerFailures} trigger(s) no replica accepted."));
        result.Line();
        result.Line("| Run status after settle | Runs |");
        result.Line("|---|---:|");
        foreach (var (s, n) in statusCounts.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            result.Line(Inv($"| {s} | {n} |"));
        }

        result.Line();
        result.Line(Inv($"Lost runs (the trigger's answer named a run that was never created): **{lostBefore}** at the first answer; **{lostAfter}** after one client re-delivery with the same Idempotency-Key, sent at least {ReDeliveryDelay.TotalSeconds:0} s after the drive (past the 30 s IdempotencyReservationTimeout)."));
        foreach (var r in redeliveries)
        {
            result.Line(Inv($"- re-delivery: `{r}`"));
        }

        result.Line();
        result.Line("| Step-level outcome of an execution interrupted by a kill | Count |");
        result.Line("|---|---:|");
        result.Line(Inv($"| re-executed after the crash (recovered) | {interruptedThenReexecuted} |"));
        result.Line(Inv($"| **never re-executed** | **{interruptedNeverRerun}** |"));
        result.Line(Inv($"| handler had ended but its completion was never recorded (store attempt 1 not completed), re-executed (at-least-once) | {rerunAfterKilledHandlerEnd.Count} |"));
        result.Line(Inv($"| true duplicate (ran again after it had completed) | {trueDuplicates.Count} |"));
        result.Line();
        foreach (var d in trueDuplicates.Take(8))
        {
            result.Line(Inv($"- true duplicate: `{d}`"));
        }

        foreach (var d in rerunAfterKilledHandlerEnd.Take(8))
        {
            result.Line(Inv($"- at-least-once re-run: `{d}`"));
        }

        result.Line();
        result.Line(Inv($"Time from kill to re-execution of an interrupted step (p50 / p95 / p99 / max): {recovery.Brief()} (both re-execution rows above). Expected bound: step lease 60 s + lease sweep up to 30 s + the runtime's redelivery (Hangfire invisibility {invisibility.TotalSeconds:0} s here)."));
        if (stuckClasses.Count > 0)
        {
            result.Line();
            result.Line("| Why a run is still Running | Runs |");
            result.Line("|---|---:|");
            foreach (var (c, n) in stuckClasses.OrderByDescending(kv => kv.Value))
            {
                result.Line(Inv($"| {c} | {n} |"));
            }

            result.Line();
            foreach (var e in stuckExamples)
            {
                result.Line(Inv($"- `{e}`"));
            }
        }

        result.Line();
        result.Line("Handler starts by replica: " + string.Join(", ", executionsByReplica.Select(kv => Inv($"r{kv.Key}={kv.Value}"))));
        await set.ReportWorkersAsync(result).ConfigureAwait(false);

        result.Check("no run left Running", statusCounts.GetValueOrDefault("Running") == 0, Inv($"{statusCounts.GetValueOrDefault("Running")} of {runIds.Count} after a {quiet.TotalSeconds:0} s quiet period"));
        result.Check("every interrupted step ran again", interruptedNeverRerun == 0, Inv($"{interruptedNeverRerun} never did"));
        result.Check("no step ran again after its completion was recorded", trueDuplicates.Count == 0, Inv($"{trueDuplicates.Count}"));
        result.Check("no run lost after the client re-delivers once", lostAfter == 0, Inv($"{lostAfter} ({lostBefore} at the first answer)"));

        result.Observations.Add(Inv($"Counts: {statusCounts.GetValueOrDefault("Running")} of {runIds.Count} runs stuck in Running after a {quiet.TotalSeconds:0} s quiet period; {interruptedNeverRerun} interrupted step executions never re-ran; {trueDuplicates.Count} true duplicates; {rerunAfterKilledHandlerEnd.Count} at-least-once re-runs of a handler that ended on a killed replica."));
    }

    private static async Task<(string Class, string Detail)> ClassifyStuckAsync(
        IFlowRunStore runStore, IFlowRunRuntimeStore runtime, Dictionary<(Guid, string), List<LedgerRow>> ledger,
        Dictionary<int, KillRecord> kills, Guid runId)
    {
        var statuses = await runtime.GetStepStatusesAsync(runId).ConfigureAwait(false);
        foreach (var (key, status) in statuses.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (status is not (StepStatus.Running or StepStatus.Pending))
            {
                continue;
            }

            var claimed = await runtime.IsStepClaimedAsync(runId, key).ConfigureAwait(false);
            ledger.TryGetValue((runId, key), out var rows);
            var lastStart = rows?.LastOrDefault(r => r.Phase == "start");
            var ended = rows?.Any(r => r.Phase == "end" && (lastStart is null || r.Id > lastStart.Id)) == true;
            var killedPid = lastStart is not null && kills.ContainsKey(lastStart.Pid);
            if (claimed && lastStart is null)
            {
                return ("C1: step claimed, handler never started, claim still held after the quiet period (claimer died between claim and handler; lease not taken over)", Inv($"{key}={status}, claimed, no ledger start"));
            }

            if (claimed && killedPid && !ended)
            {
                return ("C1: step claimed by a replica killed mid-handler, claim still held after the quiet period (lease not taken over)", Inv($"{key}={status}, claimed, last start on killed pid {lastStart!.Pid}"));
            }

            if (ended)
            {
                return ("handler finished but completion never recorded (killed between handler end and RecordStepComplete)", Inv($"{key}={status}, ledger end present"));
            }

            return ("step Running without a matching killed execution", Inv($"{key}={status}, claimed={claimed}, starts={rows?.Count(r => r.Phase == "start") ?? 0}"));
        }

        // Every recorded step is terminal, yet the run is Running: a successor was never dispatched or its job was lost.
        var flow = WorkerFlows.Crash();
        foreach (var key in flow.Manifest.Steps.Keys)
        {
            if (statuses.ContainsKey(key))
            {
                continue;
            }

            var dispatched = await runStore.IsStepDispatchedAsync(runId, key).ConfigureAwait(false);
            var claimed = await runtime.IsStepClaimedAsync(runId, key).ConfigureAwait(false);
            return (dispatched
                    ? claimed ? "C1: successor claimed but never started, claim still held after the quiet period (claimer died between claim and RecordStepStart; lease not taken over)" : "successor dispatched but its job never ran"
                    : "successor never dispatched (killed between completion and continuation)",
                Inv($"next={key}, dispatched={dispatched}, claimed={claimed}, statuses={statuses.Count}"));
        }

        return ("all steps terminal but run not completed (killed before CompleteRun)", Inv($"statuses={statuses.Count}"));
    }

    /// <summary>Delay after the drive before a lost request is re-delivered: past the 30 s default IdempotencyReservationTimeout.</summary>
    private static readonly TimeSpan ReDeliveryDelay = TimeSpan.FromSeconds(35);

    /// <summary>Floor of the settle quiet period: above lease (60 s) + sweep interval (30 s) + redelivery.</summary>
    private static readonly TimeSpan MinQuiet = TimeSpan.FromSeconds(180);

    private static HarnessOptions WithInvisibility(HarnessOptions options, TimeSpan invisibility)
        => options.HangfireInvisibility is null ? options.With(hangfireInvisibility: invisibility) : options;

    /// <summary>One hard kill.</summary>
    /// <param name="Replica">Replica number.</param>
    /// <param name="Pid">Killed process id.</param>
    /// <param name="AtUtc">Database server time at the kill.</param>
    internal sealed record KillRecord(int Replica, int Pid, DateTime AtUtc);
}
