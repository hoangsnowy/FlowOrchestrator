using FlowOrchestrator.Core.Abstractions;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// A deploy that removes, renames or replaces a <c>ForEach</c> while a run is inside it must not strand the run.
/// </summary>
/// <remarks>
/// The loop's own row is <see cref="StepStatus.Running"/> while its iterations run, and only the loop barrier of a
/// manifest that declares the loop ever finished it. Up to 2.0.1 such a run stayed Running for ever: restarts did
/// not help, and the open row made cancellation and the timeout sweep leave it alone.
/// </remarks>
public sealed class InFlightLoopRemovalTests
{
    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-000000000002");

    private static StepCollection Body() => new() { ["a"] = Work(), ["wait"] = Gate("a"), ["b"] = Work("wait") };

    private static IFlowDefinition V1(int limit) => Flow(FlowId, "1", new StepCollection
    {
        ["s1"] = Work(), ["each"] = Loop(limit, Body(), "s1"), ["s4"] = Work("each")
    });

    private static IFlowDefinition V2(string variant, int limit) => Flow(FlowId, "2", variant switch
    {
        "remove" => new StepCollection { ["s1"] = Work(), ["s4"] = Work("s1") },
        "rename" => new StepCollection { ["s1"] = Work(), ["each2"] = Loop(limit, Body(), "s1"), ["s4"] = Work("each2") },
        "replace-with-step" => new StepCollection { ["s1"] = Work(), ["each"] = Work("s1"), ["s4"] = Work("each") },
        _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, null)
    });

    /// <summary>Every way the loop can disappear, sequential and parallel, on every deploy path.</summary>
    public static TheoryData<string, int, InFlightManifestChangeTests.DeployPath> Matrix()
    {
        var data = new TheoryData<string, int, InFlightManifestChangeTests.DeployPath>();
        foreach (var variant in new[] { "remove", "rename", "replace-with-step" })
        {
            foreach (var limit in new[] { 1, 2 })
            {
                foreach (var path in Enum.GetValues<InFlightManifestChangeTests.DeployPath>())
                {
                    data.Add(variant, limit, path);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public async Task RunInsideLoop_LoopGoneAfterDeploy_LoopIsSkippedAndRunFinishes(
        string variant, int limit, InFlightManifestChangeTests.DeployPath path)
    {
        // Arrange
        var rolling = path == InFlightManifestChangeTests.DeployPath.RollingDeploy;
        var harness = new ManifestDeployHarness(path == InFlightManifestChangeTests.DeployPath.InProcessRestart);
        var runId = await ParkInsideLoopAsync(harness, V1(limit), replicas: rolling ? 2 : 1);

        // Act
        await harness.StartReplicaAsync(0, V2(variant, limit), recover: path != InFlightManifestChangeTests.DeployPath.Continuation);
        if (rolling)
        {
            await harness.RunQueuedOnceOnAsync(replica: 1);
            await harness.StartReplicaAsync(1, V2(variant, limit));
        }

        harness.Signal();
        await harness.DrainOnAsync(replica: 0);

        // Assert
        var statuses = await harness.StepStatusesAsync(runId);
        Assert.Equal(nameof(StepStatus.Succeeded), await harness.RunStatusAsync(runId));
        Assert.Equal(nameof(StepStatus.Skipped), statuses["each"]);
        Assert.Equal("Loop removed from the flow definition.", await harness.StepReasonAsync(runId, "each"));
        // A step that needed the loop to succeed is skipped with it; one the new version rewired runs.
        Assert.Equal(variant == "replace-with-step" ? nameof(StepStatus.Skipped) : nameof(StepStatus.Succeeded), statuses["s4"]);
        Assert.DoesNotContain(statuses.Values, s => s is nameof(StepStatus.Running) or nameof(StepStatus.Pending));
    }

    [Fact]
    public async Task RunStrandedByEarlierVersion_IsFinishedByStartupRecovery()
    {
        // Arrange — the state 2.0.1 left behind: every iteration row terminal, the loop row still Running.
        var harness = new ManifestDeployHarness(losesQueuedStepsOnRestart: true);
        var runId = await ParkInsideLoopAsync(harness, V1(limit: 1), replicas: 1);
        await harness.Store.RecordStepCompleteAsync(runId, "each.0.wait", nameof(StepStatus.Skipped), null, "Step metadata not found.");

        // Act
        await harness.StartReplicaAsync(0, V2("remove", limit: 1));
        await harness.DrainOnAsync(replica: 0);

        // Assert
        Assert.Equal(nameof(StepStatus.Skipped), (await harness.StepStatusesAsync(runId))["each"]);
        Assert.Equal(nameof(StepStatus.Succeeded), await harness.RunStatusAsync(runId));
    }

    [Fact]
    public async Task Recovery_LoopStillHasAQueuedStep_LeavesTheLoopToThatStep()
    {
        // Arrange — a durable queue: the parked step will still be delivered.
        var harness = new ManifestDeployHarness();
        var runId = await ParkInsideLoopAsync(harness, V1(limit: 1), replicas: 1);

        // Act
        await harness.StartReplicaAsync(0, V2("remove", limit: 1));

        // Assert
        Assert.Equal(nameof(StepStatus.Running), (await harness.StepStatusesAsync(runId))["each"]);
        Assert.Contains("each.0.wait", harness.QueuedKeys);
    }

    [Fact]
    public async Task RunCancelledInsideRemovedLoop_IsClosed()
    {
        // Arrange
        var harness = new ManifestDeployHarness();
        var runId = await ParkInsideLoopAsync(harness, V1(limit: 1), replicas: 1);
        await harness.StartReplicaAsync(0, V2("remove", limit: 1), recover: false);
        await harness.Store.RequestCancelAsync(runId, "operator");

        // Act
        await harness.DrainOnAsync(replica: 0);

        // Assert
        Assert.Equal(nameof(StepStatus.Skipped), (await harness.StepStatusesAsync(runId))["each"]);
        Assert.Equal("Cancelled", await harness.RunStatusAsync(runId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NestedLoops_BothRemoved_AreBothClosed(bool recover)
    {
        // Arrange
        var harness = new ManifestDeployHarness();
        var v1 = Flow(FlowId, "1", new StepCollection
        {
            ["s1"] = Work(),
            ["each"] = Loop(1, new StepCollection { ["inner"] = Loop(1, new StepCollection { ["wait"] = Gate() }) }, "s1"),
            ["s4"] = Work("each")
        });
        await harness.StartReplicaAsync(0, v1);
        var runId = await harness.TriggerAsync(0);
        foreach (var key in new[] { "s1", "each", "each.0.inner", "each.0.inner.0.wait" })
        {
            await harness.RunKeyOnAsync(0, key);
        }

        // Act
        await harness.StartReplicaAsync(0, V2("remove", limit: 1), recover);
        await harness.DrainOnAsync(replica: 0);

        // Assert
        var statuses = await harness.StepStatusesAsync(runId);
        Assert.Equal(nameof(StepStatus.Skipped), statuses["each.0.inner"]);
        Assert.Equal(nameof(StepStatus.Skipped), statuses["each"]);
        Assert.Equal(nameof(StepStatus.Succeeded), await harness.RunStatusAsync(runId));
    }

    /// <summary>Runs v1 until iteration 0 is parked at the gate inside the loop.</summary>
    private static async Task<Guid> ParkInsideLoopAsync(ManifestDeployHarness harness, IFlowDefinition v1, int replicas)
    {
        for (var replica = 0; replica < replicas; replica++)
        {
            await harness.StartReplicaAsync(replica, v1);
        }

        var runId = await harness.TriggerAsync(0);
        foreach (var key in new[] { "s1", "each", "each.0.a", "each.0.wait" })
        {
            await harness.RunKeyOnAsync(0, key);
        }

        Assert.Equal(nameof(StepStatus.Running), (await harness.StepStatusesAsync(runId))["each"]);
        return runId;
    }
}
