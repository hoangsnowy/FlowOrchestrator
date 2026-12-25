using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using Microsoft.Extensions.Logging;
using NSubstitute;
using CoreExecutionContext = FlowOrchestrator.Core.Execution.ExecutionContext;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// Deterministic engine harness for loop-barrier tests. A recording <see cref="IStepDispatcher"/>
/// captures every dispatch into a pending list, and the drain helpers re-enter
/// <see cref="FlowOrchestratorEngine.RunStepAsync"/> inline — mirroring the InMemory runtime's
/// dispatch-then-execute loop with no scheduling delay, so tests can pick the exact interleaving
/// they want to exercise without depending on wall-clock timing.
/// </summary>
/// <remarks>
/// The store is the real <see cref="InMemoryFlowRunStore"/> (run store + runtime store + control
/// store) and the real <see cref="InMemoryOutputsRepository"/>, because the barrier reads the
/// iteration count back through <see cref="IOutputsRepository.GetStepOutputAsync"/> and the
/// completion gate reads step statuses back through <see cref="IFlowRunRuntimeStore"/>. Only the
/// step executor and the dispatcher are substituted.
/// </remarks>
internal sealed class LoopBarrierEngineHarness
{
    /// <summary>
    /// One for all instances: each telemetry registers a meter with the process for good. An OTLP host needs time quadratic in their
    /// number to start, and a few thousand of them kept the unit job busy for minutes.
    /// </summary>
    private static readonly FlowOrchestratorTelemetry Telemetry = new();

    private readonly IFlowDefinition _flow;
    private readonly List<IStepInstance> _pending = [];
    private readonly List<string> _enqueued = [];
    private readonly TaskCompletionSource _firstDispatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Exception? _nextDispatchFault;

    private (string StepKey, Exception Fault)? _keyedDispatchFault;

    /// <summary>Makes the next dispatcher call throw <paramref name="fault"/> instead of queueing the step.</summary>
    public void FailNextDispatch(Exception fault) => Volatile.Write(ref _nextDispatchFault, fault);

    /// <summary>Makes the first dispatcher call for <paramref name="stepKey"/> throw <paramref name="fault"/>.</summary>
    public void FailDispatchOf(string stepKey, Exception fault)
    {
        lock (_pending)
        {
            _keyedDispatchFault = (stepKey, fault);
        }
    }

