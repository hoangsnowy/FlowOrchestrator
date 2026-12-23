using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// Seeded interleavings with duplicate deliveries injected at random moments, together with failing steps, polls, retries,
/// cancels, deploys and store failures: no run is left open, no recorded outcome is produced twice, and a run that is over
/// stays as it is.
/// </summary>
/// <remarks>Seeds as in <see cref="EngineInterleavingTests"/>; the regression suite runs all of them.</remarks>
public sealed class DuplicateDeliveryInterleavingTests
{
    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000bc");

    [Theory]
    [InlineData("plain", false, false)]
    [InlineData("plain", true, false)]
    [InlineData("retry", false, false)]
    [InlineData("cancel", false, false)]
    [InlineData("retry cancel", true, false)]
    [InlineData("plain", false, true)]
    [InlineData("retry", true, true)]
    [InlineData("cancel", false, true)]
    public async Task DuplicatesAtAnyMoment(string mode, bool faults, bool deploys)
    {
        // Arrange
        const int seeds = 1500;
        var failures = new List<string>();
        foreach (var seed in EngineInterleavingTests.Seeds(seeds))
        {
            var sim = new InterleavingSim(seed, faultRate: faults ? 0.02 : 1e-9)
            {
                // The one fault that needs a restart; see EngineInterleavingTests.ChangedLoop_CallsFailNowAndThen_TheRunStillEnds.
                NeverFails = [nameof(IFlowRunRuntimeStore.TryClaimStepAsync), nameof(IFlowRunRuntimeStore.ReleaseStepClaimAsync)],
                TraceSuffix = $".{mode}.{faults}.{deploys}"
            };
            var random = sim.Random;
            var workers = random.Next(1, 5);
            var limit = random.Next(1, 4);
            var items = random.Next(0, 6);
            var versions = new List<IFlowDefinition> { Version("1", limit, items, RandomBody(random, ["a", "b", "c", "d"], true)) };
            if (deploys)
            {
                versions.Add(Version("2", limit, items, RandomBody(random, ["d", "c", "e", "a", "f"], true)));
            }

            var ended = new HashSet<string>(StringComparer.Ordinal);
            var retried = new HashSet<string>(StringComparer.Ordinal);
            var again = new List<string>();
            sim.Outcome = (key, number) =>
            {
                var h = StableHash(key) + seed;
                var status = !key.StartsWith("each.", StringComparison.Ordinal) ? StepStatus.Succeeded
                    : h % 5 == 1 && number <= 2 ? StepStatus.Pending
                    : h % 4 == 0 && number <= 1 ? StepStatus.Failed
                    : StepStatus.Succeeded;
                if (status != StepStatus.Pending && !ended.Add(key))
                {
                    again.Add(key);
                }

                return status;
            };
            await sim.StartReplicaAsync(0, versions[0], recover: false);
            var runId = sim.Trigger(0);
            var over = 0;
            sim.Observe = s => over = Math.Max(over, Active(s, runId));
            var cancelAt = mode.Contains("cancel", StringComparison.Ordinal) ? random.Next(0, 400) : -1;
            var deployAt = deploys ? random.Next(0, 300) : -1;
            var keep = random.Next(2) == 0;
            var last = 0;

            // Act
            for (var i = 0; i < 50_000; i++)
            {
                if (i == cancelAt)
                {
                    sim.Start(() => sim.Store.RequestCancelAsync(runId, "operator"));
                }

                if (i == deployAt)
                {
                    await sim.StartReplicaAsync(1, versions[1], recover: random.Next(2) == 0);
                    last = 1;
                    if (!keep)
                    {
                        sim.StopReplica(0);
                    }
                }

                if (sim.Dispatches.Count > 0 && random.Next(25) == 0)
                {
                    sim.Redeliver(runId, sim.Dispatches[random.Next(sim.Dispatches.Count)], sameMessage: random.Next(2) == 0);
                }

                if (mode.Contains("retry", StringComparison.Ordinal) && random.Next(60) == 0)
                {
                    var known = versions[last].Manifest.Steps;
                    var failed = sim.Statuses(runId).Where(p => p.Value == StepStatus.Failed && known.FindStep(p.Key) is not null).Select(p => p.Key).Order(StringComparer.Ordinal).ToList();
                    if (failed.Count > 0)
                    {
                        var key = failed[random.Next(failed.Count)];
                        retried.Add(key);
                        ended.Remove(key);
                        sim.Retry(last, runId, key);
                    }
                }

                if (!sim.Step(workers))
                {
                    break;
                }
            }

            if (faults)
            {
                // A failed retry is the caller's to repeat; only the engine's own work must recover.
                sim.RecoverWithoutRestart(last, workers);
                sim.Violations.RemoveAll(v => v.StartsWith("operation", StringComparison.Ordinal));
            }
            else
            {
                sim.Drain(workers);
            }

            if (cancelAt >= 0 && sim.RunStatus(runId) == "Running")
            {
                sim.Sweep(last);
                sim.Drain(workers);
            }

            // Assert
            var status = sim.RunStatus(runId);
            var problems = new List<string>();
            if (status == "Running")
            {
                problems.Add("stuck");
            }

            if (!faults && again.Count(k => !retried.Contains(k)) > 0)
            {
                problems.Add($"executed again after its outcome [{string.Join(",", again)}]");
            }

            // Not after a cancel: a worker that read the run's state just before it can still queue an iteration, which is then
            // skipped without running a handler.
            if (!deploys && mode == "plain" && over > limit)
            {
                problems.Add($"{over} iterations active, limit {limit}");
            }

            problems.AddRange(sim.Violations);

            // A finished run is never changed. One that was closed over an open row is left out: a cancelled run whose worker
            // failed. So are retries: an operator's retry can reopen a run at the very moment it is being closed, and the retried
            // step then runs in a run that is over.
            if (status != "Running" && !mode.Contains("retry", StringComparison.Ordinal)
                && !sim.Statuses(runId).Values.Any(s => s is StepStatus.Running or StepStatus.Pending))
            {
                var before = Picture(sim, runId);
                var executions = sim.Executions.Count;
                foreach (var key in sim.Dispatches.Distinct(StringComparer.Ordinal).ToList())
                {
                    sim.Redeliver(runId, key);
                }

                sim.Drain(workers);
                var after = Picture(sim, runId);
                if (before != after || executions != sim.Executions.Count)
                {
                    problems.Add($"a duplicate changed the finished run: {executions} -> {sim.Executions.Count} executions; {before} => {after}");
                }
            }

            if (problems.Count > 0)
            {
                failures.Add($"seed {seed}: workers {workers}, limit {limit}, items {items}, {status}, open [{string.Join(",", sim.Statuses(runId).Where(s => s.Value is StepStatus.Running or StepStatus.Pending).Select(s => s.Key))}], {string.Join(" | ", problems)}; {string.Join(" => ", versions.Select(Describe))}");
            }
        }

        EngineInterleavingTests.Report(failures, seeds);
    }

