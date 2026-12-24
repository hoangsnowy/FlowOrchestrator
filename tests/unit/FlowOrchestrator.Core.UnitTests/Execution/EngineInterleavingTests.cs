using System.Collections.Concurrent;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using FlowOrchestrator.Testing.Shared;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// Drives the engine through thousands of seeded interleavings of concurrent workers, deploys, retries, polls and cancels,
/// and checks what must hold in every one of them: no run is left open with nothing to do, no step runs twice, and a loop
/// stays within its <c>ConcurrencyLimit</c>.
/// </summary>
/// <remarks>
/// <para>
/// A failure names its seed, and the seed replays it exactly (except in the <c>RealThreads</c> tests): set
/// <c>FO_SEED_START</c> to it and <c>FO_SEED_PERCENT</c> to 0, and <c>FO_TRACE</c> to a path to see every store call
/// (<see cref="InterleavingSim.Trace"/>).
/// </para>
/// <para>
/// The file is linked into two projects. The unit suite runs a tenth of the seeds, the regression suite all of them. To search
/// further, for example before a release, set <c>FO_SEED_START</c> to a fresh number and <c>FO_SEED_PERCENT</c> to 1000 or more.
/// </para>
/// </remarks>
public sealed class EngineInterleavingTests
{
#if FULL_INTERLEAVING_SEARCH
    private const int DefaultSeedPercent = 100;
#else
    private const int DefaultSeedPercent = 10;
#endif

    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000aa");

    private static IFlowDefinition Version(string version, int limit, int items, StepCollection body)
    {
        var loop = Loop(limit, body, "s1");
        loop.ForEach = Enumerable.Range(0, items).Cast<object?>().ToList();
        return Flow(FlowId, version, new StepCollection { ["s1"] = Work(), ["each"] = loop, ["s4"] = Work("each") });
    }

    /// <summary>
    /// Iterations with a step queued or executing. A queued step that already has a terminal row is left out: it is a
    /// duplicate delivery that the execution claim turns away.
    /// </summary>
    private static IReadOnlyList<int> ActiveIterations(InterleavingSim sim, Guid runId)
    {
        var active = sim.ActiveKeys.Where(k => k.StartsWith("each.", StringComparison.Ordinal)).ToList();
        if (active.Count < 2)
        {
            return [.. active.Select(IterationOf)];
        }

        var statuses = sim.Statuses(runId);
        return [.. active.Where(k => !statuses.TryGetValue(k, out var st) || st is StepStatus.Running or StepStatus.Pending).Select(IterationOf).Distinct().Order()];

        static int IterationOf(string key) => int.Parse(key.Split('.')[1]);
    }

    /// <summary>No deploy at all: an operator retries a failed step of an earlier iteration while the loop goes on.</summary>
    [Fact]
    public async Task UnchangedLoop_RetryOfAnEarlierIteration_DoesNotStartAnotherIteration()
    {
        // Arrange - limit 1; iteration 0 failed in b, so the loop went on; iteration 1 ran a and has b queued.
        var sim = new InterleavingSim(seed: 0, yieldInStores: false)
        {
            Outcome = (key, number) => key == "each.0.b" && number == 1 ? StepStatus.Failed : StepStatus.Succeeded
        };
        await sim.StartReplicaAsync(0, Version("1", limit: 1, items: 4, new StepCollection { ["a"] = Work(), ["b"] = Work("a") }), recover: false);
        var runId = sim.Trigger(0);
        foreach (var key in new[] { "s1", "each", "each.0.a", "each.0.b", "each.1.a" })
        {
            sim.RunAlone(0, key);
        }

        Assert.Equal(["each.1.b"], sim.QueuedKeys);

        // Act
        sim.Retry(0, runId, "each.0.b");
        sim.RunAlone(0, "each.0.b");

        // Assert - iteration 1 still holds the only slot.
        Assert.Equal(["each.1.b"], sim.QueuedKeys);
    }

    /// <summary>No deploy, no retry: only workers finishing steps of one loop at the same time.</summary>
    [Theory]
    [InlineData("parallel", 2, 400)]
    [InlineData("parallel", 4, 400)]
    [InlineData("joined", 3, 400)]
    [InlineData("linear", 4, 400)]
    [InlineData("random", 4, 1500)]
    public async Task UnchangedLoop_ConcurrentWorkers_KeepsTheLimit_RunsEachStepOnce_AndFinishes(string shape, int workers, int seeds)
    {
        // Arrange
        var failures = new List<string>();
        foreach (var seed in Seeds(seeds))
        {
            var sim = new InterleavingSim(seed);
            var limit = sim.Random.Next(1, 4);
            var items = sim.Random.Next(2, 9);
            var body = shape switch
            {
                "parallel" => new StepCollection { ["a"] = Work(), ["b"] = Work() },
                "joined" => new StepCollection { ["a"] = Work(), ["b"] = Work(), ["c"] = Work(), ["j"] = Work("a", "b", "c") },
                "linear" => new StepCollection { ["a"] = Work(), ["b"] = Work("a"), ["c"] = Work("b") },
                _ => RandomBody(sim.Random, ["a", "b", "c", "d"], nested: true)
            };
            var over = 0;

            // Act
            await sim.StartReplicaAsync(0, Version("1", limit, items, body), recover: false);
            var runId = sim.Trigger(0);
            sim.Observe = s => over = Math.Max(over, ActiveIterations(s, runId).Count);
            sim.Drain(workers, fifo: sim.Random.Next(2) == 0);

            // Assert
            var twice = sim.Executions.GroupBy(e => e.Key).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            if (over > limit || twice.Count > 0 || sim.Violations.Count > 0 || sim.RunStatus(runId) == "Running")
            {
                failures.Add($"seed {seed}: limit {limit}, items {items}, peak {over}, {sim.RunStatus(runId)}, twice [{string.Join(",", twice)}], {string.Join(";", sim.Violations)}");
            }
        }

        Report(failures, seeds);
    }

