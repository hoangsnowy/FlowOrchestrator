using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// A run of a pinned flow finishes on the steps and inputs it started with, whatever is deployed meanwhile and on whichever path the run goes on; and a run that
/// is not pinned behaves as before.
/// </summary>
public sealed class PinnedRunTests
{
    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000d0");

    private static StepMetadata V(int version, StepMetadata step)
    {
        step.Inputs["v"] = version;
        return step;
    }

    private static IFlowDefinition V1() => Flow(FlowId, "1", new StepCollection
    {
        ["s1"] = V(1, Work()), ["wait"] = V(1, Gate("s1")), ["s3"] = V(1, Work("wait")), ["s4"] = V(1, Work("s3"))
    });

    private static IFlowDefinition V2(string variant) => Flow(FlowId, "2", variant switch
    {
        "append" => new StepCollection { ["s1"] = V(2, Work()), ["wait"] = V(2, Gate("s1")), ["s3"] = V(2, Work("wait")), ["s4"] = V(2, Work("s3")), ["s5"] = V(2, Work("s4")) },
        "insert" => new StepCollection { ["s1"] = V(2, Work()), ["wait"] = V(2, Gate("s1")), ["mid"] = V(2, Work("wait")), ["s3"] = V(2, Work("mid")), ["s4"] = V(2, Work("s3")) },
        "rename" => new StepCollection { ["s1"] = V(2, Work()), ["wait"] = V(2, Gate("s1")), ["s3b"] = V(2, Work("wait")), ["s4"] = V(2, Work("s3b")) },
        "remove" => new StepCollection { ["s1"] = V(2, Work()), ["wait"] = V(2, Gate("s1")), ["s4"] = V(2, Work("wait")) },
        "remove the waiting step" => new StepCollection { ["s1"] = V(2, Work()), ["s3"] = V(2, Work("s1")), ["s4"] = V(2, Work("s3")) },
        "new entry" => new StepCollection { ["e0"] = V(2, Work()), ["s1"] = V(2, Work()), ["wait"] = V(2, Gate("s1")), ["s3"] = V(2, Work("wait")), ["s4"] = V(2, Work("s3")) },
        "new edge" => new StepCollection { ["s1"] = V(2, Work()), ["wait"] = V(2, Gate("s1")), ["s3"] = V(2, Work("wait")), ["side"] = V(2, Work("s1")), ["s4"] = V(2, Work("s3", "side")) },
        "other type" => new StepCollection { ["s1"] = V(2, Work()), ["wait"] = V(2, Work("s1")), ["s3"] = V(2, Gate("wait")), ["s4"] = V(2, Work("s3")) },
        _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, null)
    });

    private static ManifestPinningOptions PinAll() => new ManifestPinningOptions { Enabled = true }.PinAll();

    public static TheoryData<string, InFlightManifestChangeTests.DeployPath> Matrix()
    {
        var data = new TheoryData<string, InFlightManifestChangeTests.DeployPath>();
        foreach (var variant in new[] { "append", "insert", "rename", "remove", "remove the waiting step", "new entry", "new edge", "other type" })
        {
            foreach (var path in Enum.GetValues<InFlightManifestChangeTests.DeployPath>())
            {
                data.Add(variant, path);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public async Task ManifestChangedByDeploy_ThePinnedRunKeepsItsOwn(string variant, InFlightManifestChangeTests.DeployPath path)
    {
        // Arrange
        var inProcess = path == InFlightManifestChangeTests.DeployPath.InProcessRestart;
        var harness = new ManifestDeployHarness(losesQueuedStepsOnRestart: inProcess) { Pinning = PinAll() };
        var runId = await ParkAtWaitAsync(harness, replicas: path == InFlightManifestChangeTests.DeployPath.RollingDeploy ? 2 : 1);

        // Act
        await harness.StartReplicaAsync(0, V2(variant), recover: path != InFlightManifestChangeTests.DeployPath.Continuation);
        if (path == InFlightManifestChangeTests.DeployPath.RollingDeploy)
        {
            await harness.RunQueuedOnceOnAsync(replica: 1);
            await harness.RunQueuedOnceOnAsync(replica: 0);
            await harness.StartReplicaAsync(1, V2(variant));
        }

        harness.Signal();
        await harness.DrainOnAsync(replica: 0);

        // Assert
        var statuses = await harness.StepStatusesAsync(runId);
        Assert.Equal(["s1", "s3", "s4", "wait"], statuses.Keys.Order(StringComparer.Ordinal));
        Assert.All(statuses, s => Assert.Equal(nameof(StepStatus.Succeeded), s.Value));
        Assert.All(harness.InputVersions, i => Assert.Equal(1L, i.Version));
        Assert.Equal(nameof(StepStatus.Succeeded), await harness.RunStatusAsync(runId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StepQueuedBeforeTheDeployThatRemovesIt_StillRuns(bool inProcessRestart)
    {
        // Arrange
        var harness = new ManifestDeployHarness(losesQueuedStepsOnRestart: inProcessRestart) { Pinning = PinAll() };
        var runId = await ParkAtWaitAsync(harness, replicas: 1);
        harness.Signal();
        await harness.RunKeyOnAsync(0, "wait");

        // Act
        await harness.StartReplicaAsync(0, V2("remove"));
        await harness.DrainOnAsync(replica: 0);

        // Assert
        Assert.Contains(harness.Executions, e => e.StepKey == "s3");
        Assert.All(await harness.StepStatusesAsync(runId), s => Assert.Equal(nameof(StepStatus.Succeeded), s.Value));
    }

    [Fact]
    public async Task AfterThePinningWasTurnedOffForAFlow_ItsPinnedRunsStayPinned_AndNewOnesAreNot()
    {
        // Arrange
        var harness = new ManifestDeployHarness { Pinning = PinAll() };
        var pinned = await ParkAtWaitAsync(harness, replicas: 1);

        // Act - the host still honours pins, and sets none any more
        harness.Pinning = new ManifestPinningOptions { Enabled = true };
        await harness.StartReplicaAsync(0, V2("append"));
        var unpinned = await harness.TriggerAsync(0);
        harness.Signal();
        await harness.DrainOnAsync(replica: 0);

        // Assert
        Assert.DoesNotContain("s5", (await harness.StepStatusesAsync(pinned)).Keys);
        Assert.Contains("s5", (await harness.StepStatusesAsync(unpinned)).Keys);
        Assert.Null((await harness.Store.GetRunPinAsync(unpinned)).ManifestHash);
    }

    [Theory]
    [InlineData("append", new[] { "s1", "s3", "s4", "s5", "wait" })]
    [InlineData("rename", new[] { "s1", "s3b", "s4", "wait" })]
    public async Task AHostThatIgnoresPins_RunsTheStepsOfItsOwnManifest_AndLeavesNoMarks(string variant, string[] expected)
    {
        // Arrange - what a rollback, or a host that was forgotten in the rollout, does to a pinned run
        var harness = new ManifestDeployHarness { Pinning = PinAll() };
        var runId = await ParkAtWaitAsync(harness, replicas: 1);
        harness.Signal();
        await harness.RunKeyOnAsync(0, "wait");

        // Act
        harness.Pinning = new ManifestPinningOptions();
        await harness.StartReplicaAsync(0, V2(variant));
        await harness.DrainOnAsync(replica: 0);

        // Assert - s3 was queued with the inputs of version 1
        Assert.Equal(expected.Append("s3").Distinct().Order(StringComparer.Ordinal), (await harness.StepStatusesAsync(runId)).Keys.Order(StringComparer.Ordinal));
        Assert.All(harness.InputVersions.Where(i => i.StepKey is not ("s1" or "wait")), i => Assert.Equal(2, Convert.ToInt32(i.Version, System.Globalization.CultureInfo.InvariantCulture)));
        Assert.All((await harness.Store.GetRunDetailAsync(runId))!.Steps!, step => Assert.DoesNotContain("__", step.InputJson ?? string.Empty, StringComparison.Ordinal));
    }

    [Fact]
    public async Task RetryOfAStepThatADeployRemoved_RunsItWithItsOldInputs()
    {
        // Arrange
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = V(1, Work()), ["b"] = V(1, Work("a")) });
        var sim = Pinned();
        await sim.StartReplicaAsync(0, flow, recover: false);
        sim.Outcome = static (key, number) => key == "a" && number == 1 ? StepStatus.Failed : StepStatus.Succeeded;
        var runId = sim.Trigger(0);
        sim.Drain(workers: 1);
        await sim.StartReplicaAsync(0, Flow(FlowId, "2", new StepCollection { ["c"] = V(2, Work()) }), recover: false);

        // Act
        sim.Retry(0, runId, "a");
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Equal(["a", "a", "b"], sim.Executions.Select(e => e.Key));
        Assert.All(sim.InputVersions, i => Assert.Equal(1L, i.Version));
        Assert.Empty(sim.Violations);
    }

    [Fact]
    public async Task RetryWhileTheVersionIsMissing_IsRefused_AndChangesNothing()
    {
        // Arrange
        var sim = Pinned();
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["a"] = Work() }), recover: false);
        sim.Outcome = static (_, _) => StepStatus.Failed;
        var runId = sim.Trigger(0);
        sim.Drain(workers: 1);
        await PinToAsync(sim, runId, "missing");
        await sim.StartReplicaAsync(0, Flow(FlowId, "2", new StepCollection { ["a"] = Work() }), recover: false);

        // Act
        var result = await sim.RetryDirectlyAsync(0, runId, "a");

        // Assert
        Assert.Equal(StepRetryOutcome.ManifestUnavailable, result.Outcome);
        Assert.Equal((StepStatus.Failed, "Failed"), (sim.Statuses(runId)["a"], sim.RunStatus(runId)));
        Assert.Empty(sim.QueuedKeys);
    }

    [Fact]
    public async Task AHandler_CanReachTheRegisteredFlow()
    {
        // Arrange
        var registered = Flow(FlowId, "1", new StepCollection { ["a"] = Work() });
        var sim = Pinned();
        await sim.StartReplicaAsync(0, registered, recover: false);

        // Act
        sim.Trigger(0);
        sim.Drain(workers: 1);

        // Assert
        var seen = Assert.Single(sim.Flows);
        Assert.NotSame(registered, seen);
        Assert.Same(registered, seen.GetRegisteredDefinition());
        Assert.Same(registered, registered.GetRegisteredDefinition());
        Assert.Equal(("1", FlowId), (seen.Version, seen.Id));
        Assert.Throws<NotSupportedException>(() => seen.Manifest = new FlowManifest());
    }

    private static InterleavingSim Pinned() => new(seed: 1, yieldInStores: false) { Pinning = PinAll() };

    /// <summary>Puts a run on a version that is not stored, as a mistake in the database would.</summary>
    internal static async Task PinToAsync(InterleavingSim sim, Guid runId, string hash)
    {
        var pins = (System.Collections.IDictionary)typeof(InMemory.InMemoryFlowRunStore)
            .GetField("_pins", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(sim.Store)!;
        var state = pins[runId]!;
        pins[runId] = Activator.CreateInstance(state.GetType(), hash, "1")!;
        Assert.Equal(hash, (await sim.Store.GetRunPinAsync(runId)).ManifestHash);
    }

    private static async Task<Guid> ParkAtWaitAsync(ManifestDeployHarness harness, int replicas)
    {
        for (var replica = 0; replica < replicas; replica++)
        {
            await harness.StartReplicaAsync(replica, V1());
        }

        var runId = await harness.TriggerAsync(0);
        await harness.RunKeyOnAsync(0, "s1");
        await harness.RunKeyOnAsync(0, "wait");
        Assert.Equal(["wait"], harness.QueuedKeys);
        return runId;
    }

    [Fact]
    public async Task AHostWithoutTheRunsVersion_ThatWasHeldUpWhileTheRunGotANewDeadline_DoesNotGoOnWithItOnAnotherVersion()
    {
        // Arrange - in the newer version, b runs only after a failed a
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9) { Pinning = new ManifestPinningOptions { Enabled = true }.PinAll() };
        var otherB = Work("a");
        otherB.RunAfter["a"] = new RunAfterCondition { Statuses = [StepStatus.Failed] };
        var flowId = new Guid("5f0e0000-0000-4000-8099-0000000000ac");
        var pinned = Flow(flowId, "1", new StepCollection { ["f"] = Work(), ["a"] = Work(), ["b"] = Work("a") });
        var latest = Flow(flowId, "2", new StepCollection { ["f"] = Work(), ["a"] = Work(), ["b"] = otherB });
        sim.Outcome = static (key, attempt) => key == "f" && attempt == 1 ? StepStatus.Failed : StepStatus.Succeeded;
        await sim.StartReplicaAsync(0, pinned, recover: false);
        var runId = sim.Trigger(0);
        sim.RunAlone(0, "f");
        var stored = (await sim.Store.GetVersionAsync(flowId, (await sim.Store.GetRunPinAsync(runId)).ManifestHash!))!;
        ParkedStepTests.ReplaceVersion(sim.Store, stored, null);
        await sim.StartReplicaAsync(1, latest, recover: false);
        sim.Redeliver(runId, "a", sameMessage: true);
        await sim.Store.MarkTimedOutAsync(runId, "deadline");
        sim.OnCall = name =>
        {
            if (name == nameof(IFlowRunStore.TryRecordLeasedStepStartAsync))
            {
                sim.OnCall = null;
                sim.Advance(TimeSpan.FromMinutes(5));
                sim.Retry(0, runId, "f");
                sim.RunAlone(0, "a");
                Assert.Contains("b", sim.QueuedKeys);
            }
        };

        // Act
        sim.RunAlone(1, "a");
        var statusAfterwards = sim.Statuses(runId).TryGetValue("b", out var status) ? status : (StepStatus?)null;
        sim.StopReplica(1);
        ParkedStepTests.ReplaceVersion(sim.Store, stored, stored);
        sim.RecoverWithoutRestart(0, workers: 1);

        // Assert
        Assert.Null(sim.OnCall);
        Assert.Null(statusAfterwards);
        Assert.Equal(("Succeeded", StepStatus.Succeeded), (sim.RunStatus(runId), sim.Statuses(runId)["b"]));
    }

    [Fact]
    public async Task AHostWithoutTheHandler_ThatWasHeldUpWhileTheRunGotANewDeadline_AddsNoSecondCheckOfAStepThatPolls()
    {
        // Arrange - host 1 lacks the handler of a, and has the step of the run out of time only to end it
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9) { Pinning = new ManifestPinningOptions { Enabled = true }.PinAll() };
        sim.MissingTypes[1] = ["Extra"];
        var poll = Work();
        poll.Type = "Extra";
        var flow = Flow(new Guid("5f0e0000-0000-4000-8099-0000000000ad"), "1", new StepCollection { ["f"] = Work(), ["a"] = poll, ["b"] = Work("a") });
        sim.Outcome = static (key, attempt) => (key, attempt) switch
        {
            ("f", 1) => StepStatus.Failed,
            ("a", < 20) => StepStatus.Pending,
            _ => StepStatus.Succeeded,
        };
        await sim.StartReplicaAsync(0, flow, recover: false);
        await sim.StartReplicaAsync(1, flow, recover: false);
        var runId = sim.Trigger(0);
        sim.RunAlone(0, "f");
        sim.Redeliver(runId, "a", sameMessage: true);
        await sim.Store.MarkTimedOutAsync(runId, "deadline");
        sim.OnCall = name =>
        {
            if (name == nameof(IFlowRunStore.TryRecordLeasedStepStartAsync))
            {
                sim.OnCall = null;
                sim.Advance(TimeSpan.FromMinutes(5));
                sim.Retry(0, runId, "f");
                sim.RunAlone(0, "a");
            }
        };

        // Act
        sim.RunAlone(1, "a");

        // Assert - only the check that host 0 has scheduled
        Assert.Null(sim.OnCall);
        Assert.Equal(StepStatus.Pending, sim.Statuses(runId)["a"]);
        Assert.Single(sim.MessagesFor("a"));
    }
}
