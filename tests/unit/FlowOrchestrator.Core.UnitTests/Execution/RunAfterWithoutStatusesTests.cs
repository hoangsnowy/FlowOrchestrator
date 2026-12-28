using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// A <c>RunAfter</c> entry without statuses (<c>[]</c>, or only a <c>When</c> clause) waits until its predecessor is over, however that ended. It used to be met by a
/// predecessor that was still <c>Running</c> or <c>Pending</c>, which showed whenever the graph was looked at in between: when a host started, when a loop had
/// started its iterations, and when another predecessor ended.
/// </summary>
public sealed class RunAfterWithoutStatusesTests
{
    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000e2");

    private static StepMetadata After(string key, string? when = null)
    {
        var step = Work();
        step.RunAfter = new RunAfterCollection { [key] = new RunAfterCondition { When = when } };
        return step;
    }

    // "a" has to be looked at a second time before it succeeds, as a step that polls or waits for a signal.
    private static InterleavingSim Sim()
        => new(seed: 1, yieldInStores: false) { Outcome = static (key, attempt) => key == "a" && attempt == 1 ? StepStatus.Pending : StepStatus.Succeeded };

    private static string[] Executed(InterleavingSim sim) => [.. sim.Executions.Select(e => e.Key)];

    [Theory]
    [InlineData(null)]
    [InlineData("@steps('a').status == 'Succeeded'")]
    public async Task AHostThatStartsWhileThePredecessorWaits_LeavesTheStepAlone(string? when)
    {
        // Arrange
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["b"] = After("a", when) });
        var sim = Sim();
        await sim.StartReplicaAsync(0, flow, recover: false);
        var runId = sim.Trigger(0);
        sim.Step(workers: 1);

        // Act - a deploy, a restart or a new replica
        await sim.StartReplicaAsync(1, flow, recover: true);
        var whileWaiting = (sim.Statuses(runId)["a"], sim.Statuses(runId).ContainsKey("b"), string.Join(",", Executed(sim)));
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal((StepStatus.Pending, false, "a"), whileWaiting);
        Assert.Equal(["a", "a", "b"], Executed(sim));
        Assert.Equal((StepStatus.Succeeded, "Succeeded"), (sim.Statuses(runId)["b"], sim.RunStatus(runId)));
    }

    [Fact]
    public async Task TheStepAfterALoop_RunsWhenTheLoopIsOver()
    {
        // Arrange - the graph is also looked at when the loop has started its iterations.
        var sim = new InterleavingSim(seed: 1, yieldInStores: false);
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["each"] = Loop(1, new StepCollection { ["c"] = Work() }), ["b"] = After("each") }), recover: false);
        var runId = sim.Trigger(0);

        // Act
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal(["each.0.c", "each.1.c", "b"], Executed(sim));
        Assert.Equal("Succeeded", sim.RunStatus(runId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("@steps('a').status == 'Succeeded'")]
    public async Task AStepWithTwoPredecessors_WaitsForBoth(string? when)
    {
        // Arrange - "x" is over while "a" still waits.
        var join = After("a", when);
        join.RunAfter["x"] = [StepStatus.Succeeded];
        var sim = Sim();
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["x"] = Work(), ["b"] = join }), recover: false);
        var runId = sim.Trigger(0);

        // Act - in the order in which the messages were sent: a, x, and a again.
        sim.Drain(workers: 1, fifo: true);

        // Assert
        Assert.Equal(["a", "x", "a", "b"], Executed(sim));
        Assert.Equal((StepStatus.Succeeded, "Succeeded"), (sim.Statuses(runId)["b"], sim.RunStatus(runId)));
    }

    [Theory]
    [InlineData(StepStatus.Succeeded)]
    [InlineData(StepStatus.Failed)]
    [InlineData(StepStatus.Skipped)]
    public async Task ThePredecessorMayEndInAnyWay(StepStatus end)
    {
        // Arrange
        var sim = new InterleavingSim(seed: 1, yieldInStores: false) { Outcome = (key, _) => key == "a" ? end : StepStatus.Succeeded };
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["b"] = After("a") }), recover: false);
        var runId = sim.Trigger(0);

        // Act
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal((end, StepStatus.Succeeded), (sim.Statuses(runId)["a"], sim.Statuses(runId)["b"]));
    }

    [Theory]
    [InlineData(StepStatus.Pending, false)]
    [InlineData(StepStatus.Running, false)]
    [InlineData(StepStatus.Succeeded, true)]
    [InlineData(StepStatus.Failed, true)]
    [InlineData(StepStatus.Skipped, true)]
    public void AcceptsStatus_WithoutStatuses_AcceptsEveryEnd(StepStatus status, bool expected)
    {
        // Arrange
        RunAfterCondition[] conditions = [new(), new() { Statuses = [] }, new() { When = "1 == 1" }];

        // Act
        var accepted = conditions.Select(c => c.AcceptsStatus(status)).ToArray();

        // Assert
        Assert.All(accepted, a => Assert.Equal(expected, a));
    }
}
