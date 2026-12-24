using System.Reflection;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Hosting;
using FlowOrchestrator.Core.Hosting.Internal;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;
using CoreExecutionContext = FlowOrchestrator.Core.Execution.ExecutionContext;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>The periodic sweeps during a rolling deploy, and the start of a scheduled run while the store fails.</summary>
public sealed class RollingDeploySweepAndScheduledTriggerTests
{
    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000bb");

    private static StepMetadata WorkWith(object? input, params string[] after)
    {
        var step = Work(after);
        step.Inputs = new Dictionary<string, object?> { ["amount"] = input };
        return step;
    }

    /// <summary>The replica that runs the older version sweeps first; the step then runs on the newer replica.</summary>
    [Theory]
    [InlineData("unsent dispatch")]
    [InlineData("expired lease")]
    public async Task OldReplicaSweepsAStepOnlyTheNewVersionHas_TheStepStillGetsItsInputs(string sweep)
    {
        // Arrange - v2 adds step b with an input; b's message was lost, or the worker running it died.
        var v1 = Flow(FlowId, "1", new StepCollection { ["a"] = Work() });
        var v2 = Flow(FlowId, "2", new StepCollection { ["a"] = Work(), ["b"] = WorkWith(42, "a") });
        var rig = new Rig();
        var oldEngine = await rig.StartAsync(v1);
        var newEngine = await rig.StartAsync(v2);
        var runId = await rig.TriggerAsync(newEngine, v2);
        await rig.RunNextAsync(newEngine, v2);
        Assert.Equal("b", Assert.Single(rig.Queue).Key);
        rig.Queue.Clear();
        if (sweep == "unsent dispatch")
        {
            await rig.Store.ReleaseDispatchAsync(runId, "b");
            Assert.True(await rig.Store.TryRecordDispatchAsync(runId, "b"));
        }
        else
        {
            Assert.NotNull(await rig.Store.TryAcquireStepLeaseAsync(runId, "b", "dead-worker", TimeSpan.FromMinutes(1)));
            await rig.Store.RecordStepStartAsync(runId, "b", "Work", null, null);
        }

        rig.Clock.Now += TimeSpan.FromHours(1);

        // Act - the old replica's sweep delivers it; the old replica hands it back; the new one runs it.
        var oldFlows = new FlowRegistry([v1]);
        var delivered = sweep == "unsent dispatch"
            ? await new UnsentDispatchRecoverer(rig.Store, oldFlows, rig.Dispatcher, rig.Outputs, NullLogger.Instance).RecoverAsync(TimeSpan.FromMinutes(1), CancellationToken.None)
            : await new ExpiredStepLeaseRecoverer(rig.Store, oldFlows, rig.Dispatcher, rig.Outputs, NullLogger.Instance).RecoverAsync(TimeSpan.FromMinutes(1), CancellationToken.None);
        if (delivered > 0)
        {
            await rig.RunNextAsync(oldEngine, v1);
            await rig.RunNextAsync(newEngine, v2);
        }

        // Assert - when it ran, it ran with the inputs of the manifest.
        Assert.All(rig.Executed.Where(e => e.Key == "b"), e => Assert.Equal(42, e.Inputs.TryGetValue("amount", out var v) ? v : "missing"));
    }

