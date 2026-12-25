using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using CoreExecutionContext = FlowOrchestrator.Core.Execution.ExecutionContext;
using FlowOrchestrator.Core.Notifications;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// Pins the engine's <see cref="StepStatus.Pending"/> path against the two claim races of issue #190:
/// the order of the ledger / claim / dispatch hand-off, the post-release signal-waiter re-check, and
/// the status recorded on the attempt row (which the derived run timeline reads) for non-terminal results.
/// </summary>
/// <remarks>
/// Every storage and dispatcher call the Pending path makes is appended to one shared log, so the
/// ordering tests assert on the sequence rather than on individual <c>Received()</c> counts. The
/// sequence is the contract: a signal delivery observes the world between any two of these calls.
/// </remarks>
public sealed class PendingPathClaimOrderingTests
{
    private const string StepKey = "wait_approval";

    private readonly IStepDispatcher _dispatcher = Substitute.For<IStepDispatcher>();
    private readonly IStepExecutor _stepExecutor = Substitute.For<IStepExecutor>();
    private readonly IFlowRunStore _runStore = Substitute.For<IFlowRunStore>();
    private readonly IFlowRunRuntimeStore _runtimeStore = Substitute.For<IFlowRunRuntimeStore>();
    private readonly IFlowSignalStore _signalStore = Substitute.For<IFlowSignalStore>();
    private readonly IOutputsRepository _outputsRepo = Substitute.For<IOutputsRepository>();
    private readonly ILogger<FlowOrchestratorEngine> _logger = Substitute.For<ILogger<FlowOrchestratorEngine>>();
    private readonly List<string> _calls = [];
    private readonly Guid _runId = Guid.NewGuid();
    private IStepInstance? _parkedInstance;