    /// <summary>
    /// The store and the queue fail now and then while several workers finish steps. A failed message is delivered again, and
    /// once the store is back every run must end without a restart, within the limit, and with no step repeated that had
    /// recorded its outcome.
    /// </summary>
    [Theory]
    [InlineData(1, 0.01, 800)]
    [InlineData(3, 0.01, 1500)]
    [InlineData(3, 0.05, 1500)]
    public async Task UnchangedLoop_CallsFailNowAndThen_TheRunStillEnds_WithinTheLimit(int workers, double faultRate, int seeds)
    {
        // Arrange
        var failures = new List<string>();
        foreach (var seed in Seeds(seeds))
        {
            var sim = new InterleavingSim(seed, faultRate: faultRate);
            var limit = sim.Random.Next(1, 4);
            var items = sim.Random.Next(1, 6);
            var body = RandomBody(sim.Random, ["a", "b", "c", "d"], nested: true);
            sim.Outcome = Failing(seed);
            var over = 0;

            // Act
            await sim.StartReplicaAsync(0, Version("1", limit, items, body), recover: false);
            var runId = sim.Trigger(0);
            sim.Observe = s => over = Math.Max(over, ActiveIterations(s, runId).Count);
            sim.Drain(workers);
            sim.RecoverWithoutRestart(0, workers);

            // Assert
            var repeated = sim.Executions.GroupBy(e => e.Key).Where(g => g.Count() > 1 + sim.Faults.GetValueOrDefault(g.Key)).Select(g => g.Key).ToList();
            if (over > limit || repeated.Count > 0 || sim.Violations.Count > 0 || sim.RunStatus(runId) == "Running")
            {
                var open = string.Join(",", sim.Statuses(runId).Where(s => s.Value is StepStatus.Running or StepStatus.Pending).Select(s => s.Key));
                failures.Add($"seed {seed}: limit {limit}, items {items}, body {string.Join("; ", body.Select(s => $"{s.Key}<-{string.Join(",", s.Value.RunAfter.Keys)}"))}, peak {over}, {sim.RunStatus(runId)} open [{open}], repeated [{string.Join(",", repeated)}], {string.Join(";", sim.Violations)}");
            }
        }

        Report(failures, seeds);
    }

    /// <summary>The same on real threads: at most <c>limit</c> iterations may be between their first and their last step.</summary>
    [Theory]
    [InlineData(1, 8, false)]
    [InlineData(1, 8, true)]
    [InlineData(4, 8, false)]
    [InlineData(4, 8, true)]
    public async Task UnchangedLoop_RealThreads_KeepsTheConcurrencyLimit(int limit, int workers, bool linear)
    {
        // Arrange
        const int items = 40;
        var runs = Scaled(150);
        var over = 0;
        var worst = 0;
        for (var run = 0; run < runs; run++)
        {
            var steps = FrontierFlows.Loop(items, limit).Manifest.Steps;
            if (!linear)
            {
                ((LoopStepMetadata)steps["loop"]).Steps["c1"] = new StepMetadata { Type = "Echo" };
            }

            var flow = FrontierFlows.Flow(steps);
            var left = new ConcurrentDictionary<int, int>();
            var open = 0;
            var peak = 0;
            ValueTask<IStepResult> Execute(IStepInstance step)
            {
                if (step.Key == "loop")
                {
                    return new ValueTask<IStepResult>(linear
                        ? FrontierFlows.ParkedLoop(flow, "loop", items, limit, "c0")
                        : FrontierFlows.ParkedLoop(flow, "loop", items, limit, "c0", "c1"));
                }

                if (step.Key.StartsWith("loop.", StringComparison.Ordinal))
                {
                    var index = int.Parse(step.Key.Split('.')[1]);
                    if (left.TryAdd(index, 2))
                    {
                        InterlockedMax(ref peak, Interlocked.Increment(ref open));
                    }

                    if (left.AddOrUpdate(index, 0, static (_, n) => n - 1) == 0)
                    {
                        Interlocked.Decrement(ref open);
                    }
                }

                return new ValueTask<IStepResult>(FrontierFlows.Succeeded(step.Key));
            }

            var store = new InMemoryFlowRunStore();
            var rig = new StoreEngineRig(flow, store, store, store, new InMemoryOutputsRepository(), Execute);

            // Act
            var runId = await rig.TriggerAsync();
            await rig.DrainAsync(workers);

            // Assert
            Assert.Equal("Succeeded", await rig.RunStatusAsync(runId));
            Assert.All(rig.Dispatches, d => Assert.Equal(1, d.Value));
            over += peak > limit ? 1 : 0;
            worst = Math.Max(worst, peak);
        }

        Assert.True(over == 0, $"{over} of {runs} runs went past ConcurrencyLimit {limit}; highest number of open iterations: {worst}.");

        static void InterlockedMax(ref int target, int value)
        {
            var seen = Volatile.Read(ref target);
            while (seen < value)
            {
                var prior = Interlocked.CompareExchange(ref target, value, seen);
                if (prior == seen)
                {
                    break;
                }

                seen = prior;
            }
        }
    }