    /// <summary>Creates a harness bound to <paramref name="flow"/>.</summary>
    /// <param name="flow">Flow definition executed by the harness.</param>
    /// <param name="resultForStep">
    /// Maps a runtime step key to the result the substituted <see cref="IStepExecutor"/> returns.
    /// </param>
    /// <param name="runControlOptions">Run-control options; defaults to no run timeout.</param>
    /// <param name="eventNotifier">Optional lifecycle-event sink, for exactly-once completion assertions.</param>
    /// <param name="runtimeStore">
    /// Optional decorator over <see cref="Store"/> handed to the engine as its runtime store, so a test can
    /// gate one read and force an interleaving. Defaults to <see cref="Store"/> itself.
    /// </param>
    /// <param name="runStore">
    /// Optional decorator over <see cref="Store"/> handed to the engine as its run store, so a test can
    /// inject a fault into one write. Defaults to <see cref="Store"/> itself.
    /// </param>
    /// <param name="controlStore">
    /// Optional decorator over <see cref="Store"/> handed to the engine as its run-control store, so a test can
    /// interleave a write (e.g. a user cancel) with the engine's. Defaults to <see cref="Store"/> itself.
    /// </param>
    public LoopBarrierEngineHarness(
        IFlowDefinition flow,
        Func<string, IStepResult> resultForStep,
        FlowRunControlOptions? runControlOptions = null,
        IFlowEventNotifier? eventNotifier = null,
        Func<InMemoryFlowRunStore, IFlowRunRuntimeStore>? runtimeStore = null,
        Func<InMemoryFlowRunStore, IFlowRunStore>? runStore = null,
        Func<InMemoryFlowRunStore, IFlowRunControlStore>? controlStore = null)
    {
        _flow = flow;
        Store = new InMemoryFlowRunStore();

        var dispatcher = Substitute.For<IStepDispatcher>();

        ValueTask<string?> Capture(NSubstitute.Core.CallInfo call)
        {
            if (Interlocked.Exchange(ref _nextDispatchFault, null) is { } fault)
            {
                return ValueTask.FromException<string?>(fault);
            }

            var step = call.Arg<IStepInstance>()!;
            lock (_pending)
            {
                if (_keyedDispatchFault is { } keyed && string.Equals(keyed.StepKey, step.Key, StringComparison.Ordinal))
                {
                    _keyedDispatchFault = null;
                    return ValueTask.FromException<string?>(keyed.Fault);
                }

                _enqueued.Add(step.Key);
                _pending.Add(step);
            }

            _firstDispatch.TrySetResult();
            return new ValueTask<string?>("job-" + step.Key);
        }

        dispatcher.EnqueueStepAsync(
                Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(),
                Arg.Any<IStepInstance>(), Arg.Any<CancellationToken>())
            .Returns(Capture);

        dispatcher.ScheduleStepAsync(
                Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(),
                Arg.Any<IStepInstance>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Capture);

        var stepExecutor = Substitute.For<IStepExecutor>();
        stepExecutor.ExecuteAsync(
                Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>())
            .Returns(call => new ValueTask<IStepResult>(resultForStep(call.Arg<IStepInstance>()!.Key)));

        var flowRepo = new FlowRegistry(new[] { flow });
        FlowRepository = flowRepo;

        Engine = new FlowOrchestratorEngine(
            dispatcher,
            new FlowGraphPlanner(),
            stepExecutor,
            Substitute.For<IFlowStore>(),
            runStore?.Invoke(Store) ?? Store,
            new InMemoryOutputsRepository(),
            Substitute.For<IExecutionContextAccessor>(),
            flowRepo,
            [runtimeStore?.Invoke(Store) ?? Store],
            [controlStore?.Invoke(Store) ?? Store],
            runControlOptions ?? new FlowRunControlOptions(),
            new FlowObservabilityOptions { EnableOpenTelemetry = false },
            Telemetry,
            Substitute.For<ILogger<FlowOrchestratorEngine>>(),
            eventNotifier ?? NoopFlowEventNotifier.Instance) { Pause = length => Pause(length) };
    }

    /// <summary>What the engine does between two tries of a call or two looks at a run; it does not wait unless a test says so.</summary>
    public Func<TimeSpan, Task> Pause { get; set; } = static _ => Task.CompletedTask;

    /// <summary>Ends with the first step that is handed to the dispatcher.</summary>
    public Task FirstDispatch => _firstDispatch.Task;

    /// <summary>Engine under test.</summary>
    public FlowOrchestratorEngine Engine { get; }

    /// <summary>Real in-memory store backing run, runtime, and control state.</summary>
    public InMemoryFlowRunStore Store { get; }

    /// <summary>Substituted flow repository, pre-seeded with the harness flow.</summary>
    public FlowRegistry FlowRepository { get; }

    /// <summary>Every step key the dispatcher was asked to enqueue, in call order.</summary>
    public IReadOnlyList<string> Enqueued
    {
        get
        {
            lock (_pending)
            {
                return [.. _enqueued];
            }
        }
    }

    /// <summary>Step keys captured by the dispatcher and not yet executed.</summary>
    public IReadOnlyList<string> PendingKeys
    {
        get
        {
            lock (_pending)
            {
                return _pending.ConvertAll(s => s.Key);
            }
        }
    }

    /// <summary>Triggers the flow and returns the run id the engine settled on.</summary>
    /// <param name="body">Trigger payload.</param>
    /// <param name="headers">
    /// Trigger headers; supply an idempotency key here to exercise the duplicate-trigger path.
    /// </param>
    public async Task<Guid> TriggerAsync(object? body = null, IReadOnlyDictionary<string, string>? headers = null)
    {
        var ctx = new TriggerContext
        {
            RunId = Guid.NewGuid(),
            Flow = _flow,
            Trigger = new Trigger("manual", "Manual", body, headers: headers)
        };

        await Engine.TriggerAsync(ctx);
        return ctx.RunId;
    }