    /// <summary>Wires every substitute the Pending path touches to record into <see cref="_calls"/>.</summary>
    public PendingPathClaimOrderingTests()
    {
        _logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        _runtimeStore.TryClaimStepAsync(Arg.Any<Guid>(), Arg.Any<string>())
            .Returns(Task.FromResult(true));
        _runtimeStore.ReleaseStepClaimAsync(Arg.Any<Guid>(), Arg.Any<string>())
            .Returns(_ =>
            {
                _calls.Add("release-claim");
                return Task.CompletedTask;
            });

        _runStore.ReleaseDispatchAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _calls.Add("release-dispatch");
                return Task.CompletedTask;
            });
        // Of this very dispatch, when the queue refuses it.
        _runStore.ReleaseDispatchAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => _runStore.ReleaseDispatchAsync(call.ArgAt<Guid>(0), call.ArgAt<string>(1), CancellationToken.None));
        _runStore.RenewDispatchAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _calls.Add("renew-dispatch");
                return Task.FromResult(true);
            });
        _runStore.TryRecordDispatchAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _calls.Add("record-dispatch");
                return Task.FromResult(true);
            });
        // A row that is only put back carries no token.
        _runStore.TryRecordDispatchAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => _runStore.TryRecordDispatchAsync(call.ArgAt<Guid>(0), call.ArgAt<string>(1), Guid.Empty, CancellationToken.None));

        _dispatcher.ScheduleStepAsync(
                Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(),
                Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _calls.Add("schedule");
                return new ValueTask<string?>("job-1");
            });
        _dispatcher.EnqueueStepAsync(
                Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _calls.Add("enqueue");
                return new ValueTask<string?>("job-2");
            });

        _signalStore.GetWaiterAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _calls.Add("read-waiter");
                return new ValueTask<FlowSignalWaiter?>((FlowSignalWaiter?)null);
            });

        _runStore.RecordStepCompleteAsync(
                Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(call =>
            {
                _calls.Add("complete:" + call.ArgAt<string>(2));
                return Task.CompletedTask;
            });

        _stepExecutor.ExecuteAsync(Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>())
            .Returns(new ValueTask<IStepResult>(new StepResult
            {
                Key = StepKey,
                Status = StepStatus.Pending,
                DelayNextStep = TimeSpan.FromHours(24)
            }));
    }

    // ── Race 2: ledger / claim / dispatch hand-off ──────────────────────────────

    [Fact]
    public async Task Pending_reserves_the_dispatch_ledger_before_releasing_the_claim_and_dispatches_after()
    {
        // Arrange
        var engine = CreateEngine();

        // Act
        await RunStepAsync(engine);

        // Assert — the step is never both unclaimed and unreserved, and the runtime only sees the next
        // attempt once the claim is gone (a fast dispatcher firing before the release would lose it).
        var pendingTail = _calls.SkipWhile(c => c != "renew-dispatch").ToList();
        Assert.Equal(["renew-dispatch", "release-claim", "schedule"], pendingTail);
        Assert.DoesNotContain("release-dispatch", _calls);
    }

    [Fact]
    public async Task Pending_records_the_attempt_outcome_while_the_claim_is_still_held()
    {
        // Arrange
        var engine = CreateEngine();

        // Act
        await RunStepAsync(engine);

        // Assert — the attempt row's Pending completion (the derived timeline's step.pending) is
        // written before the claim clears, so a resume that claims and completes the step the
        // instant the claim is released always lands after it in the timeline.
        var pendingIndex = _calls.IndexOf("complete:Pending");
        var releaseIndex = _calls.IndexOf("release-claim");
        Assert.NotEqual(-1, pendingIndex);
        Assert.True(pendingIndex < releaseIndex, string.Join(", ", _calls));
    }

    [Fact]
    public async Task Pending_result_records_a_single_non_terminal_attempt_outcome()
    {
        // Arrange
        var engine = CreateEngine();

        // Act
        await RunStepAsync(engine);

        // Assert — the attempt is closed exactly once, as Pending, never with a terminal status, so
        // the derived timeline shows step.pending and no step.completed for a poll iteration.
        Assert.DoesNotContain("complete:Succeeded", _calls);
        Assert.Single(_calls, c => c.StartsWith("complete:", StringComparison.Ordinal));
        Assert.Contains("complete:Pending", _calls);
    }

    [Fact]
    public async Task Pending_still_dispatches_when_another_party_recorded_the_ledger_row_first()
    {
        // Arrange — a store that renews the row in two calls, and recovery or a loop recorded it in between. Its job may
        // already have run and lost the claim this invocation holds. Skipping the reschedule would leave
        // the step unclaimed with nothing queued, and recovery skips keys that carry a dispatch row.
        _runStore.RenewDispatchAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _calls.Add("renew-dispatch");
                return Task.FromResult(false);
            });
        var engine = CreateEngine();

        // Act
        await RunStepAsync(engine);

        // Assert — a duplicate is absorbed by the claim; a missing attempt strands the step. The row has somebody else's token,
        // and is noted as sent all the same: the sweep would send the step once more.
        var pendingTail = _calls.SkipWhile(c => c != "renew-dispatch").ToList();
        Assert.Equal(["renew-dispatch", "release-claim", "schedule"], pendingTail);
        await _runStore.Received(1).AnnotateDispatchAsync(Arg.Any<Guid>(), StepKey, Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _runStore.DidNotReceiveWithAnyArgs().AnnotateDispatchAsync(default, default!, default(Guid), default!, default);
        Assert.Contains(_logger.ReceivedCalls(), c =>
            c.GetMethodInfo().Name == nameof(ILogger.Log)
            && c.GetArguments()[1] is EventId { Id: 3007 });
    }

    [Fact]
    public async Task Pending_reasserts_the_ledger_when_the_dispatcher_throws_after_the_claim_release()
    {
        // Arrange
        _dispatcher.ScheduleStepAsync(
                Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(),
                Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<string?>>(_ => throw new InvalidOperationException("broker down"));
        var engine = CreateEngine(withSignalStore: true);

        // Act
        var ex = await Record.ExceptionAsync(() => RunStepAsync(engine));

        // Assert — the failure propagates (so the runtime retries the job), and the ledger is re-asserted
        // after it.
        Assert.IsType<InvalidOperationException>(ex);
        Assert.Equal("record-dispatch", _calls[^1]);
    }

    [Fact]
    public async Task Dispatcher_failure_leaves_the_ledger_row_for_the_sweep()
    {
        // Arrange — the queue may have taken minutes to refuse the check. The sweep of unsent dispatches is sending it by then, and
        // has to find the row when it notes that it did.
        _dispatcher.ScheduleStepAsync(
                Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(),
                Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<string?>>(_ => throw new InvalidOperationException("broker down"));
        var engine = CreateEngine();

        // Act
        var ex = await Record.ExceptionAsync(() => RunStepAsync(engine));

        // Assert — asserting the row changes nothing when it is there.
        Assert.IsType<InvalidOperationException>(ex);
        var pendingTail = _calls.SkipWhile(c => c != "renew-dispatch").ToList();
        Assert.Equal(["renew-dispatch", "release-claim", "record-dispatch"], pendingTail);
        await _runStore.DidNotReceiveWithAnyArgs().AnnotateDispatchAsync(default, default!, default(Guid), default!, default);
    }

    [Fact]
    public async Task Dispatcher_failure_surfaces_the_dispatch_error_when_the_ledger_cannot_be_asserted_either()
    {
        // Arrange
        _dispatcher.ScheduleStepAsync(
                Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(),
                Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<string?>>(_ => throw new InvalidOperationException("broker down"));
        _runStore.TryRecordDispatchAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<bool>(new TimeoutException("db down")));
        var engine = CreateEngine();

        // Act
        var ex = await Record.ExceptionAsync(() => RunStepAsync(engine));

        // Assert — the original dispatch failure wins; that of the ledger is logged.
        Assert.Equal("broker down", Assert.IsType<InvalidOperationException>(ex).Message);
        Assert.Contains(_logger.ReceivedCalls(), c =>
            c.GetMethodInfo().Name == nameof(ILogger.Log)
            && c.GetArguments()[1] is EventId { Id: 3004 });
    }

    // ── Race 1: post-release signal-waiter re-check ─────────────────────────────

    [Fact]
    public async Task Pending_resumes_immediately_when_the_signal_landed_while_the_claim_was_held()
    {
        // Arrange — the delivery committed while this invocation held the claim, so the dispatcher's
        // nudge could only lose it. The post-release re-check must pick the delivery up.
        _signalStore.GetWaiterAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _calls.Add("read-waiter");
                return new ValueTask<FlowSignalWaiter?>(DeliveredWaiter());
            });
        IStepInstance? resumed = null;
        CancellationToken resumeToken = default;
        Guid renewed = default, noted = default;
        _runStore.When(store => store.RenewDispatchAsync(Arg.Any<Guid>(), StepKey, Arg.Any<Guid>(), Arg.Any<CancellationToken>())).Do(call => renewed = call.ArgAt<Guid>(2));
        _runStore.When(store => store.AnnotateDispatchAsync(Arg.Any<Guid>(), StepKey, Arg.Any<Guid>(), "job-2", Arg.Any<CancellationToken>())).Do(call => noted = call.ArgAt<Guid>(2));
        _dispatcher.EnqueueStepAsync(
                Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(),
                Arg.Do<IStepInstance>(s => resumed = s), Arg.Do<CancellationToken>(t => resumeToken = t))
            .Returns(_ =>
            {
                _calls.Add("enqueue");
                return new ValueTask<string?>("job-2");
            });
        var engine = CreateEngine(withSignalStore: true);
        var before = DateTimeOffset.UtcNow;

        // Act
        await RunStepAsync(engine);

        // Assert — the waiter is read only after the claim is released (so it observes any delivery
        // that saw the claim held), and before the step counts as sent: a process that ends in between leaves
        // it to the sweep. The resume is a fresh instance due now, not the parked one, and takes the place of the daily look.
        var tail = _calls.SkipWhile(c => c != "release-claim").ToList();
        Assert.Equal(["release-claim", "read-waiter", "enqueue"], tail);
        Assert.NotEqual(Guid.Empty, noted);
        Assert.Equal(renewed, noted);
        Assert.NotNull(resumed);
        Assert.NotSame(_parkedInstance, resumed);
        Assert.Equal(StepKey, resumed!.Key);
        Assert.InRange(resumed.ScheduledTime, before, DateTimeOffset.UtcNow);
        Assert.Equal(CancellationToken.None, resumeToken);
    }

    [Fact]
    public async Task Pending_does_not_resume_when_the_waiter_has_no_delivery()
    {
        // Arrange — the ordinary park: nothing delivered yet.
        var engine = CreateEngine(withSignalStore: true);

        // Act
        await RunStepAsync(engine);

        // Assert
        Assert.Contains("read-waiter", _calls);
        Assert.DoesNotContain("enqueue", _calls);
    }

    [Fact]
    public async Task Pending_skips_the_re_check_when_no_signal_store_is_registered()
    {
        // Arrange
        var engine = CreateEngine(withSignalStore: false);

        // Act
        await RunStepAsync(engine);

        // Assert
        Assert.DoesNotContain("read-waiter", _calls);
        Assert.DoesNotContain("enqueue", _calls);
    }

    /// <summary>
    /// The message of the failed attempt has taken a step that an operator retries, and has found the waiter of that attempt. The retry removes it right after. Without a waiter no signal is
    /// accepted; the next look registers a new one.
    /// </summary>
    [Fact]
    public async Task A_step_whose_waiter_is_gone_looks_again_soon()
    {
        // Arrange
        _signalStore.GetWaiterAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<FlowSignalWaiter?>((FlowSignalWaiter?)null));
        var delay = TimeSpan.Zero;
        _dispatcher.When(d => d.ScheduleStepAsync(
                Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()))
            .Do(call => delay = call.ArgAt<TimeSpan>(3));

        // Act
        await RunStepAsync(CreateEngine(withSignalStore: true));

        // Assert
        Assert.Equal(TimeSpan.FromSeconds(10), delay);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failing_waiter_re_check_does_not_fail_the_step_which_looks_again_soon(bool isTimeoutOfTheClient)
    {
        // Arrange — the signal may have come while this invocation held the claim, and the handler wants to sleep for a day.
        _signalStore.GetWaiterAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(isTimeoutOfTheClient ? new TaskCanceledException("timeout of the client") : new InvalidOperationException("storage down"));
        var delay = TimeSpan.Zero;
        _dispatcher.When(d => d.ScheduleStepAsync(
                Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()))
            .Do(call => delay = call.ArgAt<TimeSpan>(3));
        var engine = CreateEngine(withSignalStore: true);

        // Act
        var ex = await Record.ExceptionAsync(() => RunStepAsync(engine));

        // Assert
        Assert.Null(ex);
        Assert.Contains("schedule", _calls);
        Assert.Equal(TimeSpan.FromSeconds(10), delay);
        Assert.DoesNotContain("enqueue", _calls);
        Assert.Contains(_logger.ReceivedCalls(), c =>
            c.GetMethodInfo().Name == nameof(ILogger.Log)
            && c.GetArguments()[1] is EventId { Id: 3009 });
    }

    // ── Recorded outcome & telemetry ────────────────────────────────────────────

    [Fact]
    public async Task A_run_terminated_mid_poll_records_step_skipped_and_nothing_else()
    {
        // Arrange — not cancelled at the entry gate, cancelled by the time the handler returned Pending.
        var controlStore = Substitute.For<IFlowRunControlStore>();
        controlStore.GetRunControlAsync(_runId).Returns(
            Task.FromResult<FlowRunControlRecord?>(null),
            Task.FromResult<FlowRunControlRecord?>(new FlowRunControlRecord { RunId = _runId, CancelRequested = true }));
        var engine = CreateEngine(withSignalStore: true, runControlStore: controlStore);

        // Act
        await RunStepAsync(engine);

        // Assert — skipped instead of parked: the attempt ends Skipped (so the derived timeline shows
        // step.skipped, not step.pending), with no hand-off and no re-check.
        var outcomes = _calls.Where(c => c.StartsWith("complete:", StringComparison.Ordinal)).ToList();
        Assert.Equal("complete:Skipped", outcomes[^1]);
        Assert.DoesNotContain("complete:Succeeded", outcomes);
        Assert.DoesNotContain("release-dispatch", _calls);
        Assert.DoesNotContain("release-claim", _calls);
        Assert.DoesNotContain("read-waiter", _calls);
    }

    [Fact]
    public async Task A_step_skipped_at_the_entry_gate_is_recorded_skipped_without_executing()
    {
        // Arrange — the entry gate is also what a parked step's safety-net attempt hits long after the
        // timeout sweep force-closed the run. The repeated Skipped attempt it records is collapsed by
        // FlowRunTimeline, so it never adds a late step.skipped entry to the timeline.
        var controlStore = Substitute.For<IFlowRunControlStore>();
        controlStore.GetRunControlAsync(_runId)
            .Returns(Task.FromResult<FlowRunControlRecord?>(new FlowRunControlRecord { RunId = _runId, CancelRequested = true }));
        var engine = CreateEngine(runControlStore: controlStore);

        // Act
        await RunStepAsync(engine);

        // Assert
        Assert.Equal(["complete:Skipped"], _calls.Where(c => c.StartsWith("complete:", StringComparison.Ordinal)));
        Assert.Empty(_stepExecutor.ReceivedCalls());
    }

    // ── Failure during the hand-off (QA finding B1) ─────────────────────────────

    [Fact]
    public async Task A_storage_fault_during_the_hand_off_releases_the_claim_and_rethrows()
    {
        // Arrange — the row is renewed while the claim is held. If that throws and the
        // claim stays held, the runtime's retry of this job loses TryClaimStepAsync and the step never
        // runs again.
        var fault = new InvalidOperationException("transient: deadlock victim");
        _runStore.RenewDispatchAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw fault);
        var engine = CreateEngine();

        // Act
        var ex = await Record.ExceptionAsync(() => RunStepAsync(engine));

        // Assert — the fault propagates (the runtime retries), the claim is released so that retry can
        // claim, the ledger is re-asserted, and nothing is scheduled by this failed attempt.
        Assert.Same(fault, ex);
        Assert.Contains("release-claim", _calls);
        Assert.Equal("record-dispatch", _calls[^1]);
        Assert.DoesNotContain("schedule", _calls);
    }

    [Fact]
    public async Task After_a_hand_off_fault_the_runtime_retry_can_claim_and_run_the_step()
    {
        // Arrange — the QA repro, with a real claim store: RenewDispatchAsync throws once.
        var claims = new FlowOrchestrator.InMemory.InMemoryFlowRunStore();
        var throwOnce = true;
        _runStore.RenewDispatchAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (throwOnce)
                {
                    throwOnce = false;
                    throw new InvalidOperationException("transient");
                }

                return Task.FromResult(true);
            });
        var engine = CreateEngine(runtimeStoreOverride: claims);

        // Act — the failed attempt, then the runtime's retry of the same job.
        var first = await Record.ExceptionAsync(() => RunStepAsync(engine));
        await RunStepAsync(engine);

        // Assert
        Assert.NotNull(first);
        Assert.Equal(2, _stepExecutor.ReceivedCalls().Count());
    }

    // ── Re-check gating and resume shape (QA findings B4, B5) ───────────────────

    [Fact]
    public async Task No_re_check_for_a_step_type_other_than_WaitForSignal()
    {
        // Arrange — a custom handler that parks while a delivered waiter exists for its key would be
        // resumed on every attempt: an unbounded hot loop. Polling steps also skip the read.
        _signalStore.GetWaiterAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<FlowSignalWaiter?>(DeliveredWaiter()));
        var engine = CreateEngine(withSignalStore: true);

        // Act
        await RunStepAsync(engine, stepType: "PollShipment");

        // Assert
        Assert.DoesNotContain("read-waiter", _calls);
        Assert.DoesNotContain("enqueue", _calls);
    }

    [Fact]
    public async Task The_resume_uses_the_manifest_inputs_not_the_already_resolved_ones()
    {
        // Arrange — the parked instance carries inputs DefaultStepExecutor already resolved. Resolving
        // them again would turn a payload string that merely looks like an expression into a live one.
        _signalStore.GetWaiterAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<FlowSignalWaiter?>(DeliveredWaiter()));
        IStepInstance? resumed = null;
        _dispatcher.EnqueueStepAsync(
                Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Do<IStepInstance>(s => resumed = s), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<string?>("job-2"));
        var engine = CreateEngine(withSignalStore: true);
        var manifestInputs = new Dictionary<string, object?> { ["signalName"] = "@triggerBody().channel" };

        // Act
        await RunStepAsync(
            engine,
            manifestInputs: manifestInputs,
            parkedInputs: new Dictionary<string, object?> { ["signalName"] = "@triggerHeaders()['Authorization']" },
            index: 3);

        // Assert
        Assert.NotNull(resumed);
        Assert.Equal("@triggerBody().channel", resumed!.Inputs["signalName"]);
        Assert.NotSame(manifestInputs, resumed.Inputs);
        Assert.Equal(3, resumed.Index);
    }

    [Fact]
    public async Task Claim_loss_is_counted_on_the_step_claim_lost_meter()
    {
        // Arrange
        _runtimeStore.TryClaimStepAsync(Arg.Any<Guid>(), Arg.Any<string>())
            .Returns(Task.FromResult(false));
        var telemetry = new FlowOrchestratorTelemetry();
        var measured = new List<(long Value, string? StepKey)>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (ReferenceEquals(instrument.Meter, telemetry.Meter) && instrument.Name == "flow_step_claim_lost")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            string? stepKey = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "step_key")
                {
                    stepKey = tag.Value as string;
                }
            }

            measured.Add((value, stepKey));
        });
        listener.Start();
        var engine = CreateEngine(telemetry: telemetry, enableOpenTelemetry: true);

        // Act
        await RunStepAsync(engine);

        // Assert
        Assert.Equal([(1L, StepKey)], measured);
        Assert.Empty(_stepExecutor.ReceivedCalls());
    }

    private static FlowSignalWaiter DeliveredWaiter() => new()
    {
        StepKey = StepKey,
        SignalName = "approval",
        CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-1),
        DeliveredAt = DateTimeOffset.UtcNow,
        PayloadJson = "{\"approved\":true}"
    };

    private async Task RunStepAsync(
        FlowOrchestratorEngine engine,
        string stepType = "WaitForSignal",
        Dictionary<string, object?>? manifestInputs = null,
        Dictionary<string, object?>? parkedInputs = null,
        int index = 0)
    {
        var flow = Substitute.For<IFlowDefinition>();
        flow.Id.Returns(Guid.NewGuid());
        flow.Manifest.Returns(new FlowManifest
        {
            Steps = new StepCollection
            {
                [StepKey] = new StepMetadata { Type = stepType, Inputs = manifestInputs ?? new Dictionary<string, object?>() }
            }
        });

        _parkedInstance = new StepInstance(StepKey, stepType)
        {
            RunId = _runId,
            Index = index,
            Inputs = parkedInputs ?? new Dictionary<string, object?>()
        };
        await engine.RunStepAsync(new CoreExecutionContext { RunId = _runId }, flow, _parkedInstance);
    }

    private FlowOrchestratorEngine CreateEngine(
        bool withSignalStore = false,
        IFlowRunControlStore? runControlStore = null,
        FlowOrchestratorTelemetry? telemetry = null,
        bool enableOpenTelemetry = false,
        IFlowRunRuntimeStore? runtimeStoreOverride = null) =>
        new(
            _dispatcher,
            new FlowGraphPlanner(),
            _stepExecutor,
            Substitute.For<IFlowStore>(),
            _runStore,
            _outputsRepo,
            Substitute.For<IExecutionContextAccessor>(),
            FlowRegistry.Empty,
            [runtimeStoreOverride ?? _runtimeStore],
            [runControlStore ?? EngineTestStores.ControlStore()],
            new FlowRunControlOptions(),
            new FlowObservabilityOptions { EnableOpenTelemetry = enableOpenTelemetry },
            telemetry ?? new FlowOrchestratorTelemetry(),
            _logger,
            eventNotifier: NoopFlowEventNotifier.Instance,
            signalStore: withSignalStore ? _signalStore : null);
}