    /// <summary>
    /// One to three deploys in a row (forward or a rollback) under concurrent workers, with the old replicas working
    /// on for a while. Once everything is quiet no run may be left Running and no step may have run twice.
    /// </summary>
    [Theory]
    [InlineData("old replicas stop", false, 3000)]
    [InlineData("old replicas stay", false, 2000)]
    [InlineData("old replicas stop", true, 2000)]
    [InlineData("old replicas stay", true, 1500)]
    public async Task ChangedLoop_DeploysInARow_ConcurrentWorkers_NeverStrandsTheRun(string mode, bool nested, int seeds)
    {
        // Arrange
        var failures = new List<string>();
        foreach (var seed in Seeds(seeds))
        {
            var sim = new InterleavingSim(seed);
            var random = sim.Random;
            var workers = random.Next(1, 5);
            var items = random.Next(1, 7);
            var versions = RandomVersions(random, items, nested, sameLimit: false);
            sim.Outcome = Failing(seed);
            var log = new List<string>();

            // Act
            await sim.StartReplicaAsync(0, versions[0], recover: false);
            var runId = sim.Trigger(0);
            for (var v = 1; v < versions.Count; v++)
            {
                Advance(sim, workers, random.Next(0, 250));
                var recover = random.Next(2) == 0;
                log.Add($"v{v}@{sim.Executions.Count}{(recover ? "+recovery" : string.Empty)}");
                await sim.StartReplicaAsync(v, versions[v], recover);
                Advance(sim, workers, random.Next(0, 150));
                if (mode == "old replicas stop")
                {
                    sim.StopReplica(v - 1);
                }
            }

            sim.Drain(workers);

            // Assert
            Check(sim, runId, failures, $"seed {seed}: workers {workers}, items {items}, {string.Join(" ", log)}");
        }

        Report(failures, seeds);
    }

    /// <summary>
    /// The old replicas stop, their steps in progress finish, then the next version works alone, without a recovery pass:
    /// every step of the last body must have a row in every iteration, and the limit must hold, also while calls fail and messages
    /// come back.
    /// </summary>
    [Theory]
    [InlineData("coverage", false, 0, 2500)]
    [InlineData("coverage", true, 0, 1500)]
    [InlineData("limit", false, 0, 2500)]
    [InlineData("limit", false, 0.02, 2500)]
    public async Task ChangedLoop_LastVersionAlone_CoversEveryIteration_WithinTheLimit(string check, bool nested, double faultRate, int seeds)
    {
        // Arrange
        var failures = new List<string>();
        foreach (var seed in Seeds(seeds))
        {
            var sim = new InterleavingSim(seed, faultRate: faultRate)
            {
                NeverFails = [nameof(IFlowRunRuntimeStore.TryClaimStepAsync), nameof(IFlowRunRuntimeStore.ReleaseStepClaimAsync)],
                TraceSuffix = $".{check}.{nested}.{faultRate:0.00}"
            };
            var random = sim.Random;
            var workers = random.Next(1, 5);
            var items = random.Next(2, 9);
            var versions = RandomVersions(random, items, nested, sameLimit: true);
            var limit = ((LoopStepMetadata)versions[0].Manifest.Steps["each"]).ConcurrencyLimit;
            sim.Outcome = Failing(seed);
            var over = 0;

            // Act
            await sim.StartReplicaAsync(0, versions[0], recover: false);
            var runId = sim.Trigger(0);
            for (var v = 1; v < versions.Count; v++)
            {
                Advance(sim, workers, random.Next(0, 300));
                sim.StopReplica(v - 1);
                sim.Drain(workers);
                await sim.StartReplicaAsync(v, versions[v], recover: false);
            }

            var loopOpen = sim.Statuses(runId).TryGetValue("each", out var status) && status == StepStatus.Running;
            sim.Observe = s => over = Math.Max(over, ActiveIterations(s, runId).Count);
            sim.Drain(workers);

            // Assert
            var picture = $"seed {seed}: workers {workers}, limit {limit}, items {items}, bodies {string.Join(" => ", versions.Select(Describe))}";
            if (check == "limit")
            {
                // Exact for a limit of 1. With more, two workers that end one iteration together can both resume another
                // while a third iteration is between two steps, so a changed loop may be one over for a moment. One more when a
                // message comes back after a failure at such a moment: were it to hold back, nobody might start the next iteration.
                if (loopOpen && over > limit + (limit == 1 ? 0 : 1) + (faultRate > 0 ? 1 : 0))
                {
                    failures.Add($"{picture}, peak {over}");
                }

                continue;
            }

            Check(sim, runId, failures, picture);
            if (loopOpen)
            {
                var statuses = sim.Statuses(runId);
                var missing = Enumerable.Range(0, items)
                    .SelectMany(i => ((LoopStepMetadata)versions[^1].Manifest.Steps["each"]).Steps.Keys.Select(k => $"each.{i}.{k}"))
                    .Where(k => !statuses.ContainsKey(k)).ToList();
                if (missing.Count > 0)
                {
                    failures.Add($"{picture}: no row for {string.Join(",", missing)}");
                }
            }
        }

        Report(failures, seeds);
    }

