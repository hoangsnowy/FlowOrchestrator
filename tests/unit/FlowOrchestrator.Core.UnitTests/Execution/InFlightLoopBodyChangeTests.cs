using FlowOrchestrator.Core.Abstractions;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// A deploy that adds a step to the body of a <c>ForEach</c> while a run is inside it must not strand the run.
/// </summary>
/// <remarks>
/// The new step has no row in the iterations that already started, and nothing that completes afterwards names it as
/// a dependent, so it was dispatched only by startup recovery. The loop waited for it: up to 2.0.1 such a run
/// stayed Running until the next restart of a host.
/// </remarks>
public sealed class InFlightLoopBodyChangeTests
{
    private const int SeedCount = 3_000;

    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-000000000003");

    private static IFlowDefinition V1(int limit) => Flow(FlowId, "1", Steps(limit, new StepCollection { ["a"] = Work(), ["b"] = Work("a") }));

    private static IFlowDefinition V2(string variant, int limit) => Flow(FlowId, "2", Steps(limit, variant switch
    {
        "new-entry" => new StepCollection { ["a"] = Work(), ["b"] = Work("a"), ["n"] = Work() },
        "new-entry-joined" => new StepCollection { ["a"] = Work(), ["n"] = Work(), ["b"] = Work("a", "n") },
        "append" => new StepCollection { ["a"] = Work(), ["b"] = Work("a"), ["n"] = Work("b") },
        "side-branch" => new StepCollection { ["a"] = Work(), ["b"] = Work("a"), ["n"] = Work("a") },
        "insert" => new StepCollection { ["a"] = Work(), ["n"] = Work("a"), ["b"] = Work("n") },
        "new-nested-loop" => new StepCollection { ["a"] = Work(), ["b"] = Work("a"), ["n"] = Loop(1, new StepCollection { ["x"] = Work() }) },
        _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, null)
    }));

    private static StepCollection Steps(int limit, StepCollection body) => new()
    {
        ["s1"] = Work(), ["each"] = Loop(limit, body, "s1"), ["s4"] = Work("each")
    };

    /// <summary>Every body change, at every point a deploy can find the loop, sequential and parallel.</summary>
    public static TheoryData<string, int, int, bool> Matrix()
    {
        var data = new TheoryData<string, int, int, bool>();
        foreach (var variant in new[] { "new-entry", "new-entry-joined", "append", "side-branch", "insert", "new-nested-loop" })
        {
            foreach (var limit in new[] { 1, 2 })
            {
                for (var stepsBefore = 0; stepsBefore <= 4; stepsBefore++)
                {
                    data.Add(variant, limit, stepsBefore, true);
                    data.Add(variant, limit, stepsBefore, false);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public async Task StepAddedToTheBody_WhileTheRunIsInside_RunsInEveryIteration_AndTheRunFinishes(
        string variant, int limit, int bodyStepsBeforeDeploy, bool recover)
    {
        // Arrange
        var harness = new ManifestDeployHarness();
        await harness.StartReplicaAsync(0, V1(limit));
        var runId = await EnterLoopAsync(harness, bodyStepsBeforeDeploy);

        // Act
        await harness.StartReplicaAsync(0, V2(variant, limit), recover);
        await harness.DrainOnAsync(replica: 0);

        // Assert
        await AssertFinishedAsync(harness, runId, variant);
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public async Task StepAddedToTheBody_OldReplicaKeepsWorkingAfterTheNewOneRecovered_TheRunFinishes(
        string variant, int limit, int bodyStepsOnOldReplica, bool recover)
    {
        // Arrange — a surge deploy: the new replica has started and recovered before the old one stops.
        var harness = new ManifestDeployHarness();
        await harness.StartReplicaAsync(0, V1(limit));
        var runId = await EnterLoopAsync(harness, bodySteps: 0);
        await harness.StartReplicaAsync(1, V2(variant, limit), recover);

        // Act — the old replica takes some of the loop's steps, then the new one takes the rest.
        for (var i = 0; i < bodyStepsOnOldReplica && harness.QueuedKeys.Count > 0; i++)
        {
            await harness.RunKeyOnAsync(0, harness.QueuedKeys[0]);
        }

        await harness.DrainOnAsync(replica: 1);

        // Assert
        await AssertFinishedAsync(harness, runId, variant);
    }

    [Theory]
    [InlineData(false, 2, 1, false)]
    [InlineData(true, 2, 1, false)]
    [InlineData(false, 40, 77, false)]
    [InlineData(true, 40, 77, false)]
    [InlineData(false, 40, 77, true)]
    [InlineData(true, 40, 77, true)]
    public async Task AddedStepThatMustNotRun_IsSkippedInTheStartedIterations_AndTheRunFinishes(
        bool falseWhen, int items, int bodyStepsBeforeDeploy, bool recoverWithNothingQueued)
    {
        // Arrange - n either needs a to have failed, or carries a When clause that is false for this run.
        var harness = new ManifestDeployHarness(losesQueuedStepsOnRestart: recoverWithNothingQueued);
        await harness.StartReplicaAsync(0, Version("1", limit: 1, items, new StepCollection { ["a"] = Work(), ["b"] = Work("a") }));
        var runId = await EnterLoopAsync(harness, bodyStepsBeforeDeploy);
        var added = Work();
        added.RunAfter = new RunAfterCollection
        {
            ["a"] = falseWhen
                ? new RunAfterCondition { Statuses = [StepStatus.Succeeded], When = "@triggerBody()?.order == 2" }
                : [StepStatus.Failed]
        };

        // Act
        await harness.StartReplicaAsync(0, Version("2", limit: 1, items, new StepCollection { ["a"] = Work(), ["b"] = Work("a"), ["n"] = added }), recover: recoverWithNothingQueued);
        if (recoverWithNothingQueued)
        {
            // Recovery alone has to record every skip it can see: all iterations but the ones not finished yet.
            var recovered = await harness.StepStatusesAsync(runId);
            Assert.All(Enumerable.Range(0, items - 2), index => Assert.Equal(nameof(StepStatus.Skipped), recovered[$"each.{index}.n"]));
        }

        await harness.DrainOnAsync(replica: 0);

        // Assert
        var statuses = await harness.StepStatusesAsync(runId);
        Assert.Equal(nameof(StepStatus.Succeeded), await harness.RunStatusAsync(runId));
        Assert.All(Enumerable.Range(0, items), index => Assert.Equal(nameof(StepStatus.Skipped), statuses[$"each.{index}.n"]));
        Assert.DoesNotContain(harness.Executions, e => e.StepKey.EndsWith(".n", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task StepAddedToANestedLoopBody_RunsInEveryIteration_AndTheRunFinishes(int innerStepsBeforeDeploy)
    {
        // Arrange
        static IFlowDefinition Nested(string version, StepCollection inner)
            => Flow(FlowId, version, Steps(1, new StepCollection { ["inner"] = Loop(2, inner) }));
        var harness = new ManifestDeployHarness();
        await harness.StartReplicaAsync(0, Nested("1", new StepCollection { ["a"] = Work() }));
        var runId = await EnterLoopAsync(harness, bodySteps: 1 + innerStepsBeforeDeploy);

        // Act
        await harness.StartReplicaAsync(0, Nested("2", new StepCollection { ["a"] = Work(), ["n"] = Work() }), recover: false);
        await harness.DrainOnAsync(replica: 0);

        // Assert
        Assert.Equal(nameof(StepStatus.Succeeded), await harness.RunStatusAsync(runId));
        Assert.Equal(4, harness.Executions.Count(e => e.StepKey.EndsWith(".n", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task IterationsFinishedByTheOldReplica_AreCompleted_WithinTheConcurrencyLimit(bool recover, bool losesQueue)
    {
        // Arrange - the old replica finishes four of eight iterations before the new one takes over.
        const int limit = 2;
        var harness = new ManifestDeployHarness(losesQueue);
        await harness.StartReplicaAsync(0, Version("1", limit, items: 8, new StepCollection { ["a"] = Work() }));
        var runId = await EnterLoopAsync(harness, bodySteps: 4);
        await harness.StartReplicaAsync(0, Version("2", limit, items: 8, new StepCollection { ["a"] = Work(), ["n"] = Work() }), recover);

        // Act
        var peak = 0;
        while (harness.QueuedKeys.Count > 0)
        {
            peak = Math.Max(peak, harness.QueuedKeys.Where(k => k.StartsWith("each.", StringComparison.Ordinal)).Select(k => k.Split('.')[1]).Distinct().Count());
            await harness.RunKeyOnAsync(0, harness.QueuedKeys[0]);
        }

        // Assert
        Assert.Equal(nameof(StepStatus.Succeeded), await harness.RunStatusAsync(runId));
        Assert.Equal(8, harness.Executions.Count(e => e.StepKey.EndsWith(".n", StringComparison.Ordinal)));
        Assert.InRange(peak, 1, limit);
    }

    [Fact]
    public async Task RunCancelledInsideAChangedLoop_DoesNotRunTheAddedStep_AndIsClosed()
    {
        // Arrange
        var harness = new ManifestDeployHarness();
        await harness.StartReplicaAsync(0, V1(limit: 1));
        var runId = await EnterLoopAsync(harness, bodySteps: 1);
        await harness.StartReplicaAsync(0, V2("new-entry", limit: 1), recover: false);
        await harness.Store.RequestCancelAsync(runId, "operator");

        // Act
        await harness.DrainOnAsync(replica: 0);

        // Assert
        Assert.Equal("Cancelled", await harness.RunStatusAsync(runId));
        Assert.DoesNotContain(harness.Executions, e => e.StepKey.EndsWith(".n", StringComparison.Ordinal));
    }

    /// <summary>
    /// Random body changes under random interleavings of an old and a new replica: once the new replica alone is left
    /// and the queue is empty, no run may be waiting, and no step may have run twice.
    /// </summary>
    [Fact]
    public async Task RandomBodyChange_AnyInterleavingOfOldAndNewReplica_NeverStrandsTheRun()
    {
        // Arrange
        var failures = new List<string>();

        for (var seed = 0; seed < SeedCount; seed++)
        {
            var random = new Random(seed);
            var limit = random.Next(1, 5);
            var items = random.Next(1, 7);
            var before = RandomBody(random, ["a", "b", "c", "d"]);
            var after = RandomBody(random, ["b", "c", "d", "e", "f"]);
            var harness = new ManifestDeployHarness();

            // Act
            await harness.StartReplicaAsync(0, Version("1", limit, items, before));
            var runId = await harness.TriggerAsync(0);
            await RunRandomlyAsync(harness, random, random.Next(0, 12), replicas: 1);
            await harness.StartReplicaAsync(1, Version("2", limit, items, after), recover: random.Next(2) == 0);
            await RunRandomlyAsync(harness, random, random.Next(0, 16), replicas: 2);
            await harness.DrainOnAsync(replica: 1);

            var status = await harness.RunStatusAsync(runId);
            var twice = harness.Executions.GroupBy(e => e.StepKey).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            if (status == nameof(StepStatus.Running) || twice.Count > 0)
            {
                failures.Add($"seed {seed}: {status}, ran twice: [{string.Join(", ", twice)}]");
            }
        }

        // Assert
        Assert.True(failures.Count == 0, $"{failures.Count} failed. {string.Join(Environment.NewLine, failures.Take(10))}");
    }

    private static IFlowDefinition Version(string version, int limit, int items, StepCollection body)
    {
        var loop = Loop(limit, body, "s1");
        loop.ForEach = Enumerable.Range(0, items).Cast<object?>().ToList();
        return Flow(FlowId, version, new StepCollection { ["s1"] = Work(), ["each"] = loop, ["s4"] = Work("each") });
    }

    /// <summary>A random non-empty acyclic body: a step may run after any step listed before it.</summary>
    private static StepCollection RandomBody(Random random, string[] names)
    {
        var body = new StepCollection();
        var chosen = names.Where(_ => random.Next(3) > 0).DefaultIfEmpty(names[0]).ToList();
        for (var i = 0; i < chosen.Count; i++)
        {
            var step = Work(chosen.Take(i).Where(_ => random.Next(2) == 0).ToArray());
            if (step.RunAfter.Count > 0 && random.Next(4) == 0)
            {
                // Every Work step succeeds, so this one is skipped, and so is whatever needs it to succeed.
                step.RunAfter[step.RunAfter.Keys.First()] = [StepStatus.Failed];
            }

            body[chosen[i]] = step;
        }

        return body;
    }

    private static async Task RunRandomlyAsync(ManifestDeployHarness harness, Random random, int steps, int replicas)
    {
        for (var i = 0; i < steps && harness.QueuedKeys.Count > 0; i++)
        {
            var queued = harness.QueuedKeys;
            await harness.RunKeyOnAsync(random.Next(replicas), queued[random.Next(queued.Count)]);
        }
    }

    private static async Task<Guid> EnterLoopAsync(ManifestDeployHarness harness, int bodySteps)
    {
        var runId = await harness.TriggerAsync(0);
        await harness.RunKeyOnAsync(0, "s1");
        await harness.RunKeyOnAsync(0, "each");
        for (var i = 0; i < bodySteps && harness.QueuedKeys.Count > 0; i++)
        {
            await harness.RunKeyOnAsync(0, harness.QueuedKeys[0]);
        }

        return runId;
    }

    private static async Task AssertFinishedAsync(ManifestDeployHarness harness, Guid runId, string variant)
    {
        var statuses = await harness.StepStatusesAsync(runId);
        var picture = string.Join(", ", statuses.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}={s.Value}"));
        Assert.True(await harness.RunStatusAsync(runId) == nameof(StepStatus.Succeeded), picture);
        var ran = variant == "new-nested-loop" ? "n.0.x" : "n";
        foreach (var index in new[] { 0, 1 })
        {
            Assert.Single(harness.Executions, e => e.StepKey == $"each.{index}.{ran}");
            Assert.Single(harness.Executions, e => e.StepKey == $"each.{index}.a");
            Assert.Single(harness.Executions, e => e.StepKey == $"each.{index}.b");
        }

        Assert.Single(harness.Executions, e => e.StepKey == "s4");
    }
}
