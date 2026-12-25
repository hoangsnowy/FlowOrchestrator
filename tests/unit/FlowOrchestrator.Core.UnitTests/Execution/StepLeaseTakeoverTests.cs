using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Hosting.Internal;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using Microsoft.Extensions.Logging;
using NSubstitute;
using CoreExecutionContext = FlowOrchestrator.Core.Execution.ExecutionContext;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// RFC 2.0 C1: a worker killed mid-handler left a claim that never expired, so every redelivery of the step
/// exited as a duplicate and the run stayed Running for ever (stress harness: 23 of 600 runs on SQL Server +
/// Hangfire, 10 on PostgreSQL + Hangfire, 9 on Service Bus). A step is now claimed under a lease that another
/// delivery takes over once it expires, every write of the old attempt is fenced, and a sweep redelivers steps
/// whose lease expired.
/// </summary>
/// <remarks>
/// Two engines share one store and one outputs repository — two replicas. The "dead" worker is an attempt whose
/// handler never returns while nothing renews its lease (no renewal loop runs in these tests; the keeper is
/// driven by hand), and the clock is the store's, so expiry is deterministic.
/// </remarks>
public sealed class StepLeaseTakeoverTests
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(60);

    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryFlowRunStore _store = new();
    private readonly InMemoryOutputsRepository _outputs = new();
    private readonly IFlowDefinition _flow;
    private readonly Guid _runId = Guid.NewGuid();
    private readonly HangingThenSucceedingExecutor _executor = new();

    /// <summary>Builds the one-step flow and starts its run.</summary>
    public StepLeaseTakeoverTests()
    {
        _store.Clock = _clock;
        _flow = Substitute.For<IFlowDefinition>();
        _flow.Id.Returns(Guid.NewGuid());
        _flow.Manifest.Returns(new FlowManifest
        {
            Triggers = new FlowTriggerCollection { ["manual"] = new TriggerMetadata { Type = TriggerType.Manual } },
            Steps = new StepCollection { ["work"] = new StepMetadata { Type = "Work" } }
        });
        _store.StartRunAsync(_flow.Id, "LeaseFlow", _runId, "manual", null, null).GetAwaiter().GetResult();
    }

    /// <summary>A clock the test moves by hand.</summary>
    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;
    }

    /// <summary>
    /// Returns a result per invocation: the first call blocks until <see cref="ReleaseFirst"/> — the attempt of a
    /// worker that died, or stalled — and every later call succeeds at once.
    /// </summary>
    private sealed class HangingThenSucceedingExecutor : IStepExecutor
    {
        private readonly TaskCompletionSource _firstEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<IStepResult> _firstResult = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task FirstEntered => _firstEntered.Task;

        public void ReleaseFirst(IStepResult result) => _firstResult.TrySetResult(result);

        public async ValueTask<IStepResult> ExecuteAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                _firstEntered.TrySetResult();
                return await _firstResult.Task.ConfigureAwait(false);
            }

            return new StepResult { Key = step.Key, Status = StepStatus.Succeeded, Result = new { by = "replacement" } };
        }
    }

    private FlowOrchestratorEngine CreateEngine(
        StepLeaseKeeper? keeper, ILogger<FlowOrchestratorEngine>? logger = null, IFlowRunStore? runStore = null, IFlowRunControlStore? controlStore = null, bool hasSweep = true,
        IStepDispatcher? dispatcher = null) => new(
        dispatcher ?? Substitute.For<IStepDispatcher>(),
        new FlowGraphPlanner(),
        _executor,
        Substitute.For<IFlowStore>(),
        runStore ?? _store,
        _outputs,
        Substitute.For<IExecutionContextAccessor>(),
        new FlowRegistry([_flow]),
        [_store],
        [controlStore ?? _store],
        hasSweep ? new FlowRunControlOptions() : new FlowRunControlOptions { UnsentDispatchTimeout = null },
        new FlowObservabilityOptions { EnableOpenTelemetry = false },
        new FlowOrchestratorTelemetry(),
        logger ?? Substitute.For<ILogger<FlowOrchestratorEngine>>(),
        NoopFlowEventNotifier.Instance,
        signalStore: null,
        leaseKeeper: keeper);

    private static StepLeaseKeeper NewKeeper() => new(new FlowRunControlOptions { StepLeaseDuration = LeaseDuration });

    private Task<object?> RunAsync(FlowOrchestratorEngine engine) =>
        engine.RunStepAsync(new CoreExecutionContext { RunId = _runId }, _flow, new StepInstance("work", "Work") { RunId = _runId }).AsTask();

    private async Task<string?> StepStatusAsync() => (await _store.GetStepAsync(_runId, "work"))?.Status;

    [Fact]
    public async Task WorkerDiedMidHandler_RedeliveryAfterTheLeaseExpired_RunsTheStepAndClosesTheRun()
    {
        // Arrange — replica A wins the step and its handler never returns; nothing renews A's lease.
        var replicaA = CreateEngine(NewKeeper());
        var replicaB = CreateEngine(NewKeeper());
        var deadAttempt = RunAsync(replicaA);
        await _executor.FirstEntered.WaitAsync(TimeSpan.FromSeconds(30));

        // Act — the runtime redelivers the step once the lease has expired.
        _clock.Advance(LeaseDuration + TimeSpan.FromSeconds(1));
        await RunAsync(replicaB);

        // Assert — the step ran again and the run closed.
        Assert.Equal(2, _executor.Calls);
        Assert.Equal(nameof(StepStatus.Succeeded), await StepStatusAsync());
        Assert.Equal("Succeeded", await _store.GetRunStatusAsync(_runId));
        Assert.False(deadAttempt.IsCompleted);
    }

    [Theory]
    [InlineData("its worker died", null, true)]
    [InlineData("it waits", FlowOrchestratorEngine.RecheckInput, false)]
    [InlineData("it waits, and startup recovery sends it again", null, false)]
    [InlineData("it failed, and an operator retries it", FlowOrchestratorEngine.RetryInput, false)]
    public async Task NextAttempt_IsReportedAsATakeover_OnlyWhenTheWorkerBeforeItHasDied(string before, string? mark, bool isReported)
    {
        // Arrange — the step was started once
        var earlier = await _store.TryAcquireStepLeaseAsync(_runId, "work", "earlier", LeaseDuration);
        await _store.RecordStepStartAsync(_runId, "work", "Work", null, null);
        if (before == "its worker died")
        {
            _clock.Advance(LeaseDuration + TimeSpan.FromSeconds(1));
        }
        else if (before.StartsWith("it waits", StringComparison.Ordinal))
        {
            await _store.RecordStepCompleteAsync(_runId, "work", nameof(StepStatus.Pending), null, null);
            await _store.ReleaseStepLeaseAsync(earlier!);
        }
        else
        {
            await _store.RecordStepCompleteAsync(_runId, "work", nameof(StepStatus.Failed), null, null);
            await _store.TryRetryStepAsync(new StepRetry(_runId, "work"));
        }

        _executor.ReleaseFirst(new StepResult { Key = "work", Status = StepStatus.Succeeded });
        var logger = Substitute.For<ILogger<FlowOrchestratorEngine>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var message = new StepInstance("work", "Work") { RunId = _runId, Inputs = mark is null ? [] : new Dictionary<string, object?> { [mark] = true } };

        // Act
        await CreateEngine(NewKeeper(), logger).RunStepAsync(new CoreExecutionContext { RunId = _runId }, _flow, message);

        // Assert
        Assert.Equal(1, _executor.Calls);
        Assert.Equal(isReported, logger.ReceivedCalls().Any(call => call.GetMethodInfo().Name == nameof(ILogger.Log) && call.GetArguments()[1] is EventId { Id: 3030 }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TakeoverThatCannotStart_WhenTheQueueGivesUp_LeavesTheStepToTheSweep(bool failsAtTheStartWrite)
    {
        // Arrange — the step was sent and started, its worker died, and the database fails right after the next one has taken the step over. Its message does not come again.
        var token = Guid.NewGuid();
        await _store.TryRecordDispatchAsync(_runId, "work", token, CancellationToken.None);
        await _store.AnnotateDispatchAsync(_runId, "work", token, "job", CancellationToken.None);
        await _store.TryAcquireStepLeaseAsync(_runId, "work", "earlier", LeaseDuration);
        await _store.RecordStepStartAsync(_runId, "work", "Work", null, null);
        _clock.Advance(LeaseDuration + TimeSpan.FromSeconds(1));
        var runStore = new FaultInjectingRunStore(_store);
        var controlStore = Substitute.For<IFlowRunControlStore>();
        if (failsAtTheStartWrite)
        {
            runStore.FailNextStepStart("work", new TimeoutException("start"));
        }
        else
        {
            controlStore.GetRunControlAsync(_runId).Returns(Task.FromException<FlowRunControlRecord?>(new TimeoutException("control")));
        }

        // Act
        var failure = await Record.ExceptionAsync(() => RunAsync(CreateEngine(NewKeeper(), runStore: runStore, controlStore: controlStore)));
        _clock.Advance(TimeSpan.FromMinutes(2));
        var unsent = await _store.LeaseUnsentDispatchesAsync([_flow.Id], TimeSpan.FromMinutes(1), 10, CancellationToken.None);
        var expired = await _store.LeaseExpiredStepLeasesAsync([_flow.Id], TimeSpan.FromMinutes(1), 10);

        // Assert
        Assert.IsType<TimeoutException>(failure);
        Assert.Equal(0, _executor.Calls);
        Assert.Equal(["work"], unsent.Select(row => row.StepKey).Concat(expired.Select(row => row.StepKey)));
    }

    /// <summary>The attempt before may have left work undone. Whoever ends the step has to know, also when it waits first.</summary>
    [Fact]
    public async Task StepTakenOverFromAnUnfinishedAttempt_ThatGoesToSleep_IsSentWithTheMarkOfARetry()
    {
        // Arrange
        await _store.TryAcquireStepLeaseAsync(_runId, "work", "earlier", LeaseDuration);
        await _store.RecordStepStartAsync(_runId, "work", "Work", null, null);
        _clock.Advance(LeaseDuration + TimeSpan.FromSeconds(1));
        _executor.ReleaseFirst(new StepResult { Key = "work", Status = StepStatus.Pending, DelayNextStep = TimeSpan.FromMinutes(1) });
        var dispatcher = Substitute.For<IStepDispatcher>();

        // Act
        await RunAsync(CreateEngine(NewKeeper(), dispatcher: dispatcher));

        // Assert
        await dispatcher.Received(1).ScheduleStepAsync(
            Arg.Any<IExecutionContext>(), _flow,
            Arg.Is<IStepInstance>(step => step!.Inputs.ContainsKey(FlowOrchestratorEngine.RetryInput) && step.Inputs.ContainsKey(FlowOrchestratorEngine.RecheckInput)),
            Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// The message of a signal does not know that its step was retried, and that the attempt before may have left work undone. The fence does: a step that was not retried has had one attempt.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task SignalThatWakesARetriedStep_CarriesTheMarkOfTheRetryOn(int attemptsBefore, bool isMarked)
    {
        // Arrange
        for (var i = 0; i < attemptsBefore; i++)
        {
            var lease = await _store.TryAcquireStepLeaseAsync(_runId, "work", "earlier", LeaseDuration);
            await _store.ReleaseStepLeaseAsync(lease!);
        }

        await _store.RecordStepStartAsync(_runId, "work", WaitForSignalHandler.StepTypeName, null, null);
        await _store.RecordStepCompleteAsync(_runId, "work", nameof(StepStatus.Pending), null, null);
        _executor.ReleaseFirst(new StepResult { Key = "work", Status = StepStatus.Pending, DelayNextStep = TimeSpan.FromMinutes(1) });
        IStepInstance? next = null;
        var dispatcher = Substitute.For<IStepDispatcher>();
        await dispatcher.ScheduleStepAsync(Arg.Any<IExecutionContext>(), _flow, Arg.Do<IStepInstance>(step => next = step), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        var signal = new StepInstance("work", WaitForSignalHandler.StepTypeName) { RunId = _runId, Inputs = new Dictionary<string, object?> { [FlowOrchestratorEngine.RecheckInput] = true } };

        // Act
        await CreateEngine(NewKeeper(), dispatcher: dispatcher).RunStepAsync(new CoreExecutionContext { RunId = _runId }, _flow, signal);

        // Assert
        Assert.Equal(isMarked, next!.Inputs.ContainsKey(FlowOrchestratorEngine.RetryInput));
    }

    /// <summary>Without the sweep, only startup recovery can send the step again, and it takes a step in the ledger for one that is on its way.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StepThatNeverStarted_IsLeftToTheSweep_OrToStartupRecoveryWhenThereIsNone(bool hasSweep)
    {
        // Arrange — the start fails twice; the second attempt has fence 2, and there is still no status row
        await _store.TryRecordDispatchAsync(_runId, "work", Guid.NewGuid(), CancellationToken.None);
        var runStore = new FaultInjectingRunStore(_store);
        var engine = CreateEngine(NewKeeper(), runStore: runStore, hasSweep: hasSweep);

        // Act
        for (var attempt = 0; attempt < 2; attempt++)
        {
            runStore.FailNextStepStart("work", new TimeoutException("start"));
            Assert.IsType<TimeoutException>(await Record.ExceptionAsync(() => RunAsync(engine)));
        }

        // Assert
        Assert.Equal(hasSweep, await _store.IsStepDispatchedAsync(_runId, "work"));
        Assert.False(await _store.IsStepClaimedAsync(_runId, "work"));
    }

    [Fact]
    public async Task LeasesTurnedOff_ClaimNeverExpires_RedeliveryExitsAsBefore()
    {
        // Arrange — the 1.x behaviour the lease replaces (and the opt-out it keeps): no keeper, a plain claim.
        var replicaA = CreateEngine(keeper: null);
        var replicaB = CreateEngine(keeper: null);
        _ = RunAsync(replicaA);
        await _executor.FirstEntered.WaitAsync(TimeSpan.FromSeconds(30));

        // Act
        _clock.Advance(TimeSpan.FromHours(1));
        await RunAsync(replicaB);

        // Assert — the redelivery lost the claim: the stuck run of the stress harness.
        Assert.Equal(1, _executor.Calls);
        Assert.Equal(nameof(StepStatus.Running), await StepStatusAsync());
        Assert.Equal("Running", await _store.GetRunStatusAsync(_runId));
    }

    [Fact]
    public async Task LeaseStillLive_RedeliveryExitsWithoutRunningTheHandler()
    {
        // Arrange
        var replicaA = CreateEngine(NewKeeper());
        var replicaB = CreateEngine(NewKeeper());
        _ = RunAsync(replicaA);
        await _executor.FirstEntered.WaitAsync(TimeSpan.FromSeconds(30));

        // Act — a redelivery while A's lease is live (e.g. a Hangfire invisibility timeout shorter than the lease).
        _clock.Advance(LeaseDuration - TimeSpan.FromSeconds(1));
        await RunAsync(replicaB);

        // Assert
        Assert.Equal(1, _executor.Calls);
        Assert.Equal(nameof(StepStatus.Running), await StepStatusAsync());
    }

    [Fact]
    public async Task RenewedLease_IsNotTakenOverWhileItsHandlerRuns()
    {
        // Arrange — A's handler is slow but alive: its keeper renews at 40 s.
        var keeperA = NewKeeper();
        var replicaA = CreateEngine(keeperA);
        var replicaB = CreateEngine(NewKeeper());
        _ = RunAsync(replicaA);
        await _executor.FirstEntered.WaitAsync(TimeSpan.FromSeconds(30));
        _clock.Advance(TimeSpan.FromSeconds(40));
        var renewed = await keeperA.RenewAsync(_store);

        // Act — 70 s after the claim: past the original expiry, inside the renewed one.
        _clock.Advance(TimeSpan.FromSeconds(30));
        await RunAsync(replicaB);

        // Assert
        Assert.Equal(1, renewed);
        Assert.Equal(1, _executor.Calls);
    }

    [Fact]
    public async Task StalledWorkerReturnsAfterTheTakeover_ItsOutcomeIsRejected()
    {
        // Arrange — A stalls past its lease, B takes the step over and succeeds.
        var replicaA = CreateEngine(NewKeeper());
        var replicaB = CreateEngine(NewKeeper());
        var stalled = RunAsync(replicaA);
        await _executor.FirstEntered.WaitAsync(TimeSpan.FromSeconds(30));
        _clock.Advance(LeaseDuration + TimeSpan.FromSeconds(1));
        await RunAsync(replicaB);

        // Act — A's handler finally returns, with a different outcome.
        _executor.ReleaseFirst(new StepResult { Key = "work", Status = StepStatus.Failed, FailedReason = "stale attempt" });
        await stalled.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert — the fence rejected A's completion: B's outcome stands.
        Assert.Equal(nameof(StepStatus.Succeeded), await StepStatusAsync());
        Assert.Equal("Succeeded", await _store.GetRunStatusAsync(_runId));
    }

    [Fact]
    public async Task RenewalFindsTheLeaseTakenOver_TheReturningAttemptWritesNoOutput()
    {
        // Arrange — B took the step over; A's keeper learns it on its next renewal.
        var keeperA = NewKeeper();
        var replicaA = CreateEngine(keeperA);
        var replicaB = CreateEngine(NewKeeper());
        var stalled = RunAsync(replicaA);
        await _executor.FirstEntered.WaitAsync(TimeSpan.FromSeconds(30));
        _clock.Advance(LeaseDuration + TimeSpan.FromSeconds(1));
        await RunAsync(replicaB);
        var outputByB = await _outputs.GetStepOutputAsync(_runId, "work");
        var renewedA = await keeperA.RenewAsync(_store);

        // Act
        _executor.ReleaseFirst(new StepResult { Key = "work", Status = StepStatus.Succeeded, Result = new { by = "stale" } });
        await stalled.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert — A discarded its result before writing it.
        Assert.Equal(0, renewedA);
        Assert.Equal(outputByB?.ToString(), (await _outputs.GetStepOutputAsync(_runId, "work"))?.ToString());
    }

    [Fact]
    public async Task CompletedStep_IsNeverTakenOverAfterItsLeaseWouldHaveExpired()
    {
        // Arrange — A completes normally.
        var replicaA = CreateEngine(NewKeeper());
        var replicaB = CreateEngine(NewKeeper());
        var attempt = RunAsync(replicaA);
        await _executor.FirstEntered.WaitAsync(TimeSpan.FromSeconds(30));
        _executor.ReleaseFirst(new StepResult { Key = "work", Status = StepStatus.Succeeded });
        await attempt.WaitAsync(TimeSpan.FromSeconds(30));

        // Act — a late duplicate delivery long after.
        _clock.Advance(TimeSpan.FromHours(1));
        await RunAsync(replicaB);

        // Assert — execute once.
        Assert.Equal(1, _executor.Calls);
    }

    [Fact]
    public async Task Sweep_RedeliversAnExpiredLeaseOncePerBackoff()
    {
        // Arrange — A died mid-handler.
        var replicaA = CreateEngine(NewKeeper());
        _ = RunAsync(replicaA);
        await _executor.FirstEntered.WaitAsync(TimeSpan.FromSeconds(30));
        var dispatcher = Substitute.For<IStepDispatcher>();
        var sweep = new ExpiredStepLeaseRecoverer(_store, new FlowRegistry([_flow]), dispatcher, _outputs, Substitute.For<ILogger>());
        var beforeExpiry = await sweep.RecoverAsync(LeaseDuration, CancellationToken.None);

        // Act
        _clock.Advance(LeaseDuration + TimeSpan.FromSeconds(1));
        var first = await sweep.RecoverAsync(LeaseDuration, CancellationToken.None);
        var withinBackoff = await sweep.RecoverAsync(LeaseDuration, CancellationToken.None);
        _clock.Advance(LeaseDuration + TimeSpan.FromSeconds(1));
        var afterBackoff = await sweep.RecoverAsync(LeaseDuration, CancellationToken.None);

        // Assert
        Assert.Equal(0, beforeExpiry);
        Assert.Equal(1, first);
        Assert.Equal(0, withinBackoff);
        Assert.Equal(1, afterBackoff);
        await dispatcher.Received(2).EnqueueStepAsync(
            Arg.Any<IExecutionContext>(), _flow, Arg.Is<IStepInstance>(s => s.Key == "work"), CancellationToken.None);
    }

    [Fact]
    public async Task Sweep_IgnoresTerminalStepsAndFinishedRuns()
    {
        // Arrange — the step completed under its lease; the lease would long have expired.
        var replicaA = CreateEngine(NewKeeper());
        var attempt = RunAsync(replicaA);
        await _executor.FirstEntered.WaitAsync(TimeSpan.FromSeconds(30));
        _executor.ReleaseFirst(new StepResult { Key = "work", Status = StepStatus.Succeeded });
        await attempt.WaitAsync(TimeSpan.FromSeconds(30));
        var dispatcher = Substitute.For<IStepDispatcher>();
        var sweep = new ExpiredStepLeaseRecoverer(_store, new FlowRegistry([_flow]), dispatcher, _outputs, Substitute.For<ILogger>());

        // Act
        _clock.Advance(TimeSpan.FromHours(1));
        var redelivered = await sweep.RecoverAsync(LeaseDuration, CancellationToken.None);

        // Assert
        Assert.Equal(0, redelivered);
    }
}