    /// <summary>
    /// The same deploys while the store and the queue fail now and then: once the store is back the last version, alone, must
    /// bring every run to its end.
    /// </summary>
    /// <remarks>
    /// Without a restart, except for one fault: a worker claims a step to skip it, and neither the skip nor the release of the
    /// claim can be written. A deploy, or an operator's retry of the step before it, that makes the step due instead of skipped
    /// leaves it claimed by nobody, which only the recovery of the next start can tell from work in progress. <paramref name="claimsFail"/> adds that fault and one restart.
    /// </remarks>
    [Theory]
    [InlineData(0.01, false, 1500)]
    [InlineData(0.05, false, 1500)]
    [InlineData(0.05, true, 1500)]
    public async Task ChangedLoop_CallsFailNowAndThen_TheRunStillEnds(double faultRate, bool claimsFail, int seeds)
    {
        // Arrange
        var failures = new List<string>();
        foreach (var seed in Seeds(seeds))
        {
            var sim = new InterleavingSim(seed, faultRate: faultRate) 
            {
                NeverFails = claimsFail ? [] : [nameof(IFlowRunRuntimeStore.TryClaimStepAsync), nameof(IFlowRunRuntimeStore.ReleaseStepClaimAsync)],
                TraceSuffix = $".{faultRate:0.00}.{claimsFail}"
            };
            var random = sim.Random;
            var workers = random.Next(1, 5);
            var items = random.Next(2, 7);
            var versions = RandomVersions(random, items, nested: true, sameLimit: true);
            sim.Outcome = Failing(seed);

            // Act
            await sim.StartReplicaAsync(0, versions[0], recover: false);
            var runId = sim.Trigger(0);
            for (var v = 1; v < versions.Count; v++)
            {
                Advance(sim, workers, random.Next(0, 300));
                sim.StopReplica(v - 1);
                sim.Drain(workers);
                await sim.StartReplicaAsync(v, versions[v], recover: false);
            }

            sim.Drain(workers);
            sim.RecoverWithoutRestart(versions.Count - 1, workers);
            if (claimsFail)
            {
                await sim.StartReplicaAsync(versions.Count, versions[^1], recover: true);
                sim.RecoverWithoutRestart(versions.Count, workers);
            }

            // Assert
            if (sim.Violations.Count > 0 || sim.RunStatus(runId) == "Running")
            {
                var open = string.Join(",", sim.Statuses(runId).Where(s => s.Value is StepStatus.Running or StepStatus.Pending).Select(s => s.Key));
                failures.Add($"seed {seed}: workers {workers}, items {items}, bodies {string.Join(" => ", versions.Select(Describe))}, {sim.RunStatus(runId)} open [{open}], {string.Join(";", sim.Violations)}");
            }
        }

        Report(failures, seeds);
    }

    /// <summary>
    /// v2 adds an error branch and a last step: <c>onError</c> runs when <c>a</c> failed (it did not, so it is skipped) and
    /// <c>finish</c> runs after both. The limit is 1 and only v2 works, without recovery.
    /// </summary>
    [Fact]
    public async Task ErrorBranchAndLastStepAdded_IterationsFinishedBefore_AreResumedWithinTheLimit()
    {
        // Arrange - v1 finished four of eight iterations; the fifth is queued.
        var sim = new InterleavingSim(seed: 0, yieldInStores: false);
        await sim.StartReplicaAsync(0, Version("1", limit: 1, items: 8, new StepCollection { ["a"] = Work() }), recover: false);
        var runId = sim.Trigger(0);
        foreach (var key in new[] { "s1", "each", "each.0.a", "each.1.a", "each.2.a", "each.3.a" })
        {
            sim.RunAlone(0, key);
        }

        var onError = Work("a");
        onError.RunAfter["a"] = [StepStatus.Failed];
        var finish = Work("a", "onError");
        finish.RunAfter["onError"] = [StepStatus.Succeeded, StepStatus.Skipped];
        await sim.StartReplicaAsync(0, Version("2", limit: 1, items: 8, new StepCollection { ["a"] = Work(), ["onError"] = onError, ["finish"] = finish }), recover: false);

        // Act
        var peak = 0;
        while (sim.QueuedKeys.Count > 0)
        {
            peak = Math.Max(peak, ActiveIterations(sim, runId).Count);
            sim.RunAlone(0, sim.QueuedKeys[0]);
        }

        // Assert
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Equal(1, peak);
    }

    /// <summary>v2 puts a new first step in front of the body. The limit is 2 and only v2 works, without recovery.</summary>
    [Fact]
    public async Task NewFirstStep_IterationsFinishedBefore_AreResumedWithinTheLimit()
    {
        // Arrange - v1 finished four of eight iterations; iterations 4 and 5 are queued.
        var sim = new InterleavingSim(seed: 0, yieldInStores: false);
        await sim.StartReplicaAsync(0, Version("1", limit: 2, items: 8, new StepCollection { ["a"] = Work() }), recover: false);
        var runId = sim.Trigger(0);
        foreach (var key in new[] { "s1", "each", "each.0.a", "each.1.a", "each.2.a", "each.3.a" })
        {
            sim.RunAlone(0, key);
        }

        await sim.StartReplicaAsync(0, Version("2", limit: 2, items: 8, new StepCollection { ["first"] = Work(), ["a"] = Work("first") }), recover: false);

        // Act
        var peak = 0;
        while (sim.QueuedKeys.Count > 0)
        {
            peak = Math.Max(peak, ActiveIterations(sim, runId).Count);
            sim.RunAlone(0, sim.QueuedKeys[0]);
        }

        // Assert
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.InRange(peak, 1, 2);
    }

    /// <summary>The ordinary deploy: the host restarts with v2 and runs startup recovery.</summary>
    [Fact]
    public async Task StepAdded_HostRestartsWithRecovery_IterationsFinishedBefore_AreResumedWithinTheLimit()
    {
        // Arrange - v1 finished four of eight iterations one at a time; the fifth is queued.
        var sim = new InterleavingSim(seed: 0, yieldInStores: false);
        await sim.StartReplicaAsync(0, Version("1", limit: 1, items: 8, new StepCollection { ["a"] = Work() }), recover: false);
        var runId = sim.Trigger(0);
        foreach (var key in new[] { "s1", "each", "each.0.a", "each.1.a", "each.2.a", "each.3.a" })
        {
            sim.RunAlone(0, key);
        }

        // Act
        await sim.StartReplicaAsync(0, Version("2", limit: 1, items: 8, new StepCollection { ["a"] = Work(), ["n"] = Work() }), recover: true);

        // Assert
        Assert.Single(ActiveIterations(sim, runId));
    }

