using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.Hangfire;
using Hangfire;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using FlowOrchestrator.Core.Notifications;

namespace FlowOrchestrator.Hangfire.Tests;

public class HangfireFlowOrchestratorTests
{
    private readonly IStepDispatcher _dispatcher = Substitute.For<IStepDispatcher>();
    private readonly IStepExecutor _stepExecutor = Substitute.For<IStepExecutor>();
    private readonly IFlowStore _flowStore = Substitute.For<IFlowStore>();
    private readonly IFlowRunStore _runStore;
    private readonly IOutputsRepository _outputsRepo = Substitute.For<IOutputsRepository>();
    private readonly IExecutionContextAccessor _ctxAccessor = Substitute.For<IExecutionContextAccessor>();
    private FlowRegistry _flowRepo = FlowRegistry.Empty;
    private readonly ILogger<FlowOrchestratorEngine> _logger = Substitute.For<ILogger<FlowOrchestratorEngine>>();
    private readonly IFlowGraphPlanner _graphPlanner = new FlowGraphPlanner();

    public HangfireFlowOrchestratorTests()
    {
        _runStore = Substitute.For<IFlowRunStore>();
        // Phase 5: TryRecordDispatchAsync must return true by default so dispatch proceeds in all tests.
        _runStore.TryRecordDispatchAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs(Task.FromResult(true));
    }

    // FlowRegistry is an immutable snapshot, and these tests register their flow (CreateFlow) after
    // creating the SUT — so the adapter is rebuilt on each call against the current registry.
    private DeferredSut CreateSut(IFlowRunRuntimeStore? runtimeStore = null, IFlowRunControlStore? runControlStore = null)
        => new(() => BuildSut(runtimeStore, runControlStore));

    private HangfireFlowOrchestrator BuildSut(IFlowRunRuntimeStore? runtimeStore, IFlowRunControlStore? runControlStore)
    {
        // 2.0: the engine requires a runtime store and a control store (RequiredStore throws on
        // none), so tests that do not care get permissive defaults instead of an empty list.
        runtimeStore ??= DefaultRuntimeStore();
        runControlStore ??= Substitute.For<IFlowRunControlStore>();

        var engine = new FlowOrchestratorEngine(
            _dispatcher,
            _graphPlanner,
            _stepExecutor,
            _flowStore,
            _runStore,
            _outputsRepo,
            _ctxAccessor,
            _flowRepo,
            [runtimeStore],
            [runControlStore],
            new FlowRunControlOptions(),
            new FlowObservabilityOptions { EnableOpenTelemetry = false },
            new FlowOrchestratorTelemetry(),
            _logger,
            NoopFlowEventNotifier.Instance);
        return new HangfireFlowOrchestrator(engine, _flowRepo);
    }

