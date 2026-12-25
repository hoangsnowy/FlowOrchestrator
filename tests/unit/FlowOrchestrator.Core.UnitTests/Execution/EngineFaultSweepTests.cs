using System.Reflection;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Hosting;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;
using CoreExecutionContext = FlowOrchestrator.Core.Execution.ExecutionContext;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// Runs a flow once for every single store and dispatcher call it makes, lets that one call fail, and checks that the run
/// still ends as it would have, without a restart.
/// </summary>
/// <remarks>
/// <para>
/// A failed call is what a failover, a throttled broker or a dropped connection looks like to the engine. The runtime then
/// delivers the message again, and the two periodic sweeps run as they do in a healthy host. Each call is failed in two ways:
/// before it had any effect, and after (the answer was lost, so the caller cannot tell).
/// </para>
/// <para>
/// A message says which call failed; <see cref="Simulation.Calls"/> lists all of them in order.
/// </para>
/// </remarks>
public sealed class EngineFaultSweepTests
{
    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000fa");

    /// <summary>The flows; every shape continues, fans out, skips or joins in its own way.</summary>
    public static TheoryData<string> Shapes => ["chain", "diamond", "failure", "when", "loop", "loop-two-entries", "loop-unlimited", "nested"];

    private static StepCollection StepsOf(string shape) => shape switch
    {
        "chain" => new() { ["a"] = Work(), ["b"] = Work("a"), ["c"] = Work("b") },
        "diamond" => new() { ["a"] = Work(), ["b"] = Work("a"), ["c"] = Work("a"), ["d"] = Work("b", "c") },
        "failure" => new() { ["bad"] = Work(), ["b"] = Work("bad"), ["c"] = Work("b"), ["other"] = Work() },
        "when" => new() { ["a"] = Work(), ["b"] = When(Work("a")), ["c"] = AfterAny(Work(), "b") },
        "loop" => new() { ["a"] = Work(), ["each"] = Items(5, Loop(2, new() { ["x"] = Work(), ["y"] = Work("x") }, "a")), ["z"] = Work("each") },
        "loop-two-entries" => new() { ["each"] = Items(4, Loop(2, new() { ["x"] = Work(), ["y"] = Work(), ["j"] = Work("x", "y") })), ["z"] = Work("each") },
        "loop-unlimited" => new() { ["each"] = Items(4, Loop(int.MaxValue, new() { ["x"] = Work(), ["y"] = Work() })), ["z"] = Work("each") },
        "nested" => new() { ["each"] = Items(2, Loop(1, new() { ["x"] = Work(), ["in"] = Items(3, Loop(2, new() { ["p"] = Work(), ["q"] = Work("p") }, "x")) })), ["z"] = Work("each") },
        _ => throw new ArgumentOutOfRangeException(nameof(shape)),
    };

    private static LoopStepMetadata Items(int count, LoopStepMetadata loop)
    {
        loop.ForEach = Enumerable.Range(0, count).Cast<object?>().ToList();
        return loop;
    }

    private static StepMetadata When(StepMetadata step)
    {
        step.RunAfter["a"] = new RunAfterCondition { Statuses = [StepStatus.Succeeded], When = "false" };
        return step;
    }