    /// <summary>No deploy: a cancel or a deadline that lands while a step in the middle of the loop body runs.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunTerminatedWhileABodyStepRuns_WithAnotherStepAfterIt_IsClosed(bool timeout)
    {
        // Arrange
        Guid runId = default;
        InterleavingSim sim = null!;
        sim = new InterleavingSim(seed: 0, yieldInStores: false)
        {
            Outcome = (key, _) =>
            {
                if (key == "each.0.a")
                {
                    if (timeout)
                    {
                        sim.Store.ExtendDeadlineAsync(runId, DateTimeOffset.UtcNow.AddSeconds(-1));
                    }
                    else
                    {
                        sim.Store.RequestCancelAsync(runId, "operator");
                    }
                }

                return StepStatus.Succeeded;
            }
        };
        await sim.StartReplicaAsync(0, Version("1", limit: 1, items: 3, new StepCollection { ["a"] = Work(), ["b"] = Work("a") }), recover: false);
        runId = sim.Trigger(0);
        sim.RunAlone(0, "s1");
        sim.RunAlone(0, "each");

        // Act - the step that is running finishes; then the periodic sweep runs, more than once.
        sim.RunAlone(0, "each.0.a");
        sim.Sweep(0);
        sim.Drain(workers: 1);
        sim.Sweep(0);
        sim.Drain(workers: 1);

        // Assert
        Assert.Empty(sim.QueuedKeys);
        Assert.Equal(timeout ? "TimedOut" : "Cancelled", sim.RunStatus(runId));
    }

    /// <summary>
    /// The body does not change and the queue is first in, first out. Only the first step of the last item fails, so that
    /// iteration is over early. The cost per iteration must not grow with the number of items.
    /// </summary>
    [Fact]
    public async Task UnchangedLoop_LastItemEndsEarly_CostPerIterationDoesNotGrowWithTheLoop()
    {
        // Arrange
        async Task<(double Calls, double Rows)> MeasureAsync(int items)
        {
            var last = $"each.{items - 1}.a";
            var sim = new InterleavingSim(seed: 0, yieldInStores: false) { Outcome = (key, _) => key == last ? StepStatus.Failed : StepStatus.Succeeded };
            await sim.StartReplicaAsync(0, Version("1", limit: items, items, new StepCollection { ["a"] = Work(), ["b"] = Work("a"), ["c"] = Work("b") }), recover: false);
            var runId = sim.Trigger(0);
            while (sim.QueuedKeys.Count > 0)
            {
                sim.RunIndexAlone(0, 0);
            }

            Assert.NotEqual("Running", sim.RunStatus(runId));
            return ((double)sim.Calls.Values.Sum() / items, (double)sim.Rows.Values.Sum() / items);
        }

        // Act
        var small = await MeasureAsync(100);
        var large = await MeasureAsync(1000);

        // Assert
        Assert.True(
            large.Calls < small.Calls * 1.5 && large.Rows < small.Rows * 1.5,
            $"store calls per iteration {small.Calls:F1} -> {large.Calls:F1}, status rows read per iteration {small.Rows:F1} -> {large.Rows:F1} (100 -> 1000 items)");
    }

    /// <summary>
    /// v2 adds a step whose When clause is false, while v1 has finished most iterations; from then on only v2 works, on
    /// real threads and without recovery.
    /// </summary>
    [Fact]
    public async Task SkippedStepAdded_RealThreads_NeverStrandsTheRun()
    {
        // Arrange
        var runs = Scaled(1000);
        const int items = 24;
        const int limit = 6;
        var stranded = 0;
        for (var run = 0; run < runs; run++)
        {
            var store = new InMemoryFlowRunStore();
            var outputs = new InMemoryOutputsRepository();
            var flow = FrontierFlows.Loop(items, limit);
            ValueTask<IStepResult> Execute(IStepInstance step) => new(step.Key == "loop" ? FrontierFlows.ParkedLoop(flow, "loop", items, limit, "c0") : FrontierFlows.Succeeded(step.Key));
            var v1 = new StoreEngineRig(flow, store, store, store, outputs, Execute);
            var steps = FrontierFlows.Loop(items, limit).Manifest.Steps;
            ((LoopStepMetadata)steps["loop"]).Steps["n"] = new StepMetadata
            {
                Type = "Echo",
                RunAfter = new RunAfterCollection { ["c0"] = new RunAfterCondition { Statuses = [StepStatus.Succeeded], When = "@triggerBody()?.order == 2" } }
            };
            var v2 = new StoreEngineRig(FrontierFlows.Flow(steps, flow.Id), store, store, store, outputs, Execute);
            var runId = await v1.TriggerAsync(new { order = 1 });
            await v1.RunOneAsync("loop");
            for (var i = 0; i < (items - limit) * 2; i++)
            {
                await v1.RunOneAsync(v1.PendingKeys[0]);
            }

            // Act
            v1.HandQueueTo(v2);
            await v2.DrainAsync(workers: 8);

            // Assert
            if (await v2.RunStatusAsync(runId) == "Running")
            {
                stranded++;
            }
        }

        Assert.True(stranded == 0, $"{stranded} of {runs} runs were left Running with nothing queued.");
    }

    /// <summary>No loop, no deploy: a failing step skips a chain while its error branch runs, on real threads.</summary>
    [Fact]
    public async Task SkipCascadeBesideAnErrorBranch_RealThreads_NeverStrandsTheRun()
    {
        // Arrange
        var runs = Scaled(3000);
        var stranded = 0;
        for (var run = 0; run < runs; run++)
        {
            var store = new InMemoryFlowRunStore();
            var steps = new StepCollection
            {
                ["a"] = new StepMetadata { Type = "Echo" },
                ["onError"] = new StepMetadata { Type = "Echo", RunAfter = new RunAfterCollection { ["a"] = [StepStatus.Failed] } }
            };
            for (var i = 0; i < 8; i++)
            {
                steps[$"b{i}"] = new StepMetadata { Type = "Echo", RunAfter = new RunAfterCollection { [i == 0 ? "a" : $"b{i - 1}"] = [StepStatus.Succeeded] } };
            }

            var rig = new StoreEngineRig(FrontierFlows.Flow(steps), store, store, store, new InMemoryOutputsRepository(), step => new ValueTask<IStepResult>(
                step.Key == "a" ? new StepResult { Key = "a", Status = StepStatus.Failed, FailedReason = "planned" } : FrontierFlows.Succeeded(step.Key)));

            // Act
            var runId = await rig.TriggerAsync();
            await rig.DrainAsync(workers: 4);

            // Assert
            if (await rig.RunStatusAsync(runId) == "Running")
            {
                stranded++;
            }
        }

        Assert.True(stranded == 0, $"{stranded} of {runs} runs were left Running although every step is over.");
    }

