using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// Covers how <see cref="FlowSignalDispatcher"/> chooses between an immediate enqueue and a short
/// delayed nudge when waking a parked <c>WaitForSignal</c> step (issue #188).
/// </summary>
/// <remarks>
/// The distinction is not cosmetic: on the Hangfire runtime <c>ScheduleStepAsync</c> routes through
/// <c>BackgroundJob.Schedule</c> and lands in the Scheduled set, where the job waits for the next
/// <c>DelayedJobScheduler</c> tick — 15 seconds by default. Enqueuing immediately bypasses that poll
/// entirely, so these tests lock in which path is taken under each claim state.
/// </remarks>
public sealed class FlowSignalResumeDispatchTests
{
    private const string StepKey = "wait_robot_polish";
    private const string SignalName = "robot_done";

    private readonly Guid _runId = Guid.NewGuid();
    private readonly Guid _flowId = Guid.NewGuid();
    private readonly IStepDispatcher _stepDispatcher = Substitute.For<IStepDispatcher>();
    private readonly IFlowSignalStore _signalStore = EngineTestStores.SignalStoreThatOnlyDelivers();
    private readonly IFlowRunStore _runStore = Substitute.For<IFlowRunStore>();
    private readonly FlowRegistry _flowRepository;
    private readonly IOutputsRepository _outputsRepository = Substitute.For<IOutputsRepository>();

    /// <summary>Wires the happy-path substitutes shared by every case: a delivered signal on a resolvable run and flow.</summary>
    public FlowSignalResumeDispatchTests()
    {
        _signalStore.DeliverSignalAsync(_runId, SignalName, "{}", Arg.Any<CancellationToken>())
            .Returns(new ValueTask<SignalDeliveryResult>(
                new SignalDeliveryResult(SignalDeliveryStatus.Delivered, StepKey, DateTimeOffset.UtcNow)));

        _runStore.GetRunAsync(_runId).Returns(Task.FromResult<FlowRunRecord?>(new FlowRunRecord
        {
            Id = _runId,
            FlowId = _flowId,
            FlowName = "Polish Process",
            Status = "Running",
            TriggerKey = "manual",
            StartedAt = DateTimeOffset.UtcNow,
        }));

        var flow = Substitute.For<IFlowDefinition>();
        flow.Id.Returns(_flowId);
        flow.Manifest.Returns(new FlowManifest
        {
            Steps = new StepCollection
            {
                [StepKey] = new StepMetadata { Type = "WaitForSignal" }
            }
        });

        _flowRepository = new FlowRegistry(new[] { flow });
    }

