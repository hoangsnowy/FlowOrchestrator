using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Hosting.Internal;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using Microsoft.Extensions.Logging.Abstractions;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// What happens to a step of a pinned run that this deployment cannot run: it is put aside with its message, tried again, reported, and goes on by itself; or it ends
/// with its run.
/// </summary>
/// <remarks>Replica 0 has no handler for <c>Extra</c> steps, replica 1 has.</remarks>
public sealed class ParkedStepTests
{
    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000d1");
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private static StepMetadata Extra(params string[] after)
    {
        var step = Work(after);
        step.Type = "Extra";
        step.Inputs["v"] = 1;
        return step;
    }

    private static async Task<(InterleavingSim Sim, IFlowDefinition Flow, Guid RunId)> StartAsync(StepCollection steps, ManifestPinningOptions? options = null, string? principal = null, bool emitsMetrics = false)
    {
        options ??= new ManifestPinningOptions();
        options.Enabled = true;
        var sim = new InterleavingSim(seed: 1, yieldInStores: false) { Pinning = options.PinAll(), EmitsMetrics = emitsMetrics };
        sim.MissingTypes[0] = ["Extra"];
        var flow = Flow(FlowId, "1", steps);
        await sim.StartReplicaAsync(0, flow, recover: false);
        await sim.StartReplicaAsync(1, flow, recover: false);
        return (sim, flow, sim.Trigger(0, principal));
    }

    private static void Sweep(InterleavingSim sim, IFlowDefinition flow, TimeSpan? after = null)
    {
        sim.Advance(after ?? Minute);
        sim.SweepParks(flow);
    }

    [Fact]
    public async Task AStepWithoutAHandler_IsPutAside_AndGoesOnWhereThereIsOne()
    {
        // Arrange
        var (sim, flow, runId) = await StartAsync(new StepCollection { ["a"] = Extra(), ["b"] = Work("a") }, principal: "ann");

        // Act
        sim.RunAlone(0, "a");
        var parkId = await sim.Store.GetParkIdAsync(runId, "a");
        var meanwhile = (sim.RunStatus(runId), Rows: sim.Statuses(runId).Count, Queued: sim.QueuedKeys.Count);
        Sweep(sim, flow);
        sim.RunAlone(0, "a");
        var parkIdAfterSecondTry = await sim.Store.GetParkIdAsync(runId, "a");
        Sweep(sim, flow);
        sim.RunAlone(1, "a");
        sim.Drain(workers: 1);

        // Assert
        Assert.NotNull(parkId);
        Assert.Equal(("Running", 0, 0), meanwhile);
        Assert.Equal(parkId, parkIdAfterSecondTry);
        Assert.Null(await sim.Store.GetParkIdAsync(runId, "a"));
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Equal(["a", "b"], sim.Executions.Select(e => e.Key));
        Assert.Equal(["ann", "ann"], sim.Principals);
        Assert.Equal(1L, sim.InputVersions[0].Version);
        Assert.Empty(sim.Violations);
    }

    [Fact]
    public void TheIdsAnOperatorAlertsOn_AreTheOnesThatAreLogged()
    {
        // Arrange
        var logged = typeof(FlowOrchestratorEngine).Assembly.GetTypes()
            .Where(type => type.Name is "PinningLog" or "EngineLog")
            .SelectMany(type => type.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static))
            .Select(method => (method.Name, Attribute: method.GetCustomAttributes(typeof(Microsoft.Extensions.Logging.LoggerMessageAttribute), false).FirstOrDefault()))
            .Where(method => method.Attribute is not null)
            .Select(method => (((Microsoft.Extensions.Logging.LoggerMessageAttribute)method.Attribute!).EventId, method.Name))
            .ToHashSet();

        // Act
        Microsoft.Extensions.Logging.EventId[] published =
        [
            LogEvents.OtherHostsIgnorePins, LogEvents.HostIgnoresPins, LogEvents.PinnedRunsOfUnknownFlows, LogEvents.StepParked,
            LogEvents.ManifestIntegrityMismatch, LogEvents.RunBlocked, LogEvents.RunUnpinned, LogEvents.ParkTimedOut
        ];