    /// <summary>A step asks for its successor to be delayed; another worker must not start that successor at once.</summary>
    [Fact]
    public async Task UnchangedLoop_DelayAskedForByAStep_IsKept()
    {
        // Arrange
        const int seeds = 1500;
        var failures = new List<string>();
        foreach (var seed in Seeds(seeds))
        {
            var sim = new InterleavingSim(seed) { DelayAfter = key => key.EndsWith(".a", StringComparison.Ordinal) ? TimeSpan.FromMinutes(5) : null };
            await sim.StartReplicaAsync(0, Version("1", limit: sim.Random.Next(1, 4), items: 5, new StepCollection { ["a"] = Work(), ["b"] = Work("a") }), recover: false);
            sim.Trigger(0);

            // Act
            sim.Drain(workers: 4);

            // Assert
            var early = sim.Delays.Where(d => d.Key.EndsWith(".b", StringComparison.Ordinal) && d.Delay != TimeSpan.FromMinutes(5)).Select(d => d.Key).ToList();
            var late = sim.Delays.Where(d => d.Key.EndsWith(".a", StringComparison.Ordinal) && d.Delay is not null).Select(d => d.Key).ToList();
            if (early.Count > 0 || late.Count > 0)
            {
                failures.Add($"seed {seed}: without its delay [{string.Join(",", early)}], delayed for another step [{string.Join(",", late)}]");
            }
        }

        Report(failures, seeds);
    }

    /// <summary>v2 empties the loop body while a run is inside the loop.</summary>
    [Fact]
    public async Task BodyEmptiedByADeploy_TheRunFinishes()
    {
        // Arrange
        var sim = new InterleavingSim(seed: 0, yieldInStores: false);
        await sim.StartReplicaAsync(0, Version("1", limit: 1, items: 3, new StepCollection { ["a"] = Work() }), recover: false);
        var runId = sim.Trigger(0);
        sim.RunAlone(0, "s1");
        sim.RunAlone(0, "each");

        // Act
        await sim.StartReplicaAsync(0, Version("2", limit: 1, items: 3, new StepCollection()), recover: true);
        sim.Drain(workers: 1);

        // Assert
        Assert.NotEqual("Running", sim.RunStatus(runId));
    }

    /// <summary>Random body change on real threads with leases on: no strand, no step twice.</summary>
    [Fact]
    public async Task ChangedLoop_RandomBodies_RealThreads_NeverStrandsTheRun_AndRunsNoStepTwice()
    {
        // Arrange
        const int runs = 1500;
        var failures = new List<string>();
        foreach (var seed in Seeds(runs))
        {
            var random = new Random(seed);
            var items = random.Next(2, 12);
            var limit = random.Next(1, 7);
            var versions = new List<StepCollection> { RandomBody(random, ["a", "b", "c"], nested: false), RandomBody(random, ["c", "a", "d", "b"], nested: false), RandomBody(random, ["d", "b", "a"], nested: false) };
            var store = new InMemoryFlowRunStore();
            var outputs = new InMemoryOutputsRepository();
            var executions = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
            var id = Guid.NewGuid();
            StoreEngineRig Rig(StepCollection body)
            {
                var steps = FrontierFlows.Loop(items, limit).Manifest.Steps;
                ((LoopStepMetadata)steps["loop"]).Steps = body;
                var entries = body.Where(b => b.Value.RunAfter.Count == 0).Select(b => b.Key).ToArray();
                var flow = FrontierFlows.Flow(steps, id);
                return new StoreEngineRig(flow, store, store, store, outputs, step =>
                {
                    executions.AddOrUpdate(step.Key, 1, static (_, n) => n + 1);
                    return new ValueTask<IStepResult>(step.Key == "loop" ? FrontierFlows.ParkedLoop(flow, "loop", items, limit, entries)
                        : (StableHash(step.Key) + seed) % 5 == 0 && step.Key != "done" ? new StepResult { Key = step.Key, Status = StepStatus.Failed, FailedReason = "planned" }
                        : FrontierFlows.Succeeded(step.Key));
                });
            }

            var rigs = versions.ConvertAll(Rig);

            // Act - each version runs a few steps alone, then the last one drains the rest on eight threads.
            var runId = await rigs[0].TriggerAsync(new { order = 1 });
            await rigs[0].RunOneAsync("loop");
            for (var v = 0; v < 2; v++)
            {
                for (var i = random.Next(0, 15); i > 0 && rigs[v].PendingKeys.Count > 0; i--)
                {
                    await rigs[v].RunOneAsync(rigs[v].PendingKeys[random.Next(rigs[v].PendingKeys.Count)]);
                }

                rigs[v].HandQueueTo(rigs[v + 1]);
            }

            await rigs[2].DrainAsync(workers: 8);

            // Assert
            var twice = executions.Where(e => e.Value > 1).Select(e => e.Key).ToList();
            var status = await rigs[2].RunStatusAsync(runId);
            if (status == "Running" || twice.Count > 0)
            {
                failures.Add($"seed {seed}: {status}, twice [{string.Join(",", twice)}], limit {limit}, items {items}, {string.Join(" => ", versions.Select(DescribeBody))}");
            }
        }

        Report(failures, runs);
    }