    /// <summary>The store fails for a moment right after the key was reserved, and the message is delivered again.</summary>
    [Fact]
    public async Task StoreGoesAwayRightAfterTheKeyWasReserved_TheRedeliveredTickStillStartsARun()
    {
        // Arrange
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Work() });
        var rig = new Rig();
        var engine = await rig.StartAsync(flow);
        rig.OutageAfter = nameof(IFlowRunControlStore.TryRegisterIdempotencyKeyAsync);
        await Assert.ThrowsAsync<TimeoutException>(() => rig.TriggerWithKeyAsync(engine, flow));

        // Act - the store is back at the first delayed delivery, 15 s later, but the reservation of the dead run holds for 30 s.
        rig.OutageAfter = null;
        rig.Down = false;
        rig.Clock.Now += TimeSpan.FromSeconds(15);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.TriggerWithKeyAsync(engine, flow));
        rig.Clock.Now += TimeSpan.FromSeconds(30);
        var result = await rig.TriggerWithKeyAsync(engine, flow);
        await rig.DrainAsync(engine, flow);

        // Assert
        Assert.True(rig.Executed.Count == 1, $"answer {result}; the scheduled run executed {rig.Executed.Count} steps");
    }

    /// <summary>One single failed call: the key was stored, but the answer was lost.</summary>
    [Fact]
    public async Task AnswerOfTheKeyReservationIsLost_TheRedeliveredTickStillStartsARun()
    {
        // Arrange
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Work() });
        var rig = new Rig();
        var engine = await rig.StartAsync(flow);
        rig.FailOnceAfterEffect = nameof(IFlowRunControlStore.TryRegisterIdempotencyKeyAsync);
        await Assert.ThrowsAsync<TimeoutException>(() => rig.TriggerWithKeyAsync(engine, flow));

        // Act - Service Bus delivers an abandoned message again at once: too early to tell a dead run from one being started.
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.TriggerWithKeyAsync(engine, flow));
        rig.Clock.Now += TimeSpan.FromSeconds(45);
        var result = await rig.TriggerWithKeyAsync(engine, flow);
        await rig.DrainAsync(engine, flow);

        // Assert
        Assert.True(rig.Executed.Count == 1, $"answer {result}; the scheduled run executed {rig.Executed.Count} steps");
    }

    /// <summary>The run has started its first step: a tick that is delivered again is done.</summary>
    [Fact]
    public async Task TickOfARunThatHasStarted_IsADuplicate()
    {
        // Arrange
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Work() });
        var rig = new Rig();
        var engine = await rig.StartAsync(flow);
        var first = (FlowTriggerResult)(await rig.TriggerWithKeyAsync(engine, flow))!;

        // Act - before and after the step ran.
        var dispatched = (FlowTriggerResult)(await rig.TriggerWithKeyAsync(engine, flow))!;
        await rig.DrainAsync(engine, flow);
        var finished = (FlowTriggerResult)(await rig.TriggerWithKeyAsync(engine, flow))!;

        // Assert
        Assert.Equal((first.RunId, true), (dispatched.RunId, dispatched.Duplicate));
        Assert.Equal((first.RunId, true), (finished.RunId, finished.Duplicate));
        Assert.Single(rig.Executed);
    }

    private sealed class Rig
    {
        private readonly FlowRunControlOptions _options = new();
        private readonly StepLeaseKeeper _keeper;
        private readonly IFlowRunStore _runStore;
        private readonly IFlowRunRuntimeStore _runtimeStore;
        private readonly IFlowRunControlStore _controlStore;

        public Rig()
        {
            _keeper = new StepLeaseKeeper(_options);
            Store.Clock = Clock;
            _runStore = Faults.Wrap<IFlowRunStore>(Store, this);
            _runtimeStore = Faults.Wrap<IFlowRunRuntimeStore>(Store, this);
            _controlStore = Faults.Wrap<IFlowRunControlStore>(Store, this);
            Dispatcher = new QueueDispatcher(Queue);
        }

        public Clock Clock { get; } = new();
        public InMemoryFlowRunStore Store { get; } = new();
        public InMemoryFlowStore FlowStore { get; } = new();
        public InMemoryOutputsRepository Outputs { get; } = new();
        public List<IStepInstance> Queue { get; } = [];
        public List<(string Key, IDictionary<string, object?> Inputs)> Executed { get; } = [];
        public IStepDispatcher Dispatcher { get; }

        /// <summary>The store is down from the moment this call returned.</summary>
        public string? OutageAfter { get; set; }

        public bool Down { get; set; }

        /// <summary>This call takes effect, then fails, once.</summary>
        public string? FailOnceAfterEffect { get; set; }

        public async Task<FlowOrchestratorEngine> StartAsync(IFlowDefinition flow)
        {
            var registry = new FlowRegistry([flow]);
            await new FlowSyncHostedService(registry, FlowStore, Substitute.For<IRecurringTriggerSync>(), new FlowGraphPlanner(), NullLogger<FlowSyncHostedService>.Instance)
                .StartAsync(CancellationToken.None);
            return new FlowOrchestratorEngine(
                Dispatcher, new FlowGraphPlanner(), new DefaultStepExecutor([new Handler(this)], Substitute.For<IServiceProvider>(), Outputs, _runStore),
                FlowStore, _runStore, Outputs, Substitute.For<IExecutionContextAccessor>(), registry, [_runtimeStore], [_controlStore], _options,
                new FlowObservabilityOptions { EnableOpenTelemetry = false }, new FlowOrchestratorTelemetry(), NullLogger<FlowOrchestratorEngine>.Instance,
                NoopFlowEventNotifier.Instance, leaseKeeper: _keeper);
        }

        public async Task<Guid> TriggerAsync(FlowOrchestratorEngine engine, IFlowDefinition flow)
        {
            var runId = Guid.NewGuid();
            await engine.TriggerAsync(new TriggerContext { RunId = runId, Flow = flow, Trigger = new Trigger("manual", "Manual", null) });
            return runId;
        }

        public async Task<object?> TriggerWithKeyAsync(FlowOrchestratorEngine engine, IFlowDefinition flow)
            => await engine.TriggerAsync(new TriggerContext
            {
                RunId = Guid.NewGuid(),
                Flow = flow,
                Trigger = new Trigger("tick", "Cron", null, new Dictionary<string, string> { ["Idempotency-Key"] = "tick-12:00" })
            });

        public async Task RunNextAsync(FlowOrchestratorEngine engine, IFlowDefinition flow)
        {
            var step = Queue[0];
            Queue.RemoveAt(0);
            await engine.RunStepAsync(new CoreExecutionContext { RunId = step.RunId }, flow, step);
        }

        public async Task DrainAsync(FlowOrchestratorEngine engine, IFlowDefinition flow)
        {
            while (Queue.Count > 0)
            {
                await RunNextAsync(engine, flow);
            }
        }

        private sealed class Handler(Rig owner) : IStepHandlerMetadata
        {
            public string Type => "Work";

            public ValueTask<IStepResult> ExecuteAsync(IServiceProvider sp, IExecutionContext ctx, IFlowDefinition flow, IStepInstance step)
            {
                owner.Executed.Add((step.Key, new Dictionary<string, object?>(step.Inputs)));
                return new ValueTask<IStepResult>(new StepResult { Key = step.Key, Status = StepStatus.Succeeded });
            }
        }

        private sealed class QueueDispatcher(List<IStepInstance> queue) : IStepDispatcher
        {
            public ValueTask<string?> EnqueueStepAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step, CancellationToken ct = default)
            {
                queue.Add(step);
                return new ValueTask<string?>("job");
            }

            public ValueTask<string?> ScheduleStepAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step, TimeSpan delay, CancellationToken ct = default)
                => EnqueueStepAsync(context, flow, step, ct);
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Fails store calls as the rig says.</summary>
    private class Faults : DispatchProxy
    {
        private object _target = null!;
        private Rig _owner = null!;

        internal static T Wrap<T>(T target, Rig owner)
            where T : class
        {
            var proxy = Create<T, Faults>();
            ((Faults)(object)proxy)._target = target;
            ((Faults)(object)proxy)._owner = owner;
            return proxy;
        }

        /// <inheritdoc/>
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod!.Name;
            if (_owner.Down)
            {
                throw new TimeoutException($"{name}: the store is down.");
            }

            var result = targetMethod.Invoke(_target, args);
            if (_owner.FailOnceAfterEffect == name)
            {
                _owner.FailOnceAfterEffect = null;
                throw new TimeoutException($"{name} timed out.");
            }

            _owner.Down |= _owner.OutageAfter == name;
            return result;
        }
    }
}