    /// <summary>Executes the oldest queued step.</summary>
    public Task RunNextAsync() => RunAtAsync(0);

    /// <summary>Executes the queued step with the given key, failing the test when it is absent.</summary>
    public Task RunKeyAsync(string stepKey)
    {
        int index;
        lock (_pending)
        {
            index = _pending.FindIndex(s => string.Equals(s.Key, stepKey, StringComparison.Ordinal));
        }

        Assert.True(index >= 0, $"Step '{stepKey}' is not queued. Queued: {string.Join(", ", PendingKeys)}.");
        return RunAtAsync(index);
    }

    /// <summary>Executes every queued step, including work queued while draining.</summary>
    public async Task DrainAsync()
    {
        while (true)
        {
            lock (_pending)
            {
                if (_pending.Count == 0)
                {
                    return;
                }
            }

            await RunAtAsync(0);
        }
    }

    /// <summary>Executes two queued steps concurrently, so their continuations genuinely overlap.</summary>
    public Task RunConcurrentlyAsync(string firstStepKey, string secondStepKey)
    {
        var first = Take(firstStepKey);
        var second = Take(secondStepKey);
        return Task.WhenAll(Invoke(first), Invoke(second));

        IStepInstance Take(string key)
        {
            lock (_pending)
            {
                var index = _pending.FindIndex(s => string.Equals(s.Key, key, StringComparison.Ordinal));
                Assert.True(index >= 0, $"Step '{key}' is not queued.");
                var step = _pending[index];
                _pending.RemoveAt(index);
                return step;
            }
        }

        Task Invoke(IStepInstance step) => Task.Run(() =>
            Engine.RunStepAsync(new CoreExecutionContext { RunId = step.RunId }, _flow, step).AsTask());
    }

    /// <summary>
    /// Re-enters the engine for a step that is not (or no longer) in the pending queue, modelling
    /// an at-least-once redelivery of a message the runtime already delivered once.
    /// </summary>
    /// <param name="runId">Run the redelivered message belongs to.</param>
    /// <param name="stepKey">Runtime key carried by the redelivered message.</param>
    /// <param name="stepType">Handler type carried by the redelivered message.</param>
    public Task RedeliverAsync(Guid runId, string stepKey, string stepType)
    {
        var step = new StepInstance(stepKey, stepType)
        {
            RunId = runId,
            ScheduledTime = DateTimeOffset.UtcNow,
            Inputs = new Dictionary<string, object?>()
        };

        return Engine.RunStepAsync(new CoreExecutionContext { RunId = runId }, _flow, step).AsTask();
    }

    /// <summary>Current persisted run status.</summary>
    public async Task<string> RunStatusAsync(Guid runId) =>
        (await Store.GetRunDetailAsync(runId))!.Status;

    /// <summary>Current persisted status of a step, or <see langword="null"/> when it has no row yet.</summary>
    public async Task<string?> StepStatusAsync(Guid runId, string stepKey) =>
        (await StepRecordAsync(runId, stepKey))?.Status;

    /// <summary>Error/reason text persisted on a step row, or <see langword="null"/> when it has no row yet.</summary>
    public async Task<string?> StepReasonAsync(Guid runId, string stepKey) =>
        (await StepRecordAsync(runId, stepKey))?.ErrorMessage;

    /// <summary>The persisted step row, or <see langword="null"/> when the step has not started.</summary>
    public async Task<FlowStepRecord?> StepRecordAsync(Guid runId, string stepKey)
    {
        var detail = await Store.GetRunDetailAsync(runId);
        return detail?.Steps?.FirstOrDefault(s => s.StepKey == stepKey);
    }

    private async Task RunAtAsync(int index)
    {
        IStepInstance step;
        lock (_pending)
        {
            step = _pending[index];
            _pending.RemoveAt(index);
        }

        await Engine.RunStepAsync(new CoreExecutionContext { RunId = step.RunId }, _flow, step);
    }
}