    /// <summary>Body changes, polling steps and retries of failed steps together.</summary>
    [Fact]
    public async Task ChangedLoop_WithRetriesAndPolls_NeverStrandsTheRun()
    {
        // Arrange
        const int seeds = 4000;
        var failures = new List<string>();
        foreach (var seed in Seeds(seeds))
        {
            var sim = new InterleavingSim(seed);
            var random = sim.Random;
            var items = random.Next(1, 7);
            var versions = RandomVersions(random, items, nested: true, sameLimit: false);
            var current = seed;
            sim.Outcome = (key, number) => !key.StartsWith("each.", StringComparison.Ordinal) ? StepStatus.Succeeded
                : (StableHash(key) + current) % 7 == 1 && number <= 2 ? StepStatus.Pending
                : (StableHash(key) + current) % 4 == 0 && number <= 1 ? StepStatus.Failed
                : StepStatus.Succeeded;

            // Act
            await sim.StartReplicaAsync(0, versions[0], recover: false);
            var runId = sim.Trigger(0);
            var version = 0;
            for (var i = 0; i < 100_000; i++)
            {
                if (version < versions.Count - 1 && random.Next(150) == 0)
                {
                    version++;
                    await sim.StartReplicaAsync(version, versions[version], recover: random.Next(2) == 0);
                    sim.StopReplica(version - 1);
                }

                if (random.Next(60) == 0)
                {
                    var known = versions[version].Manifest.Steps;
                    var failed = sim.Statuses(runId).Where(p => p.Value == StepStatus.Failed && known.FindStep(p.Key) is not null).Select(p => p.Key).Order(StringComparer.Ordinal).ToList();
                    if (failed.Count > 0)
                    {
                        sim.Retry(version, runId, failed[random.Next(failed.Count)]);
                    }
                }

                if (!sim.Step(workers: 4))
                {
                    break;
                }
            }

            sim.Drain(workers: 4);

            // Assert
            if (sim.RunStatus(runId) == "Running" || sim.Violations.Count > 0)
            {
                failures.Add($"seed {seed}: items {items}, version {version + 1} of {versions.Count}, {sim.RunStatus(runId)}, open [{Open(sim, runId)}], {string.Join(";", sim.Violations)}");
            }
        }

        Report(failures, seeds);
    }

    /// <summary>How often the error-branch flow strands when every store call takes a similar time.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public async Task SkipCascadeBesideAnErrorBranch_NeverStrandsTheRun(int skipped)
    {
        // Arrange
        const int seeds = 1000;
        var failures = new List<string>();
        foreach (var seed in Seeds(seeds))
        {
            var steps = new StepCollection { ["a"] = Work(), ["onError"] = Work("a") };
            steps["onError"].RunAfter["a"] = [StepStatus.Failed];
            for (var i = 0; i < skipped; i++)
            {
                steps[$"b{i}"] = Work(i == 0 ? "a" : $"b{i - 1}");
            }

            var sim = new InterleavingSim(seed) { Outcome = (key, _) => key == "a" ? StepStatus.Failed : StepStatus.Succeeded };
            await sim.StartReplicaAsync(0, Flow(FlowId, "1", steps), recover: false);
            var runId = sim.Trigger(0);

            // Act
            sim.Drain(workers: 2);

            // Assert
            Check(sim, runId, failures, $"seed {seed}");
        }

        Report(failures, seeds);
    }

    /// <summary>No loop at all: a random graph of single steps, some failing, under concurrent workers.</summary>
    [Fact]
    public async Task TopLevelGraph_ConcurrentWorkers_NeverStrandsTheRun()
    {
        // Arrange
        const int seeds = 8000;
        var failures = new List<string>();
        foreach (var seed in Seeds(seeds))
        {
            var sim = new InterleavingSim(seed);
            var steps = RandomBody(sim.Random, ["a", "b", "c", "d", "e", "f", "g"], nested: false);
            var current = seed;
            sim.Outcome = (key, _) => (StableHash(key) + current) % 4 == 0 ? StepStatus.Failed : StepStatus.Succeeded;

            // Act
            await sim.StartReplicaAsync(0, Flow(FlowId, "1", steps), recover: false);
            var runId = sim.Trigger(0);
            sim.Drain(workers: 3);

            // Assert
            Check(sim, runId, failures, $"seed {seed}: {DescribeBody(steps)}");
        }

        Report(failures, seeds);
    }

    /// <summary>
    /// No deploy, but everything an operator or a parked step can do: failing steps, polls, retries of failed steps at any
    /// time, and a cancel. Whatever happens, a quiet run must be closed.
    /// </summary>
    [Theory]
    [InlineData("retry", 4000)]
    [InlineData("cancel", 3000)]
    [InlineData("retry and cancel", 3000)]
    public async Task UnchangedLoop_RetriesPollsAndCancel_NeverStrandsTheRun(string mode, int seeds)
    {
        // Arrange
        var failures = new List<string>();
        foreach (var seed in Seeds(seeds))
        {
            var sim = new InterleavingSim(seed);
            var random = sim.Random;
            var limit = random.Next(1, 5);
            var items = random.Next(1, 7);
            var current = seed;
            sim.Outcome = (key, number) => !key.StartsWith("each.", StringComparison.Ordinal) ? StepStatus.Succeeded
                : (StableHash(key) + current) % 7 == 1 && number <= 2 ? StepStatus.Pending
                : (StableHash(key) + current) % 4 == 0 && number <= 1 ? StepStatus.Failed
                : StepStatus.Succeeded;
            var flow = Version("1", limit, items, RandomBody(random, ["a", "b", "c", "d"], nested: true));

            // Act
            await sim.StartReplicaAsync(0, flow, recover: false);
            var runId = sim.Trigger(0);
            var cancelAt = mode.Contains("cancel", StringComparison.Ordinal) ? random.Next(0, 300) : -1;
            for (var i = 0; i < 100_000; i++)
            {
                if (i == cancelAt)
                {
                    sim.Start(() => sim.Store.RequestCancelAsync(runId, "operator"));
                }

                if (mode.StartsWith("retry", StringComparison.Ordinal) && random.Next(60) == 0)
                {
                    var failed = sim.Statuses(runId).Where(p => p.Value == StepStatus.Failed).Select(p => p.Key).Order(StringComparer.Ordinal).ToList();
                    if (failed.Count > 0)
                    {
                        sim.Retry(0, runId, failed[random.Next(failed.Count)]);
                    }
                }

                if (!sim.Step(workers: 4))
                {
                    break;
                }
            }

            sim.Drain(workers: 4);
            if (cancelAt >= 0 && sim.RunStatus(runId) == "Running")
            {
                // The periodic sweep every host runs; it is what closes a cancelled run with nothing left to deliver.
                sim.Sweep(0);
                sim.Drain(workers: 4);
            }

            // Assert
            if (sim.RunStatus(runId) == "Running" || sim.Violations.Count > 0)
            {
                failures.Add($"seed {seed}: limit {limit}, items {items}, {sim.RunStatus(runId)}, open [{Open(sim, runId)}], {string.Join(";", sim.Violations)} {Describe(flow)}");
            }
        }

        Report(failures, seeds);
    }