        // Assert
        Assert.All(published, id => Assert.Contains((id.Id, id.Name!), logged));
    }

    [Fact]
    public async Task AParkedStep_IsCountedWithItsReason_OncePerPark()
    {
        // Arrange
        var (sim, flow, _) = await StartAsync(new StepCollection { ["a"] = Extra() }, emitsMetrics: true);
        var counted = new List<string?>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (ReferenceEquals(instrument, InterleavingSim.Telemetry.StepParkedCounter))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            var values = tags.ToArray().ToDictionary(tag => tag.Key, tag => tag.Value?.ToString());
            if (values["flow_id"] == FlowId.ToString() && value == 1)
            {
                lock (counted)
                {
                    counted.Add(values["reason"]);
                }
            }
        });
        listener.Start();

        // Act
        sim.RunAlone(0, "a");
        Sweep(sim, flow);
        sim.RunAlone(0, "a");

        // Assert
        Assert.Equal(["MissingHandler"], counted);
    }

    [Fact]
    public async Task APollThatLandsOnAReplicaWithoutItsHandler_KeepsWhatItKnew()
    {
        // Arrange - the handler counts its checks in the inputs, as PollableStepHandler does
        var (sim, flow, runId) = await StartAsync(new StepCollection { ["a"] = Extra() });
        sim.Outcome = static (_, number) => number < 3 ? StepStatus.Pending : StepStatus.Succeeded;
        var seen = new List<object?>();
        sim.OnExecute = step =>
        {
            seen.Add(step.Inputs.TryGetValue("checks", out var checks) ? checks : null);
            step.Inputs["checks"] = seen.Count;
        };

        // Act
        sim.RunAlone(1, "a");
        sim.RunAlone(0, "a");
        Assert.NotNull(await sim.Store.GetParkIdAsync(runId, "a"));
        Sweep(sim, flow);
        sim.RunAlone(1, "a");
        sim.RunAlone(1, "a");

        // Assert
        Assert.Equal([null, 1L, 2], seen);
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Empty(sim.QueuedKeys);
    }

    [Fact]
    public async Task ALateMessageOfAParkThatIsOver_StartsNoSecondChainOfPolls()
    {
        // Arrange - the queue is slower than the sweep, so two messages of the park are under way
        var (sim, flow, runId) = await StartAsync(new StepCollection { ["a"] = Extra() });
        sim.Outcome = static (_, number) => number < 9 ? StepStatus.Pending : StepStatus.Succeeded;
        sim.RunAlone(0, "a");
        Sweep(sim, flow);
        Sweep(sim, flow);
        Sweep(sim, flow);
        Assert.Equal(["a", "a", "a"], sim.QueuedKeys);

        // Act - the first starts the step; the others reach a replica with the handler and one without
        sim.RunIndexAlone(1, 0);
        sim.RunIndexAlone(1, 0);
        sim.RunIndexAlone(0, 0);

        // Assert
        var next = Assert.Single(sim.MessagesFor("a"));
        Assert.DoesNotContain("__park", next.Inputs.Keys);
        Assert.Single(sim.Executions);
        Assert.Null(await sim.Store.GetParkIdAsync(runId, "a"));
        Assert.Equal(StepStatus.Pending, sim.Statuses(runId)["a"]);
    }

    [Fact]
    public async Task ALateMessage_ThatFailedWhileItWentOnFromTheStep_DoesSoOnceTheVersionIsBack()
    {
        // Arrange - two messages of one park. The first runs a, and before it goes on, the second goes on from a as well: it records the skip of c. Neither can send e,
        // which follows from that. Then the version is gone. In a loop, because nobody looks at the whole graph again before that has ended.
        var c = Work("a");
        c.RunAfter["a"] = new RunAfterCondition { Statuses = [StepStatus.Succeeded], When = "1 == 2" };
        var e = Work("c");
        e.RunAfter["c"] = new RunAfterCondition { Statuses = [StepStatus.Skipped] };
        var (sim, runId) = await StartWithTwoMessagesOfAParkAsync(new StepCollection { ["a"] = Extra(), ["c"] = c, ["e"] = e });
        var isOver = false;
        sim.OnCall = name =>
        {
            if (isOver)
            {
                sim.OnCall = null;
                sim.ShouldFail = static (call, after) => call == nameof(IFlowRunStore.TryRecordDispatchAsync) && !after;
                sim.RunIndexAlone(1, 0);
            }

            isOver = name == nameof(IFlowRunRuntimeStore.TryRecordLeasedStepCompleteAsync);
        };
        sim.RunIndexAlone(1, 0);
        sim.ShouldFail = null;
        var stored = await RemoveVersionAsync(sim, runId);
        var before = (string.Join(",", sim.QueuedKeys), sim.Statuses(runId)["each.0.c"], sim.Statuses(runId).ContainsKey("each.0.e"));

        // Act
        sim.RunIndexAlone(1, 0);
        sim.RunIndexAlone(1, 0);
        var meanwhile = string.Join(",", sim.QueuedKeys);
        ReplaceVersion(sim.Store, stored, stored);
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal(("each.0.a,each.0.a", StepStatus.Skipped, false), before);
        Assert.Equal("each.0.a,each.0.a", meanwhile);
        Assert.Equal(["each.0.a", "each.0.e"], sim.Executions.Select(x => x.Key));
        Assert.Equal("Succeeded", sim.RunStatus(runId));
    }

    [Fact]
    public async Task ALateMessage_OfAStepThatWaits_IsNotKeptUntilTheVersionIsBack()
    {
        // Arrange - the first message has started a, and scheduled its next check
        var (sim, runId) = await StartWithTwoMessagesOfAParkAsync(new StepCollection { ["a"] = Extra() });
        sim.Outcome = static (_, _) => StepStatus.Pending;
        sim.RunIndexAlone(1, 0);
        await RemoveVersionAsync(sim, runId);
        var before = sim.MessagesFor("each.0.a").Select(m => m.Inputs.ContainsKey("__park")).ToList();

        // Act
        sim.RunIndexAlone(1, 0);

        // Assert
        Assert.Equal([true, false], before);
        Assert.DoesNotContain("__park", Assert.Single(sim.MessagesFor("each.0.a")).Inputs.Keys);
    }

    [Fact]
    public async Task ALateMessage_ThatIsPutBack_IsNotTakenForTheNextCheckOfItsStep()
    {
        // Arrange - the retry of a was parked, and two messages were sent for the park. The first runs a, which waits; the queue refuses its next check, and the runtime
        // gives the message up. The version is gone when the second one comes.
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9) { Pinning = new ManifestPinningOptions { Enabled = true }.PinAll() };
        sim.Outcome = static (_, attempt) => attempt switch { 1 => StepStatus.Failed, 2 => StepStatus.Pending, _ => StepStatus.Succeeded };
        sim.MissingTypes[0] = ["Extra"];
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Extra() });
        await sim.StartReplicaAsync(0, flow, recover: false);
        await sim.StartReplicaAsync(1, flow, recover: false);
        var runId = sim.Trigger(1);
        sim.RunAlone(1, "a");
        sim.Retry(1, runId, "a");
        sim.RunAlone(0, "a");
        Sweep(sim, flow);
        Sweep(sim, flow);
        sim.ShouldFail = static (call, after) => call == "Enqueue" && !after;
        sim.RunIndexAlone(1, 0);
        sim.ShouldFail = null;
        RetryAndFaultFuzzTests.Field<List<(IStepInstance Step, string MessageId)>>(sim, "_queue").RemoveAt(1);
        var before = (sim.Statuses(runId)["a"], Assert.Single(sim.MessagesFor("a")).Inputs.ContainsKey("__park"));
        var stored = await RemoveVersionAsync(sim, runId);

        // Act
        sim.RunAlone(1, "a");
        var isKept = sim.QueuedKeys.Count == 1;
        ReplaceVersion(sim.Store, stored, stored);
        sim.StopReplica(0);
        sim.RecoverWithoutRestart(1, workers: 1);

        // Assert - it goes on from the step, but does not run it; the sweep has to
        Assert.Equal((StepStatus.Pending, true), before);
        Assert.True(isKept);
        Assert.Equal("Succeeded", sim.RunStatus(runId));
    }

    [Fact]
    public async Task ALateMessage_ThatWasKept_StartsNoSecondChainOfPolls_WhenItsStepIsRetriedMeanwhile()
    {
        // Arrange - the first message has run a, which failed; the second has waited for the version. b keeps the run open.
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9) { Pinning = new ManifestPinningOptions { Enabled = true }.PinAll() };
        sim.Outcome = static (key, attempt) => key == "a" && attempt == 1 ? StepStatus.Failed : StepStatus.Pending;
        sim.MissingTypes[0] = ["Extra"];
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Extra(), ["b"] = Work() });
        await sim.StartReplicaAsync(0, flow, recover: false);
        await sim.StartReplicaAsync(1, flow, recover: false);
        var runId = sim.Trigger(0);
        sim.RunAlone(0, "a");
        sim.RunAlone(0, "b");
        Sweep(sim, flow);
        Sweep(sim, flow);
        sim.RunAlone(1, "a");
        var before = sim.Statuses(runId)["a"];
        var stored = await RemoveVersionAsync(sim, runId);
        sim.RunAlone(1, "a");
        var kept = sim.MessagesFor("a").Count;
        ReplaceVersion(sim.Store, stored, stored);

        // Act - it comes before the message of the retry
        sim.Retry(1, runId, "a");
        sim.RunAlone(1, "a");
        sim.RunAlone(1, "a");

        // Assert
        Assert.Equal((StepStatus.Failed, 1), (before, kept));
        Assert.Single(sim.WaitingSteps, "a");
    }

    /// <summary>A run with a loop of one iteration whose step a was parked, and two messages of the sweep on their way to host 1, which can run it.</summary>
    private static async Task<(InterleavingSim Sim, Guid RunId)> StartWithTwoMessagesOfAParkAsync(StepCollection steps)
    {
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9) { Pinning = new ManifestPinningOptions { Enabled = true }.PinAll() };
        sim.MissingTypes[0] = ["Extra"];
        var loop = Loop(1, steps);
        loop.ForEach = new List<object?> { 1 };
        var flow = Flow(FlowId, "1", new StepCollection { ["each"] = loop });
        await sim.StartReplicaAsync(0, flow, recover: false);
        await sim.StartReplicaAsync(1, flow, recover: false);
        var runId = sim.Trigger(0);
        sim.RunAlone(0, "each");
        sim.RunAlone(0, "each.0.a");
        Sweep(sim, flow);
        Sweep(sim, flow);
        Assert.Equal(["each.0.a", "each.0.a"], sim.QueuedKeys);
        return (sim, runId);
    }

    /// <summary>Removes the version of a run from the store and from the memory of the hosts.</summary>
    private static async Task<FlowManifestVersion> RemoveVersionAsync(InterleavingSim sim, Guid runId)
    {
        var stored = (await sim.Store.GetVersionAsync(FlowId, (await sim.Store.GetRunPinAsync(runId)).ManifestHash!))!;
        ReplaceVersion(sim.Store, stored, null);
        sim.ForgetVersions();
        return stored;
    }

    [Fact]
    public async Task TwoMessagesOfOnePark_LookAtItAtTheSameTime_OnlyOneClaimsTheStep()
    {
        // Arrange
        var (sim, flow, runId) = await StartAsync(new StepCollection { ["a"] = Extra() });
        sim.Outcome = static (_, _) => StepStatus.Pending;
        sim.RunAlone(0, "a");
        Sweep(sim, flow);
        Sweep(sim, flow);
        LetOtherMessageRunBefore(sim, nameof(IFlowManifestPinStore.TryClaimParkedStepAsync));

        // Act - the first has seen the park; before it claims the step, the second starts it, polls and gives the claim back
        sim.RunIndexAlone(1, 0);

        // Assert
        Assert.Single(sim.Executions);
        Assert.Single(sim.MessagesFor("a"));
        Assert.Null(await sim.Store.GetParkIdAsync(runId, "a"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStepWhoseWorkerDied_IsNotLost_WhenAHostStartsWhileTheVersionIsMissing(bool startsAHost)
    {
        // Arrange - the worker had claimed the step, and had not recorded its start
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9) { Pinning = new ManifestPinningOptions { Enabled = true }.PinAll() };
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["b"] = Work("a") }), recover: false);
        var runId = sim.Trigger(0);
        sim.RunAlone(0, "a");
        sim.DropMessage("b");
        Assert.NotNull(await sim.Store.TryAcquireStepLeaseAsync(runId, "b", "dead", Minute));
        sim.StopReplica(0);
        sim.Advance(TimeSpan.FromMinutes(5));
        var stored = (await sim.Store.GetVersionAsync(FlowId, (await sim.Store.GetRunPinAsync(runId)).ManifestHash!))!;
        ReplaceVersion(sim.Store, stored, null);

        // Act
        await sim.StartReplicaAsync(1, Flow(FlowId, "2", new StepCollection { ["c"] = Work() }), recover: startsAHost);
        ReplaceVersion(sim.Store, stored, stored);
        for (var i = 0; i < 5; i++)
        {
            sim.RecoverWithoutRestart(1, workers: 1);
        }

        // Assert
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Equal(["a", "b"], sim.Executions.Select(e => e.Key));
    }

    [Fact]
    public async Task ARunThatIsUnpinnedWhileAStaleHostParksItsStep_HasOneChainOfPolls()
    {
        // Arrange - one host still takes the run for pinned, and parks the step while the other one, which does not, is claiming it
        var (sim, flow, runId) = await StartAsync(new StepCollection { ["a"] = Extra() });
        sim.Outcome = static (_, _) => StepStatus.Pending;
        Assert.Equal(UnpinRunResult.Unpinned, await sim.Store.TryUnpinRunAsync(runId, (await sim.Store.GetRunPinAsync(runId)).ManifestHash!));
        var park = new StepPark { RunId = runId, FlowId = FlowId, StepKey = "a", StepType = "Extra", Reason = RunBlockedReason.MissingHandler, FirstDelay = TimeSpan.FromSeconds(5) };
        sim.OnCall = name =>
        {
            if (name is nameof(IFlowRunRuntimeStore.TryAcquireStepLeaseAsync) or nameof(IFlowRunRuntimeStore.TryClaimStepAsync))
            {
                sim.OnCall = null;
                Assert.Equal(ParkStepResult.Parked, sim.Store.ParkStepAsync(park).GetAwaiter().GetResult());
            }
        };

        // Act
        sim.RunIndexAlone(1, 0);
        Sweep(sim, flow);

        // Assert
        Assert.Single(sim.MessagesFor("a"));
        Assert.Null(await sim.Store.GetParkIdAsync(runId, "a"));
    }

    [Fact]
    public async Task AMessageOfAParkThatEndsBeforeItCanParkTheStepAgain_DoesNotParkIt()
    {
        // Arrange
        var (sim, flow, runId) = await StartAsync(new StepCollection { ["a"] = Extra() });
        sim.Outcome = static (_, _) => StepStatus.Pending;
        sim.RunAlone(0, "a");
        Sweep(sim, flow);
        Sweep(sim, flow);
        LetOtherMessageRunBefore(sim, nameof(IFlowManifestPinStore.ParkStepAsync));

        // Act - the replica without the handler has seen the park; before it parks the step again, the other one starts it
        sim.RunIndexAlone(0, 0);

        // Assert
        Assert.Single(sim.Executions);
        Assert.Single(sim.MessagesFor("a"));
        Assert.Null(await sim.Store.GetParkIdAsync(runId, "a"));
    }

    private static void LetOtherMessageRunBefore(InterleavingSim sim, string call)
        => sim.OnCall = name =>
        {
            if (name == call)
            {
                sim.OnCall = null;
                sim.RunIndexAlone(1, 0);
            }
        };

    [Fact]
    public async Task AStepParkedByAnotherReplicaWhileItIsBeingClaimed_HasNoParkLeftWhenItWaits()
    {
        // Arrange - a duplicate of its message reaches the replica without the handler just after this one has looked at the run
        var (sim, flow, runId) = await StartAsync(new StepCollection { ["a"] = Extra() });
        sim.Outcome = static (_, _) => StepStatus.Pending;
        sim.Redeliver(runId, "a", sameMessage: true);
        sim.OnCall = name =>
        {
            if (name == nameof(IFlowRunRuntimeStore.TryAcquireStepLeaseAsync) || name == nameof(IFlowRunRuntimeStore.TryClaimStepAsync))
            {
                sim.OnCall = null;
                sim.RunIndexAlone(0, 0);
            }
        };

        // Act
        sim.RunIndexAlone(1, 0);
        Sweep(sim, flow);

        // Assert
        Assert.Single(sim.Executions);
        Assert.Single(sim.MessagesFor("a"));
        Assert.Null(await sim.Store.GetParkIdAsync(runId, "a"));
    }

    [Fact]
    public async Task AParkedStepWhoseStartFails_StaysInTheLedger_AndIsTriedAgain()
    {
        // Arrange
        var options = new ManifestPinningOptions { Enabled = true };
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9) { Pinning = options.PinAll() };
        sim.MissingTypes[0] = ["Extra"];
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Extra() });
        await sim.StartReplicaAsync(0, flow, recover: false);
        await sim.StartReplicaAsync(1, flow, recover: false);
        var runId = sim.Trigger(0);
        sim.RunAlone(0, "a");
        var parkId = await sim.Store.GetParkIdAsync(runId, "a");
        Sweep(sim, flow);

        // Act
        sim.ShouldFail = static (call, afterEffect) => call == nameof(IFlowRunStore.TryRecordLeasedStepStartAsync) && !afterEffect;
        sim.RunAlone(1, "a");
        sim.ShouldFail = null;
        var afterFailure = (await sim.Store.GetParkIdAsync(runId, "a"), await sim.Store.IsStepDispatchedAsync(runId, "a"), await sim.Store.IsStepClaimedAsync(runId, "a"));
        sim.StopReplica(0);
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal((parkId, true, false), afterFailure);
        Assert.Single(sim.Executions);
        Assert.Equal("Succeeded", sim.RunStatus(runId));
    }

    [Fact]
    public async Task AStepThatTheVersionDoesNotHave_IsSkipped_AndNotSentRound()
    {
        // Arrange - only a host that ignores pins sends one; the registered manifest is another one meanwhile
        var (sim, _, runId) = await StartAsync(new StepCollection { ["a"] = Work() });
        await sim.StartReplicaAsync(1, Flow(FlowId, "2", new StepCollection { ["a"] = Work(), ["ghost"] = Work("a") }), recover: false);
        await sim.Store.TryRecordDispatchAsync(runId, "ghost");
        sim.Redeliver(runId, "ghost");

        // Act
        sim.RunAlone(0, "ghost");
        var queued = sim.QueuedKeys;
        sim.Drain(workers: 1);

        // Assert
        Assert.DoesNotContain("ghost", queued);
        Assert.Equal(StepStatus.Skipped, sim.Statuses(runId)["ghost"]);
        Assert.Equal(["a"], sim.Executions.Select(e => e.Key));
        Assert.NotEqual("Running", sim.RunStatus(runId));
    }

    [Theory]
    [InlineData(false, RunBlockedReason.VersionMissing)]
    [InlineData(true, RunBlockedReason.IntegrityMismatch)]
    public async Task AVersionThatIsMissingOrDamaged_IsNotExecuted_AndTheRunGoesOnWhenItIsBack(bool damaged, RunBlockedReason expected)
    {
        // Arrange
        var (sim, _, runId) = await StartAsync(new StepCollection { ["a"] = Work(), ["b"] = Work("a") });
        var hash = (await sim.Store.GetRunPinAsync(runId)).ManifestHash!;
        var stored = (await sim.Store.GetVersionAsync(FlowId, hash))!;
        ReplaceVersion(sim.Store, stored, damaged ? stored with { SnapshotJson = stored.SnapshotJson.Replace("Work", "Gate", StringComparison.Ordinal) } : null);
        var other = Flow(FlowId, "2", new StepCollection { ["a"] = Work(), ["z"] = Work("a") });
        await sim.StartReplicaAsync(1, other, recover: false);

        // Act
        sim.RunAlone(1, "a");
        var blocked = Assert.Single((await sim.Store.GetBlockedRunsAsync(true, 10)).Items);
        var executed = sim.Executions.Count;
        ReplaceVersion(sim.Store, stored, stored);
        Sweep(sim, other);
        sim.StopReplica(0);
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal((expected, "a", 0), (blocked.Reason, blocked.StepKey, executed));
        Assert.Contains(hash, blocked.Detail, StringComparison.Ordinal);
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Equal(["a", "b"], sim.Executions.Select(e => e.Key));
    }

    [Fact]
    public async Task AfterAnUnpin_AParkedStepHasTheTypeAndInputsOfTheLatestManifest()
    {
        // Arrange
        var (sim, _, runId) = await StartAsync(new StepCollection { ["a"] = Extra(), ["b"] = Work("a") });
        sim.RunAlone(0, "a");
        var hash = (await sim.Store.GetRunPinAsync(runId)).ManifestHash!;
        var latest = new StepCollection { ["a"] = Work(), ["c"] = Work("a") };
        latest["a"].Inputs["v"] = 2;
        latest["c"].Inputs["v"] = 2;
        var flow = Flow(FlowId, "2", latest);
        await sim.StartReplicaAsync(0, flow, recover: false);
        sim.StopReplica(1);

        // Act
        Assert.Equal(UnpinRunResult.Unpinned, await sim.Store.TryUnpinRunAsync(runId, hash));
        sim.SweepParks(flow);
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Equal(["a", "c"], sim.Executions.Select(e => e.Key));
        Assert.All(sim.InputVersions, i => Assert.Equal(2, Convert.ToInt32(i.Version, System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelledRun_EndsAlthoughItsStepCannotRun(bool insideALoop)
    {
        // Arrange
        var body = insideALoop ? new StepCollection { ["each"] = Loop(2, new StepCollection { ["a"] = Extra() }), ["z"] = Work("each") } : new StepCollection { ["a"] = Extra(), ["z"] = Work("a") };
        var (sim, flow, runId) = await StartAsync(body);
        sim.StopReplica(1);
        sim.Drain(workers: 1);
        Assert.Equal(insideALoop ? 2 : 1, (await sim.Store.GetBlockedRunsAsync(true, 10)).TotalCount);
        sim.SweepParks(flow);

        // Act - nothing is due for minutes; the timeout sweep makes it due
        await sim.Store.RequestCancelAsync(runId, "test");
        sim.Sweep(0);
        sim.SweepParks(flow);
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal("Cancelled", sim.RunStatus(runId));
        Assert.DoesNotContain(sim.Statuses(runId), s => s.Value is StepStatus.Running or StepStatus.Pending);
        Assert.Empty(sim.Executions);
        Assert.Empty(sim.Violations);
    }

    [Fact]
    public async Task WhenTheRunIsNotToEndAfterAll_TheStepIsNotExecuted_AndNotLost()
    {
        // Arrange - by the clock of the store the run is out of time, by the clock of this process it is not
        var (sim, _, runId) = await StartAsync(new StepCollection { ["a"] = Extra() });
        await sim.Store.ExtendDeadlineAsync(runId, DateTimeOffset.UtcNow.AddMinutes(30));
        sim.Advance(TimeSpan.FromHours(1));

        // Act
        sim.RunAlone(0, "a");

        // Assert
        Assert.Empty(sim.Executions);
        Assert.Empty(sim.Statuses(runId));
        Assert.False(await sim.Store.IsStepClaimedAsync(runId, "a"));
        Assert.Single(sim.MessagesFor("a"));
        sim.RunAlone(1, "a");
        Assert.Equal("Succeeded", sim.RunStatus(runId));
    }

    [Fact]
    public async Task AFinishedStep_WhoseContinuationFailed_IsContinuedFromByAReplicaWithoutItsHandler()
    {
        // Arrange - the step is over, and nobody has gone on from it; its message is delivered again
        var (sim, _, runId) = await StartAsync(new StepCollection { ["a"] = Extra(), ["b"] = Work("a") });
        await sim.HoldOnAnotherWorkerAsync(runId, "a", outputJson: null);
        await sim.Store.RecordStepCompleteAsync(runId, "a", "Succeeded", null, null);

        // Act
        sim.RunAlone(0, "a");
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal(["b"], sim.Executions.Select(e => e.Key));
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Null(await sim.Store.GetParkIdAsync(runId, "a"));
    }

    [Fact]
    public async Task AFinishedStep_WhoseVersionIsMissing_IsContinuedFromOnceItIsBack()
    {
        // Arrange
        var (sim, _, runId) = await StartAsync(new StepCollection { ["a"] = Work(), ["b"] = Work("a") });
        var stored = (await sim.Store.GetVersionAsync(FlowId, (await sim.Store.GetRunPinAsync(runId)).ManifestHash!))!;
        await sim.HoldOnAnotherWorkerAsync(runId, "a", outputJson: null);
        await sim.Store.RecordStepCompleteAsync(runId, "a", "Succeeded", null, null);
        ReplaceVersion(sim.Store, stored, null);
        await sim.StartReplicaAsync(1, Flow(FlowId, "2", new StepCollection { ["c"] = Work() }), recover: false);
        sim.StopReplica(0);

        // Act
        sim.RunAlone(1, "a");
        var waiting = (sim.QueuedKeys, sim.Delays[^1]);
        ReplaceVersion(sim.Store, stored, stored);
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal(["a"], waiting.QueuedKeys);
        Assert.Equal(("a", TimeSpan.FromMinutes(1)), waiting.Item2);
        Assert.Equal(["b"], sim.Executions.Select(e => e.Key));
        Assert.Equal("Succeeded", sim.RunStatus(runId));
    }

    [Fact]
    public async Task AMessageStampedWithAnotherVersion_GetsTheInputsOfTheRunsOwn()
    {
        // Arrange
        var steps = new StepCollection { ["a"] = Work() };
        steps["a"].Inputs["v"] = 1;
        var (sim, _, runId) = await StartAsync(steps);
        var message = Assert.Single(sim.MessagesFor("a"));
        message.Inputs["v"] = 9;
        message.Inputs["__manifest"] = "another";

        // Act
        sim.RunAlone(0, "a");

        // Assert
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Equal(1L, Assert.Single(sim.InputVersions).Version);
    }

    [Fact]
    public async Task AMessageOfARunThatRetentionRemoved_IsDropped()
    {
        // Arrange
        var (sim, _, runId) = await StartAsync(new StepCollection { ["a"] = Work() });
        await sim.Store.CompleteRunAsync(runId, "Cancelled");
        await sim.Store.CleanupAsync(DateTimeOffset.UtcNow.AddMinutes(5), CancellationToken.None);

        // Act
        sim.Drain(workers: 1);

        // Assert
        Assert.Empty(sim.Executions);
        Assert.Empty(sim.Statuses(runId));
        Assert.Empty(sim.Violations);
    }

    [Fact]
    public async Task Report_IsRaisedOnce_AndTheRunTimesOutWhenItWasAskedTo()
    {
        // Arrange
        var options = new ManifestPinningOptions { ParkReportAfter = TimeSpan.FromMinutes(10), ParkTimeout = TimeSpan.FromHours(1) };
        var (sim, flow, runId) = await StartAsync(new StepCollection { ["a"] = Extra() }, options);
        sim.StopReplica(1);
        var events = new Events();
        sim.RunAlone(0, "a");

        // Act
        var reports = new List<int>();
        foreach (var minutes in new[] { 1, 10, 10 })
        {
            await PassAsync(minutes);
            reports.Add(events.Published.Count);
        }

        var before = sim.RunStatus(runId);
        await PassAsync(60);

        // Assert
        Assert.Equal([0, 1, 1], reports);
        var blocked = Assert.IsType<RunBlockedEvent>(events.Published[0]);
        Assert.Equal((runId, FlowId, "a", RunBlockedReason.MissingHandler, "Extra"), (blocked.RunId, blocked.FlowId, blocked.StepKey, blocked.Reason, blocked.Detail));
        Assert.Equal(("Running", "TimedOut"), (before, sim.RunStatus(runId)));
        Assert.Equal(StepStatus.Skipped, sim.Statuses(runId)["a"]);

        async Task PassAsync(int minutes)
        {
            sim.Advance(TimeSpan.FromMinutes(minutes));
            await new ParkedStepRecoverer(sim.Store, sim.Store, new FlowRegistry([flow]), sim.Dispatcher, sim.Outputs, events, options, NullLogger.Instance).RecoverAsync(CancellationToken.None);
            sim.Drain(workers: 1);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheReasonOfATimedOutRun_NamesTheHandler_ButNotTheHashOfAVersion(bool isVersionMissing)
    {
        // Arrange - whoever may see the run may read the reason, and the hash is for operators
        var options = new ManifestPinningOptions { ParkTimeout = TimeSpan.FromHours(1) };
        var (sim, flow, runId) = await StartAsync(new StepCollection { ["a"] = Extra() }, options);
        var hash = (await sim.Store.GetRunPinAsync(runId)).ManifestHash!;
        var registered = flow;
        if (isVersionMissing)
        {
            ReplaceVersion(sim.Store, (await sim.Store.GetVersionAsync(FlowId, hash))!, null);
            registered = Flow(FlowId, "2", new StepCollection { ["z"] = Work() });
            await sim.StartReplicaAsync(0, registered, recover: false);
        }

        sim.RunAlone(0, "a");
        sim.Advance(TimeSpan.FromHours(2));

        // Act
        await new ParkedStepRecoverer(sim.Store, sim.Store, new FlowRegistry([registered]), sim.Dispatcher, sim.Outputs, new Events(), options, NullLogger.Instance).RecoverAsync(CancellationToken.None);

        // Assert
        var control = (await sim.Store.GetRunControlAsync(runId))!;
        Assert.NotNull(control.TimedOutAtUtc);
        Assert.DoesNotContain(hash, control.CancelReason, StringComparison.Ordinal);
        Assert.Contains(isVersionMissing ? "VersionMissing" : "'Extra'", control.CancelReason, StringComparison.Ordinal);
    }

    /// <summary>Changes or removes a stored version behind the store's back, and gives it back.</summary>
    internal static void ReplaceVersion(InMemoryFlowRunStore store, FlowManifestVersion stored, FlowManifestVersion? replacement)
    {
        var versions = (System.Collections.IDictionary)typeof(InMemoryFlowRunStore)
            .GetField("_versions", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(store)!;
        var key = (stored.FlowId, stored.ManifestHash);
        versions.Remove(key);
        if (replacement is not null)
        {
            versions.Add(key, replacement);
        }
    }

    private sealed class Events : IFlowEventNotifier
    {
        public List<FlowLifecycleEvent> Published { get; } = [];

        public ValueTask PublishAsync(FlowLifecycleEvent evt, CancellationToken ct = default)
        {
            Published.Add(evt);
            return ValueTask.CompletedTask;
        }
    }
}