    [Fact]
    public async Task Resume_enqueues_immediately_when_the_step_claim_is_already_released()
    {
        // Arrange — the normal case: the step has been parked long enough that the invocation
        // which parked it has completed and released its execution claim.
        var runtimeStore = Substitute.For<IFlowRunRuntimeStore>();
        runtimeStore.IsStepClaimedAsync(_runId, StepKey).Returns(Task.FromResult(false));
        var dispatcher = CreateDispatcher(runtimeStore);

        // Act
        await dispatcher.DispatchAsync(_runId, SignalName, "{}");

        // Assert
        await _stepDispatcher.Received(1).EnqueueStepAsync(
            Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), Arg.Any<CancellationToken>());
        await _stepDispatcher.DidNotReceive().ScheduleStepAsync(
            Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Signal_for_a_step_this_manifest_does_not_have_still_wakes_it_with_its_recorded_type_and_inputs()
    {
        // Arrange — the step was removed by a deploy, or belongs to a version this replica has not loaded yet.
        const string unknownStep = "each.0.wait_operator";
        _signalStore.DeliverSignalAsync(_runId, SignalName, "{}", Arg.Any<CancellationToken>())
            .Returns(new ValueTask<SignalDeliveryResult>(
                new SignalDeliveryResult(SignalDeliveryStatus.Delivered, unknownStep, DateTimeOffset.UtcNow)));
        _runStore.GetStepAsync(_runId, unknownStep).Returns(Task.FromResult<FlowStepRecord?>(new FlowStepRecord
        {
            RunId = _runId,
            StepKey = unknownStep,
            StepType = "WaitForSignal",
            Status = "Pending",
            InputJson = """{"signalName":"robot_done","timeoutSeconds":3600}"""
        }));
        var dispatcher = CreateDispatcher(Substitute.For<IFlowRunRuntimeStore>());

        // Act
        await dispatcher.DispatchAsync(_runId, SignalName, "{}");

        // Assert
        await _stepDispatcher.Received(1).EnqueueStepAsync(
            Arg.Any<IExecutionContext>(),
            Arg.Any<IFlowDefinition>(),
            Arg.Is<IStepInstance>(s => s.Key == unknownStep
                && s.Type == "WaitForSignal"
                && Equals(s.Inputs["signalName"], "robot_done")
                && Equals(s.Inputs["timeoutSeconds"], 3600L)),
            CancellationToken.None);
    }

    [Fact]
    public async Task Resume_is_delayed_when_the_parking_invocation_still_holds_the_claim()
    {
        // Arrange — the narrow race: the waiter row is committed (so delivery succeeds) but the
        // invocation that parked the step has not yet reached ReleaseStepClaimAsync. Enqueuing now
        // would lose TryClaimStepAsync and be dropped silently.
        var runtimeStore = Substitute.For<IFlowRunRuntimeStore>();
        runtimeStore.IsStepClaimedAsync(_runId, StepKey).Returns(Task.FromResult(true));
        var dispatcher = CreateDispatcher(runtimeStore);

        // Act
        await dispatcher.DispatchAsync(_runId, SignalName, "{}");

        // Assert
        await _stepDispatcher.Received(1).ScheduleStepAsync(
            Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(),
            TimeSpan.FromMilliseconds(500), Arg.Any<CancellationToken>());
        await _stepDispatcher.DidNotReceive().EnqueueStepAsync(
            Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Resume_enqueues_immediately_when_another_step_holds_a_claim_but_this_one_does_not()
    {
        // Arrange — a sibling branch is executing concurrently. Only OUR step key gates the choice,
        // so an unrelated claim must not force the slow path.
        var runtimeStore = Substitute.For<IFlowRunRuntimeStore>();
        runtimeStore.IsStepClaimedAsync(_runId, StepKey).Returns(Task.FromResult(false));
        runtimeStore.IsStepClaimedAsync(_runId, "some_other_step").Returns(Task.FromResult(true));
        var dispatcher = CreateDispatcher(runtimeStore);

        // Act
        await dispatcher.DispatchAsync(_runId, SignalName, "{}");

        // Assert
        await _stepDispatcher.Received(1).EnqueueStepAsync(
            Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), Arg.Any<CancellationToken>());
        await _stepDispatcher.DidNotReceive().ScheduleStepAsync(
            Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Constructor_without_a_runtime_store_fails_fast_naming_the_dispatcher_and_the_store()
    {
        // Arrange — v2.0 removed the no-runtime-store fallback that enqueued every resume
        // immediately; without a store the dispatcher cannot tell whether the parking invocation
        // still holds the claim, so construction must fail instead of guessing.
        var noStores = Array.Empty<IFlowRunRuntimeStore>();

        // Act
        var ex = Assert.Throws<InvalidOperationException>(() => new FlowSignalDispatcher(
            _signalStore,
            _runStore,
            _flowRepository,
            _stepDispatcher,
            _outputsRepository,
            noStores));

        // Assert
        Assert.Contains(nameof(FlowSignalDispatcher), ex.Message);
        Assert.Contains(nameof(IFlowRunRuntimeStore), ex.Message);
    }

    [Fact]
    public async Task Resume_is_dispatched_with_an_uncancellable_token_even_when_the_caller_has_gone_away()
    {
        // Arrange — the dashboard endpoint passes http.RequestAborted, which trips as soon as the
        // caller disconnects. The signal is already durably delivered by then, so the nudge must not
        // inherit that token: InMemoryStepDispatcher.EnqueueStepAsync honours it and would fail the
        // channel write, stranding the step until its safety net (24h without timeoutSeconds).
        var runtimeStore = Substitute.For<IFlowRunRuntimeStore>();
        runtimeStore.IsStepClaimedAsync(_runId, StepKey).Returns(Task.FromResult(false));
        var dispatcher = CreateDispatcher(runtimeStore);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        CancellationToken received = default;
        _stepDispatcher.EnqueueStepAsync(
                Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), Arg.Do<CancellationToken>(t => received = t))
            .Returns(new ValueTask<string?>((string?)null));

        // Act
        var result = await dispatcher.DispatchAsync(_runId, SignalName, "{}", cts.Token);

        // Assert
        Assert.Equal(SignalDeliveryStatus.Delivered, result.Status);
        Assert.False(received.IsCancellationRequested);
        Assert.Equal(CancellationToken.None, received);
    }

    [Fact]
    public async Task Delayed_resume_is_also_dispatched_with_an_uncancellable_token()
    {
        // Arrange — same reasoning on the delayed branch. InMemoryStepDispatcher already drops the
        // token inside ScheduleStepAsync, but Hangfire and Service Bus do not, so the guarantee has
        // to hold at this call site rather than relying on each adapter.
        var runtimeStore = Substitute.For<IFlowRunRuntimeStore>();
        runtimeStore.IsStepClaimedAsync(_runId, StepKey).Returns(Task.FromResult(true));
        var dispatcher = CreateDispatcher(runtimeStore);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        CancellationToken received = default;
        _stepDispatcher.ScheduleStepAsync(
                Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(),
                Arg.Any<TimeSpan>(), Arg.Do<CancellationToken>(t => received = t))
            .Returns(new ValueTask<string?>((string?)null));

        // Act
        await dispatcher.DispatchAsync(_runId, SignalName, "{}", cts.Token);

        // Assert
        Assert.Equal(CancellationToken.None, received);
    }

    [Fact]
    public async Task Resume_falls_back_to_the_delayed_path_when_claim_state_cannot_be_read()
    {
        // Arrange — a transient storage fault must not be resolved by guessing "not claimed",
        // because guessing wrong strands the step until its safety-net invocation.
        var runtimeStore = Substitute.For<IFlowRunRuntimeStore>();
        runtimeStore.IsStepClaimedAsync(_runId, StepKey).ThrowsAsync(new InvalidOperationException("storage down"));
        var dispatcher = CreateDispatcher(runtimeStore);

        // Act
        await dispatcher.DispatchAsync(_runId, SignalName, "{}");

        // Assert
        await _stepDispatcher.Received(1).ScheduleStepAsync(
            Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(),
            TimeSpan.FromMilliseconds(500), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delivery_is_reported_as_succeeded_even_when_the_immediate_dispatch_throws()
    {
        // Arrange — the signal is already durably persisted before the nudge, so a dispatcher
        // failure may cost latency but must never surface as a failed delivery to the caller.
        var runtimeStore = Substitute.For<IFlowRunRuntimeStore>();
        runtimeStore.IsStepClaimedAsync(_runId, StepKey).Returns(Task.FromResult(false));
        _stepDispatcher.EnqueueStepAsync(
                Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("queue unavailable"));
        var dispatcher = CreateDispatcher(runtimeStore);

        // Act
        var result = await dispatcher.DispatchAsync(_runId, SignalName, "{}");

        // Assert
        Assert.Equal(SignalDeliveryStatus.Delivered, result.Status);
        Assert.Equal(StepKey, result.StepKey);
    }

    [Fact]
    public async Task Immediate_resume_does_not_post_date_the_step_scheduled_time()
    {
        // Arrange — ScheduledTime feeds dashboard/observability. On the immediate path it must not
        // advertise a future time the step is not actually waiting for.
        var runtimeStore = Substitute.For<IFlowRunRuntimeStore>();
        runtimeStore.IsStepClaimedAsync(_runId, StepKey).Returns(Task.FromResult(false));
        var dispatcher = CreateDispatcher(runtimeStore);
        IStepInstance? dispatched = null;
        _stepDispatcher.EnqueueStepAsync(
                Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Do<IStepInstance>(s => dispatched = s), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<string?>((string?)null));
        var before = DateTimeOffset.UtcNow;

        // Act
        await dispatcher.DispatchAsync(_runId, SignalName, "{}");

        // Assert
        Assert.NotNull(dispatched);
        // Upper bound with NO slack: the immediate path must stamp UtcNow, not UtcNow + ResumeDelay.
        // A generous window here would pass for the post-dated value this test exists to reject.
        Assert.InRange(dispatched!.ScheduledTime, before, DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Resume_still_dispatches_when_the_request_aborts_after_delivery_with_telemetry_on()
    {
        // Arrange — the signal is durably delivered, then the caller disconnects (RequestAborted
        // fires). A SQL/PostgreSQL store honours the token on the telemetry GetWaiterAsync read; if
        // that read used the request token it would throw before the resume dispatch and strand the
        // parked step until its timeout (v1.26.1 / #188 class).
        var runtimeStore = Substitute.For<IFlowRunRuntimeStore>();
        runtimeStore.IsStepClaimedAsync(_runId, StepKey).Returns(Task.FromResult(false));
        _signalStore.GetWaiterAsync(_runId, StepKey, Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<CancellationToken>().IsCancellationRequested
                ? ValueTask.FromException<FlowSignalWaiter?>(new OperationCanceledException(call.Arg<CancellationToken>()))
                : new ValueTask<FlowSignalWaiter?>(new FlowSignalWaiter
                {
                    RunId = _runId,
                    StepKey = StepKey,
                    SignalName = SignalName,
                    CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                }));
        using var telemetry = new FlowOrchestratorTelemetry();
        var dispatcher = new FlowSignalDispatcher(
            _signalStore, _runStore, _flowRepository, _stepDispatcher, _outputsRepository,
            runtimeStores: new[] { runtimeStore }, telemetry: telemetry, logger: null);
        using var aborted = new CancellationTokenSource();
        await aborted.CancelAsync();

        // Act
        var ex = await Record.ExceptionAsync(() => dispatcher.DispatchAsync(_runId, SignalName, "{}", aborted.Token).AsTask());

        // Assert
        Assert.Null(ex);
        await _stepDispatcher.Received(1).EnqueueStepAsync(
            Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), CancellationToken.None);
    }

    [Fact]
    public async Task Resume_still_dispatches_when_the_request_aborts_while_the_delivery_write_is_in_flight()
    {
        // Arrange — models SqlClient: the delivery UPDATE commits, but a cancel that lands while the
        // statement is in flight still surfaces as an exception. If the store received the request token,
        // the waiter would be delivered while DispatchAsync threw before the resume nudge, stranding the
        // parked step (every retry of the signal is then answered "already delivered").
        var runtimeStore = Substitute.For<IFlowRunRuntimeStore>();
        runtimeStore.IsStepClaimedAsync(_runId, StepKey).Returns(Task.FromResult(false));
        using var aborted = new CancellationTokenSource();
        _signalStore.DeliverSignalAsync(_runId, SignalName, "{}", Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                aborted.Cancel(); // the client disconnects while the write is in flight; the row is committed
                var token = call.Arg<CancellationToken>();
                return token.IsCancellationRequested
                    ? ValueTask.FromException<SignalDeliveryResult>(new OperationCanceledException(token))
                    : new ValueTask<SignalDeliveryResult>(
                        new SignalDeliveryResult(SignalDeliveryStatus.Delivered, StepKey, DateTimeOffset.UtcNow));
            });
        var dispatcher = CreateDispatcher(runtimeStore);

        // Act
        var ex = await Record.ExceptionAsync(() => dispatcher.DispatchAsync(_runId, SignalName, "{}", aborted.Token).AsTask());

        // Assert
        Assert.Null(ex);
        await _stepDispatcher.Received(1).EnqueueStepAsync(
            Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), CancellationToken.None);
    }

    [Fact]
    public async Task Expired_delivery_is_returned_as_is_and_sends_no_resume_nudge()
    {
        // Arrange — the store refused the signal because the waiter's deadline passed; nothing was written,
        // so there is nothing to resume and a nudge would only re-run a step that is timing out.
        _signalStore.DeliverSignalAsync(_runId, SignalName, "{}", Arg.Any<CancellationToken>())
            .Returns(new ValueTask<SignalDeliveryResult>(
                new SignalDeliveryResult(SignalDeliveryStatus.Expired, StepKey, null)));
        var runtimeStore = Substitute.For<IFlowRunRuntimeStore>();
        var dispatcher = CreateDispatcher(runtimeStore);

        // Act
        var result = await dispatcher.DispatchAsync(_runId, SignalName, "{}");

        // Assert
        Assert.Equal(SignalDeliveryStatus.Expired, result.Status);
        Assert.Equal(StepKey, result.StepKey);
        await _stepDispatcher.DidNotReceive().EnqueueStepAsync(
            Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), Arg.Any<CancellationToken>());
        await _stepDispatcher.DidNotReceive().ScheduleStepAsync(
            Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await runtimeStore.DidNotReceive().IsStepClaimedAsync(Arg.Any<Guid>(), Arg.Any<string>());
    }

    // ── What happens when something fails after the delivery ─────────────────────

    [Fact]
    public async Task The_dispatch_is_recorded_before_the_step_is_sent_and_noted_afterwards()
    {
        // Arrange — a store that only delivers: the record has to be there before anything else can fail.
        var calls = RecordCalls();
        var dispatcher = CreateDispatcher(UnclaimedStep());

        // Act
        await dispatcher.DispatchAsync(_runId, SignalName, "{}");

        // Assert — both with the token of this delivery
        Assert.Equal(["renew", "run", "enqueue", "annotate:job-7"], calls.Select(call => call.Name));
        Assert.NotEqual(Guid.Empty, calls[0].Token);
        Assert.Equal(calls[0].Token, calls[^1].Token);
    }

    [Fact]
    public async Task A_dispatch_that_the_store_has_recorded_with_the_delivery_is_only_noted()
    {
        // Arrange
        var calls = RecordCalls();
        var delivered = Guid.Empty;
        _signalStore.DeliverSignalAsync(_runId, SignalName, "{}", Arg.Do<Guid>(token => delivered = token), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<SignalDeliveryResult>(
                new SignalDeliveryResult(SignalDeliveryStatus.Delivered, StepKey, DateTimeOffset.UtcNow) { IsDispatchRecorded = true }));
        var dispatcher = CreateDispatcher(UnclaimedStep());

        // Act
        await dispatcher.DispatchAsync(_runId, SignalName, "{}");

        // Assert
        Assert.Equal(["run", "enqueue", "annotate:job-7"], calls.Select(call => call.Name));
        Assert.NotEqual(Guid.Empty, delivered);
        Assert.Equal(delivered, calls[^1].Token);
    }

    [Theory]
    [InlineData("run")]
    [InlineData("data")]
    [InlineData("headers")]
    [InlineData("enqueue")]
    [InlineData("enqueue: cancelled")]
    public async Task Whatever_fails_after_the_delivery_the_signal_counts_as_delivered_and_the_step_as_not_sent(string failure)
    {
        // Arrange — the sweep of unsent dispatches sends the step. Were the caller told of the failure, it would send the signal again.
        var calls = RecordCalls();
        var exception = failure.EndsWith("cancelled", StringComparison.Ordinal) ? new TaskCanceledException("timeout of the client") : (Exception)new TimeoutException("storage down");
        switch (failure)
        {
            case "run":
                _runStore.GetRunAsync(_runId).ThrowsAsync(exception);
                break;
            case "data":
                _outputsRepository.GetTriggerDataAsync(_runId).Returns(_ => ValueTask.FromException<object?>(exception));
                break;
            case "headers":
                _outputsRepository.GetTriggerHeadersAsync(_runId).Returns(_ => ValueTask.FromException<IReadOnlyDictionary<string, string>?>(exception));
                break;
            default:
                _stepDispatcher.EnqueueStepAsync(Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), Arg.Any<CancellationToken>())
                    .Returns(_ => ValueTask.FromException<string?>(exception));
                break;
        }

        var dispatcher = CreateDispatcher(UnclaimedStep());
        calls.Clear();

        // Act
        var result = await dispatcher.DispatchAsync(_runId, SignalName, "{}");

        // Assert
        Assert.Equal((SignalDeliveryStatus.Delivered, StepKey), (result.Status, result.StepKey));
        Assert.Equal("renew", calls[0].Name);
        Assert.DoesNotContain(calls, call => call.Name.StartsWith("annotate", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_step_that_was_sent_counts_as_woken_even_when_that_cannot_be_noted_or_measured()
    {
        // Arrange
        _ = RecordCalls();
        _runStore.AnnotateDispatchAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException());
        _signalStore.GetWaiterAsync(_runId, StepKey, Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromException<FlowSignalWaiter?>(new TimeoutException()));
        using var telemetry = new FlowOrchestratorTelemetry();
        var dispatcher = new FlowSignalDispatcher(
            _signalStore, _runStore, _flowRepository, _stepDispatcher, _outputsRepository, runtimeStores: [UnclaimedStep()], telemetry: telemetry, logger: null);

        // Act
        var result = await dispatcher.DispatchAsync(_runId, SignalName, "{}");

        // Assert
        Assert.Equal(SignalDeliveryStatus.Delivered, result.Status);
        await _stepDispatcher.Received(1).EnqueueStepAsync(Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_dispatch_that_cannot_be_recorded_still_wakes_the_step_and_only_the_loss_of_both_reaches_the_caller(bool failsToWake)
    {
        // Arrange
        _ = RecordCalls();
        _runStore.RenewDispatchAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException("not recorded"));
        if (failsToWake)
        {
            _runStore.GetRunAsync(_runId).ThrowsAsync(new TimeoutException("not woken"));
        }

        var dispatcher = CreateDispatcher(UnclaimedStep());

        // Act
        var failure = await Record.ExceptionAsync(() => dispatcher.DispatchAsync(_runId, SignalName, "{}").AsTask());

        // Assert
        Assert.Equal(failsToWake ? "not woken" : null, failure?.Message);
        await _stepDispatcher.Received(failsToWake ? 0 : 1).EnqueueStepAsync(
            Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_delayed_resume_is_not_noted_as_sent()
    {
        // Arrange — the invocation that parks the step may keep it for longer than the delay, and the message is lost then.
        var calls = RecordCalls();
        var claimed = Substitute.For<IFlowRunRuntimeStore>();
        claimed.IsStepClaimedAsync(_runId, StepKey).Returns(Task.FromResult(true));
        var dispatcher = CreateDispatcher(claimed);

        // Act
        await dispatcher.DispatchAsync(_runId, SignalName, "{}");

        // Assert
        await _stepDispatcher.Received(1).ScheduleStepAsync(
            Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        Assert.Equal(["renew", "run"], calls.Select(call => call.Name));
    }

    [Fact]
    public async Task A_host_that_does_not_know_the_flow_leaves_the_step_to_the_sweep_of_one_that_does()
    {
        // Arrange — for example a host that only serves the dashboard
        var calls = RecordCalls();
        var dispatcher = new FlowSignalDispatcher(
            _signalStore, _runStore, new FlowRegistry([]), _stepDispatcher, _outputsRepository, runtimeStores: [UnclaimedStep()], telemetry: null, logger: null);

        // Act
        var result = await dispatcher.DispatchAsync(_runId, SignalName, "{}");

        // Assert
        Assert.Equal(SignalDeliveryStatus.Delivered, result.Status);
        Assert.Equal(["renew", "run"], calls.Select(call => call.Name));
        Assert.Empty(_stepDispatcher.ReceivedCalls());
    }

    /// <summary>The calls that matter for the step's dispatch record, in their order, with the token they were given.</summary>
    private List<(string Name, Guid Token)> RecordCalls()
    {
        var calls = new List<(string, Guid)>();
        var run = _runStore.GetRunAsync(_runId).Result;
        _runStore.GetRunAsync(_runId).Returns(_ =>
        {
            calls.Add(("run", Guid.Empty));
            return Task.FromResult(run);
        });
        _runStore.RenewDispatchAsync(_runId, StepKey, Arg.Any<Guid>(), CancellationToken.None).Returns(call =>
        {
            calls.Add(("renew", call.ArgAt<Guid>(2)));
            return Task.FromResult(true);
        });
        _runStore.AnnotateDispatchAsync(_runId, StepKey, Arg.Any<Guid>(), Arg.Any<string>(), CancellationToken.None).Returns(call =>
        {
            calls.Add(($"annotate:{call.ArgAt<string>(3)}", call.ArgAt<Guid>(2)));
            return Task.CompletedTask;
        });
        _stepDispatcher.EnqueueStepAsync(Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            calls.Add(("enqueue", Guid.Empty));
            return new ValueTask<string?>("job-7");
        });
        return calls;
    }

    private IFlowRunRuntimeStore UnclaimedStep()
    {
        var store = Substitute.For<IFlowRunRuntimeStore>();
        store.IsStepClaimedAsync(_runId, StepKey).Returns(Task.FromResult(false));
        return store;
    }

    /// <summary>Builds the subject under test with the shared substitutes and the supplied runtime store.</summary>
    private FlowSignalDispatcher CreateDispatcher(IFlowRunRuntimeStore runtimeStore) => new(
        _signalStore,
        _runStore,
        _flowRepository,
        _stepDispatcher,
        _outputsRepository,
        runtimeStores: new[] { runtimeStore },
        telemetry: null,
        logger: null);
}