    private static string Picture(InterleavingSim sim, Guid runId)
        => sim.RunStatus(runId) + " " + string.Join(" ", sim.Statuses(runId).OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}={s.Value}"));

    private static int Active(InterleavingSim sim, Guid runId)
    {
        var active = sim.ActiveKeys.Where(k => k.StartsWith("each.", StringComparison.Ordinal)).ToList();
        var statuses = sim.Statuses(runId);
        return active.Where(k => !statuses.TryGetValue(k, out var st) || st is StepStatus.Running or StepStatus.Pending)
            .Select(k => int.Parse(k.Split('.')[1])).Distinct().Count();
    }

    private static IFlowDefinition Version(string version, int limit, int items, StepCollection body)
    {
        var loop = Loop(limit, body, "s1");
        loop.ForEach = Enumerable.Range(0, items).Cast<object?>().ToList();
        return Flow(FlowId, version, new StepCollection { ["s1"] = Work(), ["each"] = loop, ["s4"] = Work("each") });
    }

    private static string Describe(IFlowDefinition flow) => DescribeBody(((LoopStepMetadata)flow.Manifest.Steps["each"]).Steps);

    private static string DescribeBody(StepCollection steps)
        => "{" + string.Join("; ", steps.Select(s =>
            $"{s.Key}{(s.Value is LoopStepMetadata l ? $"(loop {((System.Collections.ICollection)l.ForEach!).Count}/{l.ConcurrencyLimit}{DescribeBody(l.Steps)})" : string.Empty)}<-[{string.Join(",", s.Value.RunAfter.Select(r => $"{r.Key}:{string.Join("|", r.Value.Statuses ?? [])}{(r.Value.When is null ? "" : " when false")}"))}]")) + "}";

    private static int StableHash(string text)
    {
        var hash = 17;
        foreach (var c in text)
        {
            hash = ((hash * 31) + c) & 0xFFFFFF;
        }

        return hash;
    }

    private static StepCollection RandomBody(Random random, string[] names, bool nested)
    {
        var body = new StepCollection();
        var chosen = names.Where(_ => random.Next(3) > 0).DefaultIfEmpty(names[0]).ToList();
        for (var i = 0; i < chosen.Count; i++)
        {
            var after = chosen.Take(i).Where(_ => random.Next(2) == 0).ToArray();
            StepMetadata step;
            if (nested && random.Next(4) == 0)
            {
                var loop = Loop(random.Next(1, 3), RandomBody(random, ["x", "y"], nested: false), after);
                loop.ForEach = Enumerable.Range(0, random.Next(0, 4)).Cast<object?>().ToList();
                step = loop;
            }
            else
            {
                step = Work(after);
            }

            if (step.RunAfter.Count > 0)
            {
                var first = step.RunAfter.Keys.First();
                switch (random.Next(8))
                {
                    case 0: step.RunAfter[first] = [StepStatus.Failed]; break;
                    case 1: step.RunAfter[first] = [StepStatus.Succeeded, StepStatus.Failed, StepStatus.Skipped]; break;
                    case 2: step.RunAfter[first] = new RunAfterCondition { Statuses = [StepStatus.Succeeded], When = "@triggerBody()?.order == 2" }; break;
                    case 3: step.RunAfter[first] = [StepStatus.Skipped]; break;
                }
            }

            body[chosen[i]] = step;
        }

        return body;
    }
}