    private static StepMetadata AfterAny(StepMetadata step, string dependency)
    {
        step.RunAfter[dependency] = [StepStatus.Succeeded, StepStatus.Skipped];
        return step;
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task AnySingleCallFails_TheRunStillEndsAsItWouldHave(string shape)
    {
        // Arrange - the run without a fault says how it must end and which calls there are to fail.
        var flow = Flow(FlowId, "1", StepsOf(shape));
        var expected = new Simulation(flow);
        await expected.RunAsync();
        Assert.NotEqual("Running", expected.RunStatus);
        var failures = new List<string>();

        // Act
        for (var call = 0; call < expected.Calls.Count; call++)
        {
            foreach (var afterEffect in new[] { false, true })
            {
                var sim = new Simulation(flow) { FailCall = call, FailAfterEffect = afterEffect };
                await sim.RunAsync();

                var problem = sim.RunStatus == "Running" ? $"the run is stuck, steps are {sim.Statuses}"
                    : sim.FailedStep is { } failed ? sim.StatusOf(failed) == StepStatus.Failed ? null : $"{failed} is {sim.StatusOf(failed)}, not Failed"
                    : sim.RunStatus != expected.RunStatus ? $"run is {sim.RunStatus}"
                    : sim.Statuses != expected.Statuses ? $"steps are {sim.Statuses}, not {expected.Statuses}"
                    : sim.Executions.GroupBy(k => k).FirstOrDefault(g => g.Count() > 1) is { } twice && !sim.FailedBeforeOutcomeWasRecorded ? $"{twice.Key} ran {twice.Count()} times"
                    : null;
                if (problem is not null)
                {
                    failures.Add($"call {call} ({sim.Calls[call]}) failed {(afterEffect ? "after" : "before")} its effect: {problem}");
                }
            }
        }

        // Assert
        Assert.True(failures.Count == 0, $"{failures.Count} of {expected.Calls.Count * 2} faults:{Environment.NewLine}{string.Join(Environment.NewLine, failures.Take(40))}");
    }

    /// <summary>
    /// A step of a pinned run was parked, and now a host has its handler: three messages of the park are in the queue, and any one call fails while they are
    /// handled.
    /// </summary>
    [Theory]
    [InlineData("chain, first")]
    [InlineData("chain, second")]
    [InlineData("poll")]
    [InlineData("diamond")]
    [InlineData("loop child")]
    [InlineData("cancelled")]
    public async Task AnySingleCallFails_WhileAParkedStepGoesOn_TheRunStillEnds(string shape)
    {
        // Arrange
        var steps = shape switch
        {
            "chain, first" or "cancelled" => new StepCollection { ["a"] = Extra(), ["b"] = Work("a") },
            "chain, second" => new StepCollection { ["a"] = Work(), ["b"] = Extra("a"), ["c"] = Work("b") },
            "poll" => new StepCollection { ["poll"] = Extra(), ["b"] = Work("poll") },
            "diamond" => new StepCollection { ["a"] = Work(), ["b"] = Extra("a"), ["c"] = Work("a"), ["d"] = Work("b", "c") },
            _ => new StepCollection { ["each"] = Loop(2, new StepCollection { ["x"] = Extra(), ["y"] = Work("x") }), ["z"] = Work("each") }
        };
        var flow = Flow(FlowId, "1", steps);
        var expected = new Simulation(flow, pinned: true) { CancelsWhileParked = shape == "cancelled" };
        await expected.RunAsync();
        Assert.Equal(shape == "cancelled" ? "Cancelled" : "Succeeded", expected.RunStatus);
        var failures = new List<string>();

        // Act
        for (var call = 0; call < expected.Calls.Count; call++)
        {
            foreach (var afterEffect in new[] { false, true })
            {
                var sim = new Simulation(flow, pinned: true) { FailCall = call, FailAfterEffect = afterEffect, CancelsWhileParked = shape == "cancelled" };
                await sim.RunAsync();
                if (sim.RunStatus == "Running")
                {
                    failures.Add($"call {call} ({sim.Calls[call]}) failed {(afterEffect ? "after" : "before")} its effect: the run is stuck, steps are {sim.Statuses}");
                }
                else if (sim.RunStatus != expected.RunStatus ? sim.FailedStep is null : shape != "cancelled" && sim.FailedStep is null && sim.Statuses != expected.Statuses)
                {
                    failures.Add($"call {call} ({sim.Calls[call]}) failed {(afterEffect ? "after" : "before")} its effect: {sim.RunStatus}, {sim.Statuses}");
                }
            }
        }

        // Assert
        Assert.True(failures.Count == 0, $"{failures.Count} of {expected.Calls.Count * 2} faults:{Environment.NewLine}{string.Join(Environment.NewLine, failures.Take(40))}");
    }

    private static StepMetadata Extra(params string[] after)
    {
        var step = Work(after);
        step.Type = "Extra";
        return step;
    }

    /// <summary>One engine, one worker, an in-memory store and a queue that delivers a message again when its handling failed.</summary>
    private sealed class Simulation
    {
        private static readonly string[] RecordsOutcome = [nameof(IFlowRunRuntimeStore.TryRecordLeasedStepCompleteAsync), nameof(IFlowRunRuntimeStore.PinStepLeaseAsync)];

        private static readonly string[] SavesInputOrOutput =
            [nameof(IOutputsRepository.SaveStepInputAsync), nameof(IOutputsRepository.SaveStepOutputAsync), nameof(IOutputsRepository.GetStepOutputAsync)];

        private readonly IFlowDefinition _flow;
        private readonly FlowRegistry _flows;
        private readonly InMemoryFlowRunStore _store = new();
        private readonly InMemoryFlowStore _flowStore = new();
        private readonly Func<bool, FlowOrchestratorEngine> _createEngine;
        private readonly bool _pinned;
        private FlowOrchestratorEngine _engine;
        private int _checks;
        private readonly FlowRunControlOptions _options = new();
        private readonly ServiceProvider _services;
        private readonly List<(IStepInstance Step, string MessageId)> _queue = [];
        private readonly Clock _clock = new();
        private readonly Guid _runId = Guid.NewGuid();
        private bool _armed;
        private string? _currentStep;
        private bool _outcomeRecorded;

        public Simulation(IFlowDefinition flow, bool pinned = false)
        {
            _flow = flow;
            _pinned = pinned;
            _flows = new FlowRegistry([flow]);
            _store.Clock = _clock;
            var runStore = FaultProxy.Wrap<IFlowRunStore>(_store, this);
            var runtimeStore = FaultProxy.Wrap<IFlowRunRuntimeStore>(_store, this);
            var controlStore = FaultProxy.Wrap<IFlowRunControlStore>(_store, this);
            var outputs = FaultProxy.Wrap<IOutputsRepository>(new InMemoryOutputsRepository(), this);
            var dispatcher = FaultProxy.Wrap<IStepDispatcher>(new QueueDispatcher(_queue), this);
            var pinStore = FaultProxy.Wrap<IFlowManifestPinStore>(_store, this);
            var pinning = new ManifestPinningOptions { Enabled = pinned }.PinAll();
            var manifests = new PinnedManifests(pinning, NullLogger<PinnedManifests>.Instance);
            var keeper = new StepLeaseKeeper(_options);
            _createEngine = hasEveryHandler => new FlowOrchestratorEngine(
                dispatcher,
                new FlowGraphPlanner(),
                new DefaultStepExecutor(hasEveryHandler ? [new WorkHandler("Work", this), new WorkHandler("Extra", this), new LoopHandler()] : [new WorkHandler("Work", this), new LoopHandler()], Substitute.For<IServiceProvider>(), outputs, runStore),
                _flowStore,
                runStore,
                outputs,
                Substitute.For<IExecutionContextAccessor>(),
                _flows,
                [runtimeStore],
                [controlStore],
                _options,
                new FlowObservabilityOptions { EnableOpenTelemetry = false },
                InterleavingSim.Telemetry,
                NullLogger<FlowOrchestratorEngine>.Instance,
                NoopFlowEventNotifier.Instance,
                leaseKeeper: keeper,
                pinStore: pinStore,
                manifests: manifests);
            _engine = _createEngine(!pinned);
            _services = new ServiceCollection()
                .AddSingleton(runStore)
                .AddSingleton(runtimeStore)
                .AddSingleton(_flows)
                .AddSingleton(dispatcher)
                .AddSingleton(outputs)
                .AddSingleton(keeper)
                .AddSingleton(pinStore)
                .AddSingleton(controlStore)
                .AddSingleton<IFlowEventNotifier>(NoopFlowEventNotifier.Instance)
                .AddSingleton(pinning)
                .BuildServiceProvider();
        }

        /// <summary>Index of the call that fails, or -1.</summary>
        public int FailCall { get; init; } = -1;

        /// <summary>Whether the failing call takes effect first.</summary>
        public bool FailAfterEffect { get; init; }

        /// <summary>Whether an operator cancels the run while its step is parked, and nobody has the handler.</summary>
        public bool CancelsWhileParked { get; init; }

        /// <summary>Every call made after the trigger, with the step that made it.</summary>
        public List<string> Calls { get; } = [];

        /// <summary>Every handler invocation.</summary>
        public List<string> Executions { get; } = [];

        /// <summary>
        /// The step whose input or output could not be saved. The engine records such a step Failed, with the store's message as
        /// its reason, exactly as when its handler throws: the run ends, and an operator can retry the step.
        /// </summary>
        public string? FailedStep { get; private set; }

        /// <summary>Whether the failure hit a step whose outcome was not recorded yet: that one may run again.</summary>
        public bool FailedBeforeOutcomeWasRecorded { get; private set; }

        public string RunStatus => _store.GetRunStatusAsync(_runId).Result!;

        public StepStatus? StatusOf(string key) => _store.GetStepStatusesAsync(_runId).Result.TryGetValue(key, out var status) ? status : null;

        public string Statuses => string.Join(" ", _store.GetStepStatusesAsync(_runId).Result.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}={s.Value}"));

        public async Task RunAsync()
        {
            await _engine.TriggerAsync(new TriggerContext { RunId = _runId, Flow = _flow, Trigger = new Trigger("manual", "Manual", new { order = 1 }) });
            if (_pinned)
            {
                await ParkAsync();
            }

            _armed = true;
            await DrainAsync();

            // A healthy host: both sweeps run every few seconds; two rounds, as the failing call can be one of theirs.
            var scopes = _services.GetRequiredService<IServiceScopeFactory>();
            for (var round = 0; round < 3; round++)
            {
                _clock.Now += TimeSpan.FromHours(1);
                _currentStep = "sweep";
                await new FlowUnsentDispatchRecoveryHostedService(scopes, _options, NullLogger<FlowUnsentDispatchRecoveryHostedService>.Instance)
                    .SweepOnceAsync(TimeSpan.FromMinutes(1), CancellationToken.None);
                using var leases = new FlowStepLeaseHostedService(scopes, _services.GetRequiredService<StepLeaseKeeper>(), NullLogger<FlowStepLeaseHostedService>.Instance);
                await leases.SweepOnceAsync(TimeSpan.FromMinutes(1), CancellationToken.None);
                if (_pinned)
                {
                    await SweepParksAsync();
                    try
                    {
                        await _engine.EnforceDueTimeoutsAsync();
                    }
                    catch (TimeoutException)
                    {
                        // Its host logs it, and the next pass tries again.
                    }
                }

                await DrainAsync();
            }
        }

        /// <summary>Runs the flow where <c>Extra</c> has no handler until its step is parked; then the queue is slow, and three messages of the park are in it.</summary>
        private async Task ParkAsync()
        {
            await DrainAsync();
            Assert.NotEmpty((await _store.GetBlockedRunsAsync(true, 10)).Items);
            if (CancelsWhileParked)
            {
                await _store.RequestCancelAsync(_runId, "test");
            }
            else
            {
                _engine = _createEngine(true);
            }

            for (var i = 0; i < 3; i++)
            {
                _clock.Now += TimeSpan.FromHours(1);
                await SweepParksAsync();
            }

            Assert.True(_queue.Count >= 3);
        }

        private Task SweepParksAsync()
        {
            _currentStep = "sweep";
            return new FlowParkedStepHostedService(_services.GetRequiredService<IServiceScopeFactory>(), _services.GetRequiredService<ManifestPinningOptions>(), NullLogger<FlowParkedStepHostedService>.Instance)
                .SweepOnceAsync(CancellationToken.None);
        }

        /// <summary>Counts a call; throws when it is the one to fail.</summary>
        internal void OnCall(string method, bool afterEffect)
        {
            if (!_armed)
            {
                return;
            }

            if (!afterEffect)
            {
                Calls.Add($"{_currentStep}: {method}");
            }

            if (Calls.Count - 1 == FailCall && afterEffect == FailAfterEffect)
            {
                FailedBeforeOutcomeWasRecorded = !_outcomeRecorded;
                FailedStep = !_outcomeRecorded && SavesInputOrOutput.Contains(method) ? _currentStep : null;
                throw new TimeoutException($"{method} timed out.");
            }

            if (afterEffect && RecordsOutcome.Contains(method))
            {
                _outcomeRecorded = true;
            }
        }

        private async Task DrainAsync()
        {
            for (var deliveries = 0; _queue.Count > 0; deliveries++)
            {
                Assert.True(deliveries < 1000, "The messages keep coming back.");
                var (step, messageId) = _queue[0];
                _queue.RemoveAt(0);
                _currentStep = step.Key;
                _outcomeRecorded = false;
                try
                {
                    await _engine.RunStepAsync(new CoreExecutionContext { RunId = _runId, JobId = messageId }, _flow, step);
                }
                catch (TimeoutException)
                {
                    _queue.Insert(0, (step, messageId));
                }
            }
        }

        private sealed class WorkHandler(string type, Simulation owner) : IStepHandlerMetadata
        {
            public string Type { get; } = type;

            public ValueTask<IStepResult> ExecuteAsync(IServiceProvider sp, IExecutionContext ctx, IFlowDefinition flow, IStepInstance step)
            {
                owner.Executions.Add(step.Key);
                var failed = step.Key == "bad";
                if (step.Key == "poll" && ++owner._checks < 3)
                {
                    return new ValueTask<IStepResult>(new StepResult { Key = step.Key, Status = StepStatus.Pending, DelayNextStep = TimeSpan.FromSeconds(1) });
                }

                return new ValueTask<IStepResult>(new StepResult
                {
                    Key = step.Key,
                    Status = failed ? StepStatus.Failed : StepStatus.Succeeded,
                    FailedReason = failed ? "planned" : null,
                });
            }
        }

        private sealed class LoopHandler : IStepHandlerMetadata
        {
            public string Type => "ForEach";

            public async ValueTask<IStepResult> ExecuteAsync(IServiceProvider sp, IExecutionContext ctx, IFlowDefinition flow, IStepInstance step)
                => (IStepResult)(await new ForEachStepHandler().ExecuteAsync(ctx, flow, step))!;
        }

        private sealed class QueueDispatcher(List<(IStepInstance Step, string MessageId)> queue) : IStepDispatcher
        {
            private int _messages;

            public ValueTask<string?> EnqueueStepAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step, CancellationToken ct = default)
            {
                var messageId = $"m{++_messages}";
                queue.Add((step, messageId));
                return new ValueTask<string?>(messageId);
            }

            public ValueTask<string?> ScheduleStepAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step, TimeSpan delay, CancellationToken ct = default)
                => EnqueueStepAsync(context, flow, step, ct);
        }

        private sealed class Clock : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

            public override DateTimeOffset GetUtcNow() => Now;
        }
    }

    /// <summary>Reports every call of a store or dispatcher to the simulation, before and after it took effect.</summary>
    private class FaultProxy : DispatchProxy
    {
        private object _target = null!;
        private Simulation _owner = null!;

        internal static T Wrap<T>(T target, Simulation owner)
            where T : class
        {
            var proxy = Create<T, FaultProxy>();
            ((FaultProxy)(object)proxy)._target = target;
            ((FaultProxy)(object)proxy)._owner = owner;
            return proxy;
        }

        /// <inheritdoc/>
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            // The in-memory stores complete synchronously, so throwing here is what awaiting a failed call does.
            _owner.OnCall(targetMethod!.Name, afterEffect: false);
            var result = targetMethod.Invoke(_target, args);
            _owner.OnCall(targetMethod.Name, afterEffect: true);
            return result;
        }
    }
}