    /// <summary>
    /// Answers the frontier reads (#189 P0-1) — keyed status read, open-row check, settled-iteration count —
    /// from the same status map the full read returns, so the engine sees one consistent run.
    /// </summary>
    private static void DeriveKeyedReads(IFlowRunRuntimeStore store, IReadOnlyDictionary<string, StepStatus> statuses)
    {
        store.GetStepStatusesAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyCollection<string>>())
            .Returns(call => (IReadOnlyDictionary<string, StepStatus>)call.Arg<IReadOnlyCollection<string>>()
                .Where(statuses.ContainsKey)
                .Distinct(StringComparer.Ordinal)
                .ToDictionary(key => key, key => statuses[key], StringComparer.Ordinal));
        store.HasRunningOrPendingStepAsync(Arg.Any<Guid>())
            .Returns(statuses.Values.Any(status => status is StepStatus.Running or StepStatus.Pending));
        store.CountSettledIterationsAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<IReadOnlyCollection<string>>())
            .Returns(call => Enumerable.Range(0, call.ArgAt<int>(2)).Count(index => call.ArgAt<IReadOnlyCollection<string>>(3).All(child =>
                statuses.TryGetValue($"{call.ArgAt<string>(1)}.{index}.{child}", out var status)
                && status is StepStatus.Succeeded or StepStatus.Failed or StepStatus.Skipped)));
    }

    /// <summary>
    /// A runtime store that lets every step claim and reports the given step statuses
    /// (none by default), for tests that do not exercise the claim guard or the graph.
    /// </summary>
    private static IFlowRunRuntimeStore DefaultRuntimeStore(IReadOnlyDictionary<string, StepStatus>? statuses = null)
    {
        var store = Substitute.For<IFlowRunRuntimeStore>();
        store.GetStepStatusesAsync(Arg.Any<Guid>())
            .Returns(statuses ?? new Dictionary<string, StepStatus>());
        DeriveKeyedReads(store, statuses ?? new Dictionary<string, StepStatus>());
        store.GetClaimedStepKeysAsync(Arg.Any<Guid>())
            .Returns((IReadOnlyCollection<string>)Array.Empty<string>());
        store.TryClaimStepAsync(Arg.Any<Guid>(), Arg.Any<string>()).Returns(true);
        store.GetRunStatusAsync(Arg.Any<Guid>()).Returns(default(string?));
        return store;
    }

    private IFlowDefinition CreateFlow()
    {
        var flow = Substitute.For<IFlowDefinition>();
        flow.Id.Returns(Guid.NewGuid());
        flow.Manifest.Returns(new FlowManifest
        {
            Steps = new StepCollection
            {
                ["step1"] = new StepMetadata { Type = "LogMessage" }
            }
        });
        // Register with the FlowRegistry so HangfireFlowOrchestrator can resolve it from flow.Id.
        RegisterFlowWithRepo(flow);
        return flow;
    }

    private readonly List<IFlowDefinition> _registeredFlows = new();

    private void RegisterFlowWithRepo(IFlowDefinition flow)
    {
        if (!_registeredFlows.Any(f => f.Id == flow.Id))
        {
            _registeredFlows.Add(flow);
        }
        IReadOnlyList<IFlowDefinition> snapshot = _registeredFlows.ToList();
        _flowRepo = new FlowRegistry(snapshot);
    }

    [Fact]
    public async Task TriggerAsync_AssignsRunId_WhenEmpty()
    {
        // Arrange
        var sut = CreateSut();
        var flow = CreateFlow();
        _runStore.StartRunAsync(default, default!, default, default!, default, default, default)
            .ReturnsForAnyArgs(new FlowRunRecord());

        var ctx = new TriggerContext
        {
            RunId = Guid.Empty,
            Flow = flow,
            Trigger = new Trigger("manual", "Manual", null)
        };

        // Act
        await sut.TriggerAsync(ctx);

        // Assert
        Assert.NotEqual(Guid.Empty, ctx.RunId);
    }

    [Fact]
    public async Task TriggerAsync_StartsRunInStore_AndEnqueuesEntryStep()
    {
        // Arrange
        var sut = CreateSut();
        var flow = CreateFlow();
        var runId = Guid.NewGuid();

        _runStore.StartRunAsync(default, default!, default, default!, default, default, default)
            .ReturnsForAnyArgs(new FlowRunRecord());

        var ctx = new TriggerContext
        {
            RunId = runId,
            Flow = flow,
            Trigger = new Trigger("manual", "Manual", null)
        };

        // Act
        await sut.TriggerAsync(ctx);

        // Assert
        await _runStore.Received(1).StartRunAsync(
            flow.Id,
            Arg.Any<string>(),
            runId,
            "manual",
            Arg.Any<string?>(),
            Arg.Any<string?>(),
            Arg.Any<Guid?>());
        Assert.NotEmpty(_dispatcher.ReceivedCalls());
    }

    [Fact]
    public async Task TriggerAsync_ClearsContextAccessor()
    {
        // Arrange
        var sut = CreateSut();
        var flow = CreateFlow();
        _runStore.StartRunAsync(default, default!, default, default!, default, default, default)
            .ReturnsForAnyArgs(new FlowRunRecord());

        var ctx = new TriggerContext
        {
            RunId = Guid.NewGuid(),
            Flow = flow,
            Trigger = new Trigger("manual", "Manual", null)
        };

        // Act
        await sut.TriggerAsync(ctx);

        // Assert
        Assert.Null(_ctxAccessor.CurrentContext);
    }

    [Fact]
    public async Task RunStepAsync_ExecutesStepAndSavesOutput()
    {
        // Arrange — the store already holds step1 as Succeeded by the time the
        // graph continuation reads it, so the continuation must not re-dispatch it.
        var sut = CreateSut(DefaultRuntimeStore(new Dictionary<string, StepStatus> { ["step1"] = StepStatus.Succeeded }));
        var flow = CreateFlow();
        var ctx = new Core.Execution.ExecutionContext { RunId = Guid.NewGuid() };
        var step = new StepInstance("step1", "LogMessage") { RunId = ctx.RunId };

        var stepResult = new StepResult { Key = "step1", Status = StepStatus.Succeeded, Result = "ok" };
        _stepExecutor.ExecuteAsync(ctx, flow, step).Returns(stepResult);

        // Act
        await sut.RunStepAsync(ctx, flow.Id, step);

        // Assert
        await _outputsRepo.Received(1).SaveStepOutputAsync(ctx, flow, step, stepResult);
    }

    [Fact]
    public async Task RunStepAsync_PendingStatus_ReschedulesCurrentStep()
    {
        // Arrange
        var sut = CreateSut();
        var flow = CreateFlow();
        var ctx = new Core.Execution.ExecutionContext { RunId = Guid.NewGuid() };
        var step = new StepInstance("step1", "LogMessage") { RunId = ctx.RunId };

        var stepResult = new StepResult
        {
            Key = "step1",
            Status = StepStatus.Pending,
            DelayNextStep = TimeSpan.FromSeconds(3)
        };
        _stepExecutor.ExecuteAsync(ctx, flow, step).Returns(stepResult);

        // Act
        await sut.RunStepAsync(ctx, flow.Id, step);

        // Assert
        await _runStore.Received(1).RecordStepCompleteAsync(
            ctx.RunId, "step1", "Pending", Arg.Any<string?>(), Arg.Any<string?>());
        Assert.NotEmpty(_dispatcher.ReceivedCalls());
    }

    [Fact]
    public async Task RunStepAsync_CompletesRunWhenNoStepRemains()
    {
        // Arrange — single-step flow; once step1 has Succeeded the graph has nothing left to run.
        var sut = CreateSut(DefaultRuntimeStore(new Dictionary<string, StepStatus> { ["step1"] = StepStatus.Succeeded }));
        var flow = CreateFlow();
        var ctx = new Core.Execution.ExecutionContext { RunId = Guid.NewGuid() };
        var step = new StepInstance("step1", "LogMessage") { RunId = ctx.RunId };

        var stepResult = new StepResult { Key = "step1", Status = StepStatus.Succeeded };
        _stepExecutor.ExecuteAsync(ctx, flow, step).Returns(stepResult);

        // Act
        await sut.RunStepAsync(ctx, flow.Id, step);

        // Assert
        await _runStore.Received(1).TryCompleteRunAsync(Arg.Is<RunCompletion>(c => c.RunId == ctx.RunId && c.Status == "Succeeded"));
    }

    [Fact]
    public async Task RunStepAsync_ReThrowTrue_ThrowsException()
    {
        // Arrange — step1 is recorded Failed before the continuation reads the graph.
        var sut = CreateSut(DefaultRuntimeStore(new Dictionary<string, StepStatus> { ["step1"] = StepStatus.Failed }));
        var flow = CreateFlow();
        var ctx = new Core.Execution.ExecutionContext { RunId = Guid.NewGuid() };
        var step = new StepInstance("step1", "LogMessage") { RunId = ctx.RunId };

        var stepResult = new StepResult { Key = "step1", Status = StepStatus.Failed, ReThrow = true, FailedReason = "critical" };
        _stepExecutor.ExecuteAsync(ctx, flow, step).Returns(stepResult);

        // Act
        var act = () => sut.RunStepAsync(ctx, flow.Id, step).AsTask();

        // Assert
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(act);
        Assert.Contains("critical", ex.Message);
    }

    [Fact]
    public async Task TriggerAsync_RunStoreFailure_FailsTheJob_AndSendsNoStep()
    {
        // Arrange
        var sut = CreateSut();
        var flow = CreateFlow();

        _runStore.StartRunAsync(default, default!, default, default!, default, default)
            .ThrowsAsyncForAnyArgs(new Exception("DB down"));

        var ctx = new TriggerContext
        {
            RunId = Guid.NewGuid(),
            Flow = flow,
            Trigger = new Trigger("manual", "Manual", null)
        };

        // Act - Hangfire runs a job that fails again.
        var ex = await Record.ExceptionAsync(() => sut.TriggerAsync(ctx).AsTask());

        // Assert
        Assert.Equal("DB down", ex?.Message);
        Assert.Empty(_dispatcher.ReceivedCalls());
    }

    [Fact]
    public async Task TriggerAsync_IdempotencyDuplicate_ReturnsExistingRun()
    {
        // Arrange
        var controlStore = Substitute.For<IFlowRunControlStore>();
        var existingRunId = Guid.NewGuid();
        controlStore.FindRunIdByIdempotencyKeyAsync(Arg.Any<Guid>(), "manual", "dup-key")
            .Returns(existingRunId);

        // The run has begun; before that, nobody could tell whether it ever will.
        var sut = CreateSut(DefaultRuntimeStore(new Dictionary<string, StepStatus> { ["step1"] = StepStatus.Running }), controlStore);
        var flow = CreateFlow();
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Idempotency-Key"] = "dup-key"
        };
        var ctx = new TriggerContext
        {
            RunId = Guid.NewGuid(),
            Flow = flow,
            Trigger = new Trigger("manual", "Manual", null, headers)
        };

        // Act
        var result = await sut.TriggerAsync(ctx);

        // Assert
        Assert.Equal(existingRunId, ctx.RunId);
        Assert.NotNull(result);
        Assert.Empty(_dispatcher.ReceivedCalls());
    }

    [Fact]
    public async Task RunStepAsync_CancelRequested_SkipsStepAndCompletesRun()
    {
        // Arrange
        var runtimeStore = Substitute.For<IFlowRunRuntimeStore>();
        runtimeStore.GetStepStatusesAsync(Arg.Any<Guid>())
            .Returns(new Dictionary<string, StepStatus>());
        DeriveKeyedReads(runtimeStore, new Dictionary<string, StepStatus>());
        runtimeStore.GetClaimedStepKeysAsync(Arg.Any<Guid>())
            .Returns(Array.Empty<string>());
        // v1.22+: claim is at execute-time; the current step must claim true to actually execute.
        // The downstream cascade behavior is controlled by the statuses dict, not by claim.
        runtimeStore.TryClaimStepAsync(Arg.Any<Guid>(), Arg.Any<string>()).Returns(true);

        var controlStore = Substitute.For<IFlowRunControlStore>();
        controlStore.GetRunControlAsync(Arg.Any<Guid>())
            .Returns(new FlowRunControlRecord { RunId = Guid.NewGuid(), CancelRequested = true });

        var sut = CreateSut(runtimeStore, controlStore);
        var flow = CreateFlow();
        var ctx = new Core.Execution.ExecutionContext { RunId = Guid.NewGuid() };
        var step = new StepInstance("step1", "LogMessage") { RunId = ctx.RunId };

        // Act
        await sut.RunStepAsync(ctx, flow.Id, step);

        // Assert
        await _runStore.Received(1).TryCompleteRunAsync(Arg.Is<RunCompletion>(c => c.RunId == ctx.RunId && c.Status == "Cancelled"));
    }

    [Fact]
    public async Task RunStepAsync_RunStatusIsFailed_WhenFailedStepHasBlockedDownstream()
    {
        // Arrange: two-step flow where step1 fails and step2 is already Skipped (Blocked).
        // The run-level status must be "Failed", not "Skipped" — a real step crash should not
        // be masked by downstream skip propagation.
        var runtimeStore = Substitute.For<IFlowRunRuntimeStore>();
        var sut = CreateSut(runtimeStore: runtimeStore);

        var flow = Substitute.For<IFlowDefinition>();
        flow.Id.Returns(Guid.NewGuid());
        flow.Manifest.Returns(new FlowManifest
        {
            Steps = new StepCollection
            {
                ["step1"] = new StepMetadata { Type = "SimulatedFailure" },
                ["step2"] = new StepMetadata
                {
                    Type = "LogMessage",
                    // step2 only runs after step1 Succeeded — so it becomes Blocked when step1 fails
                    RunAfter = new RunAfterCollection { ["step1"] = [StepStatus.Succeeded] }
                }
            }
        });
        RegisterFlowWithRepo(flow);

        var runId = Guid.NewGuid();
        var ctx = new Core.Execution.ExecutionContext { RunId = runId };
        var step = new StepInstance("step1", "SimulatedFailure") { RunId = runId };

        var failedResult = new StepResult { Key = "step1", Status = StepStatus.Failed, FailedReason = "Input validation failed." };
        _stepExecutor.ExecuteAsync(ctx, flow, step).Returns(failedResult);

        IReadOnlyDictionary<string, StepStatus> statuses = new Dictionary<string, StepStatus>
        {
            ["step1"] = StepStatus.Failed,
            ["step2"] = StepStatus.Skipped
        };
        runtimeStore.GetStepStatusesAsync(runId).Returns(statuses);
        DeriveKeyedReads(runtimeStore, statuses);
        runtimeStore.GetClaimedStepKeysAsync(runId).Returns((IReadOnlyCollection<string>)Array.Empty<string>());
        // v1.22+: claim is at execute-time; the current step must claim true to actually execute.
        // Downstream-blocking is controlled by the statuses dict above, not by the claim.
        runtimeStore.TryClaimStepAsync(runId, Arg.Any<string>()).Returns(true);
        runtimeStore.GetRunStatusAsync(runId).Returns(default(string?));

        // Act
        await sut.RunStepAsync(ctx, flow.Id, step);

        // Assert: run must complete as Failed, not Skipped
        await _runStore.Received(1).TryCompleteRunAsync(Arg.Is<RunCompletion>(c => c.RunId == runId && c.Status == "Failed"));
    }

    [Fact]
    public async Task RunStepAsync_RunStatusIsSkipped_WhenAllLeafStepsAreSkipped()
    {
        // Arrange: linear chain A→B→C→D where D only fires on C's failure.
        // C succeeds → D is Skipped. D is the only leaf (no step depends on it).
        // ALL leaf steps are Skipped → run-level status must be "Skipped", not "Succeeded".
        var runtimeStore = Substitute.For<IFlowRunRuntimeStore>();
        var sut = CreateSut(runtimeStore: runtimeStore);

        var flow = Substitute.For<IFlowDefinition>();
        flow.Id.Returns(Guid.NewGuid());
        flow.Manifest.Returns(new FlowManifest
        {
            Steps = new StepCollection
            {
                ["step_a"] = new StepMetadata { Type = "LogMessage" },
                ["step_b"] = new StepMetadata
                {
                    Type = "LogMessage",
                    RunAfter = new RunAfterCollection { ["step_a"] = [StepStatus.Succeeded] }
                },
                ["step_c"] = new StepMetadata
                {
                    Type = "LogMessage",
                    RunAfter = new RunAfterCollection { ["step_b"] = [StepStatus.Succeeded] }
                },
                ["step_d"] = new StepMetadata
                {
                    Type = "LogMessage",
                    RunAfter = new RunAfterCollection { ["step_c"] = [StepStatus.Failed] }
                }
            }
        });
        RegisterFlowWithRepo(flow);

        var runId = Guid.NewGuid();
        var ctx = new Core.Execution.ExecutionContext { RunId = runId };
        var step = new StepInstance("step_c", "LogMessage") { RunId = runId };

        var succeededResult = new StepResult { Key = "step_c", Status = StepStatus.Succeeded };
        _stepExecutor.ExecuteAsync(ctx, flow, step).Returns(succeededResult);

        IReadOnlyDictionary<string, StepStatus> statuses = new Dictionary<string, StepStatus>
        {
            ["step_a"] = StepStatus.Succeeded,
            ["step_b"] = StepStatus.Succeeded,
            ["step_c"] = StepStatus.Succeeded,
            ["step_d"] = StepStatus.Skipped
        };
        runtimeStore.GetStepStatusesAsync(runId).Returns(statuses);
        DeriveKeyedReads(runtimeStore, statuses);
        runtimeStore.GetClaimedStepKeysAsync(runId).Returns((IReadOnlyCollection<string>)Array.Empty<string>());
        // v1.22+: claim is at execute-time; the current step must claim true to actually execute.
        // Downstream-blocking is controlled by the statuses dict above, not by the claim.
        runtimeStore.TryClaimStepAsync(runId, Arg.Any<string>()).Returns(true);
        runtimeStore.GetRunStatusAsync(runId).Returns(default(string?));

        // Act
        await sut.RunStepAsync(ctx, flow.Id, step);

        // Assert: all leaves Skipped → run = Skipped, not Succeeded
        await _runStore.Received(1).TryCompleteRunAsync(Arg.Is<RunCompletion>(c => c.RunId == runId && c.Status == "Skipped"));
    }

    [Fact]
    public async Task RunStepAsync_RunStatusIsSucceeded_WhenSomeLeafSucceededAndSomeSkipped()
    {
        // Arrange: flow with two leaves — one Succeeded, one Skipped.
        // Rule: only ALL-leaves-skipped triggers run-level Skipped.
        // Mixed leaves → run = Succeeded.
        var runtimeStore = Substitute.For<IFlowRunRuntimeStore>();
        var sut = CreateSut(runtimeStore: runtimeStore);

        var flow = Substitute.For<IFlowDefinition>();
        flow.Id.Returns(Guid.NewGuid());
        flow.Manifest.Returns(new FlowManifest
        {
            Steps = new StepCollection
            {
                ["start"] = new StepMetadata { Type = "LogMessage" },
                ["happy_path"] = new StepMetadata
                {
                    Type = "LogMessage",
                    RunAfter = new RunAfterCollection { ["start"] = [StepStatus.Succeeded] }
                },
                ["error_handler"] = new StepMetadata
                {
                    Type = "LogMessage",
                    RunAfter = new RunAfterCollection { ["start"] = [StepStatus.Failed] }
                }
            }
        });
        RegisterFlowWithRepo(flow);

        var runId = Guid.NewGuid();
        var ctx = new Core.Execution.ExecutionContext { RunId = runId };
        var step = new StepInstance("happy_path", "LogMessage") { RunId = runId };

        var succeededResult = new StepResult { Key = "happy_path", Status = StepStatus.Succeeded };
        _stepExecutor.ExecuteAsync(ctx, flow, step).Returns(succeededResult);

        IReadOnlyDictionary<string, StepStatus> statuses = new Dictionary<string, StepStatus>
        {
            ["start"]         = StepStatus.Succeeded,
            ["happy_path"]    = StepStatus.Succeeded,
            ["error_handler"] = StepStatus.Skipped
        };
        runtimeStore.GetStepStatusesAsync(runId).Returns(statuses);
        DeriveKeyedReads(runtimeStore, statuses);
        runtimeStore.GetClaimedStepKeysAsync(runId).Returns((IReadOnlyCollection<string>)Array.Empty<string>());
        // v1.22+: claim is at execute-time; the current step must claim true to actually execute.
        // Downstream-blocking is controlled by the statuses dict above, not by the claim.
        runtimeStore.TryClaimStepAsync(runId, Arg.Any<string>()).Returns(true);
        runtimeStore.GetRunStatusAsync(runId).Returns(default(string?));

        // Act
        await sut.RunStepAsync(ctx, flow.Id, step);

        // Assert: mixed leaves (one Succeeded, one Skipped) → run = Succeeded
        await _runStore.Received(1).TryCompleteRunAsync(Arg.Is<RunCompletion>(c => c.RunId == runId && c.Status == "Succeeded"));
    }

    [Fact]
    public async Task RunStepAsync_WithDispatchHint_Spawn_DispatchesChildren()
    {
        // Arrange: step returns a DispatchHint with two dynamic children (ForEach-style fan-out).
        // The static DAG's only step has already run, so the graph continuation has nothing of
        // its own to dispatch and every dispatcher call below comes from the hint.
        var sut = CreateSut(DefaultRuntimeStore(new Dictionary<string, StepStatus> { ["step1"] = StepStatus.Succeeded }));
        var flow = CreateFlow();
        var ctx = new Core.Execution.ExecutionContext { RunId = Guid.NewGuid() };
        var step = new StepInstance("loop1", "ForEach") { RunId = ctx.RunId };

        var hint = new StepDispatchHint(
        [
            new StepDispatchRequest("loop1.0.child", "DoWork", new Dictionary<string, object?> { ["__loopIndex"] = 0 }),
            new StepDispatchRequest("loop1.1.child", "DoWork", new Dictionary<string, object?> { ["__loopIndex"] = 1 }, TimeSpan.FromMilliseconds(100))
        ]);

        var stepResult = new StepResult { Key = "loop1", Status = StepStatus.Succeeded, DispatchHint = hint };
        _stepExecutor.ExecuteAsync(ctx, flow, step).Returns(stepResult);

        await sut.RunStepAsync(ctx, flow.Id, step);

        // Should dispatch one immediate + one delayed child
        var calls = _dispatcher.ReceivedCalls().ToList();
        Assert.Equal(2, calls.Count);
        Assert.Contains(calls, c => c.GetMethodInfo().Name == nameof(IStepDispatcher.EnqueueStepAsync));
        Assert.Contains(calls, c => c.GetMethodInfo().Name == nameof(IStepDispatcher.ScheduleStepAsync));
    }

    [Fact]
    public async Task RunStepAsync_WithDispatchHint_TargetingStaticDagStep_Throws()
    {
        // Arrange: hint targets "step1" which exists in the static DAG — this is illegal.
        var sut = CreateSut();
        var flow = CreateFlow();   // CreateFlow() has "step1" in its manifest
        var ctx = new Core.Execution.ExecutionContext { RunId = Guid.NewGuid() };
        var step = new StepInstance("loop1", "ForEach") { RunId = ctx.RunId };

        var hint = new StepDispatchHint(
        [
            new StepDispatchRequest("step1", "LogMessage", new Dictionary<string, object?>())
        ]);

        var stepResult = new StepResult { Key = "loop1", Status = StepStatus.Succeeded, DispatchHint = hint };
        _stepExecutor.ExecuteAsync(ctx, flow, step).Returns(stepResult);

        var act = () => sut.RunStepAsync(ctx, flow.Id, step).AsTask();

        // Act + Assert
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(act);
        Assert.Contains("static DAG", ex.Message);
        Assert.Contains("step1", ex.Message);
    }

    /// <summary>
    /// Drives the adapter through the in-process <c>RunStepAsync(ctx, flowId, step)</c> overload so the
    /// engine receives the exact context / step instances the executor substitute is arranged on.
    /// The serialised <see cref="HangfireStepEnvelope"/> path is covered by <c>HangfireStepEnvelopeTests</c>.
    /// </summary>
    private sealed class DeferredSut(Func<HangfireFlowOrchestrator> build)
    {
        public ValueTask<object?> TriggerAsync(ITriggerContext ctx) => build().TriggerAsync(ctx);

#pragma warning disable CS0618 // the back-compat overload for pre-2.0 job payloads is what these tests exercise
        public ValueTask<object?> RunStepAsync(IExecutionContext ctx, Guid flowId, IStepInstance step)
            => build().RunStepAsync(ctx, flowId, step);
#pragma warning restore CS0618
    }
}