    private static string Open(InterleavingSim sim, Guid runId)
        => string.Join(",", sim.Statuses(runId).Where(s => s.Value is StepStatus.Running or StepStatus.Pending).Select(s => $"{s.Key}={s.Value}"));

    private static string DescribeBody(StepCollection steps)
        => "{" + string.Join("; ", steps.Select(s =>
            $"{s.Key}{(s.Value is IScopedStep ? "(loop)" : string.Empty)}<-[{string.Join(",", s.Value.RunAfter.Select(r => $"{r.Key}:{string.Join("|", r.Value.Statuses ?? [])}{(r.Value.When is null ? "" : " when false")}"))}]")) + "}";

    private static string Describe(IFlowDefinition flow)
        => DescribeBody(((LoopStepMetadata)flow.Manifest.Steps["each"]).Steps);

    private static void Check(InterleavingSim sim, Guid runId, List<string> failures, string picture)
    {
        var twice = sim.Executions.GroupBy(e => e.Key).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (sim.RunStatus(runId) == "Running" || twice.Count > 0 || sim.Violations.Count > 0)
        {
            var open = sim.Statuses(runId).Where(s => s.Value is StepStatus.Running or StepStatus.Pending).Select(s => $"{s.Key}={s.Value}");
            failures.Add($"{picture}: {sim.RunStatus(runId)}, twice [{string.Join(",", twice)}], open [{string.Join(",", open)}], {string.Join(";", sim.Violations)}");
        }
    }

    private static Func<string, int, StepStatus> Failing(int seed)
        => (key, _) => key.StartsWith("each.", StringComparison.Ordinal) && (StableHash(key) + seed) % 5 == 0 ? StepStatus.Failed : StepStatus.Succeeded;

    private static int StableHash(string text)
    {
        var hash = 17;
        foreach (var c in text)
        {
            hash = ((hash * 31) + c) & 0xFFFFFF;
        }

        return hash;
    }

    private static List<IFlowDefinition> RandomVersions(Random random, int items, bool nested, bool sameLimit)
    {
        var count = random.Next(2, 5);
        var limit = random.Next(1, 5);
        var versions = new List<IFlowDefinition>();
        for (var v = 0; v < count; v++)
        {
            if (v == 2 && random.Next(2) == 0)
            {
                // A rollback: the first version's manifest again.
                versions.Add(Version("1", limit, items, ((LoopStepMetadata)versions[0].Manifest.Steps["each"]).Steps));
                break;
            }

            var names = random.Next(2) == 0 ? new[] { "a", "b", "c", "d" } : ["d", "c", "e", "a", "f"];
            versions.Add(Version($"{v + 1}", sameLimit ? limit : random.Next(1, 5), items, RandomBody(random, names, nested)));
        }

        return versions;
    }

    private static void Advance(InterleavingSim sim, int workers, int steps)
    {
        for (var i = 0; i < steps && sim.Step(workers); i++)
        {
        }
    }

    /// <summary>The seeds to run: <c>FO_SEED_PERCENT</c> percent of <paramref name="count"/> (at least one), from <c>FO_SEED_START</c> on.</summary>
    internal static IEnumerable<int> Seeds(int count) => Enumerable.Range(Setting("FO_SEED_START", 0), Scaled(count));

    private static int Scaled(int count) => Math.Max(1, (int)((long)count * Setting("FO_SEED_PERCENT", DefaultSeedPercent) / 100));

    private static int Setting(string name, int fallback)
        => int.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? value : fallback;

    internal static void Report(List<string> failures, int seeds)
        => Assert.True(failures.Count == 0, $"{failures.Count} of {Scaled(seeds)} failed.{Environment.NewLine}{string.Join(Environment.NewLine, failures.Take(8))}");

    /// <summary>A random non-empty acyclic body: failures-only edges, When clauses and, when asked, nested loops.</summary>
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
                    case 0:
                        step.RunAfter[first] = [StepStatus.Failed];
                        break;
                    case 1:
                        step.RunAfter[first] = [StepStatus.Succeeded, StepStatus.Failed, StepStatus.Skipped];
                        break;
                    case 2:
                        step.RunAfter[first] = new RunAfterCondition { Statuses = [StepStatus.Succeeded], When = "@triggerBody()?.order == 2" };
                        break;
                    case 3:
                        step.RunAfter[first] = [StepStatus.Skipped];
                        break;
                }
            }

            body[chosen[i]] = step;
        }

        return body;
    }
}
