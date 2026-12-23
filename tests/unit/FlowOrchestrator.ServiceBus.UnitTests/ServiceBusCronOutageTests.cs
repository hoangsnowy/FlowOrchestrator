using System.Reflection;
using Azure.Messaging.ServiceBus;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace FlowOrchestrator.ServiceBus.UnitTests;

/// <summary>The cron path during failures: a lost answer of the store, a replica that cannot reach the broker, and a delayed run during a rolling deployment.</summary>
public sealed class ServiceBusCronOutageTests
{
    private readonly ManualClock _clock = new(At(12, 15, 30));
    private readonly FakeServiceBusEntity _queue;
    private readonly CronFlow _flow = new();
    private readonly List<DateTimeOffset> _fires = [];

    /// <summary>Creates the cron queue.</summary>
    public ServiceBusCronOutageTests() => _queue = new FakeServiceBusEntity(_clock, TimeSpan.FromMinutes(10));

    private string JobId => RecurringTriggerJobId.Create(_flow.Id, "tick");

    /// <summary>One call, one time: the idempotency key of the 12:16 run was stored, but the database's answer did not arrive.</summary>
    [Theory]
    [InlineData(nameof(IFlowRunControlStore.TryRegisterIdempotencyKeyAsync), 0)]
    [InlineData(nameof(IFlowRunControlStore.ConfigureRunAsync), 3)]
    public async Task StoreFailsWhileTheRunIsBeingStarted_TheRunOfThatMinuteStillStarts(string from, int moreFailures)
    {
        // Arrange - the real engine and the real adapter over an in-memory store.
        var store = new InMemoryFlowRunStore { Clock = _clock };
        var steps = Substitute.For<IStepDispatcher>();
        var control = ControlProxy.Create(store, from, 1 + moreFailures);
        var flows = new FlowRegistry([_flow]);
        var engine = new FlowOrchestratorEngine(
            steps, new FlowGraphPlanner(), Substitute.For<IStepExecutor>(), Substitute.For<IFlowStore>(), store, new InMemoryOutputsRepository(),
            Substitute.For<IExecutionContextAccessor>(), flows, [store], [control], new FlowRunControlOptions(),
            new FlowObservabilityOptions { EnableOpenTelemetry = false }, new FlowOrchestratorTelemetry(), NullLogger<FlowOrchestratorEngine>.Instance,
            NoopFlowEventNotifier.Instance);
        var replica = await StartReplicaAsync(new ServiceBusFlowOrchestrator(engine, flows));

        // Act - the tick is delivered until it is settled, delayed copies included; the 12:17 tick stays in the queue.
        await RunUntilAsync(At(12, 16, 50), replica);

        // Assert
        Assert.Empty(_queue.DeadLettered);
        var dispatched = steps.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IStepDispatcher.EnqueueStepAsync));
        Assert.True(dispatched == 1, $"first step dispatched {dispatched} times; the tick is settled and only {_queue.Count} message(s) are left");
    }

    /// <summary>
    /// Replica B cannot reach the broker while it starts. The schedule is alive on replica A; B then receives its next tick.
    /// </summary>
    [Fact]
    public async Task ReplicaStartsWhileTheBrokerIsUnreachable_DoesNotDropTheTicksOfTheLiveSchedule()
    {
        // Arrange - the chain has been running for a while.
        var a = await StartReplicaAsync(new Runner(_clock, _fires));
        await RunUntilAsync(At(12, 18, 30), a);
        _queue.OnSend = _ => throw new ServiceBusException("unreachable", ServiceBusFailureReason.ServiceCommunicationProblem);
        _queue.OnPeek = () => throw new ServiceBusException("unreachable", ServiceBusFailureReason.ServiceCommunicationProblem);
        var b = await StartReplicaAsync(new Runner(_clock, _fires));
        _queue.OnSend = null;
        _queue.OnPeek = null;

        // Act
        await RunUntilAsync(At(12, 21, 30), b);

        // Assert
        Assert.Equal("12:16,12:17,12:18,12:19,12:20,12:21", string.Join(",", _fires.Select(f => f.ToString("HH:mm"))));
    }

    /// <summary>
    /// The new replica fires the tick, the store fails for a moment, and the delayed copy of the run reaches the old replica,
    /// which does not know the schedule yet.
    /// </summary>
    [Fact]
    public async Task DelayedRunOfANewSchedule_ReachesTheOldReplica_IsHandedBack()
    {
        // Arrange
        var failing = new Runner(_clock, _fires) { Failures = 3 };
        var newReplica = await StartReplicaAsync(failing);
        var oldReplica = await StartReplicaAsync(failing, knowsTrigger: false);
        await RunUntilAsync(At(12, 16, 10), newReplica);
        Assert.Empty(_fires);

        // Act - the copy is due at 12:16:15 and lands on the old replica first; everything later on the new one.
        await RunUntilAsync(At(12, 16, 16), oldReplica);
        await RunUntilAsync(At(12, 16, 59), newReplica);

        // Assert
        Assert.Single(_fires);
    }

    private static DateTimeOffset At(int hour, int minute, int second = 0) => new(2026, 11, 24, hour, minute, second, TimeSpan.Zero);

    private async Task<ServiceBusCronProcessorHostedService> StartReplicaAsync(IServiceBusFlowRunner runner, bool knowsTrigger = true)
    {
        var client = _queue.CreateClient();
        var hub = new ServiceBusRecurringTriggerHub(client, new ServiceBusRuntimeOptions(), NullLogger<ServiceBusRecurringTriggerHub>.Instance, _clock);
        var flows = new FlowRegistry([knowsTrigger ? _flow : new CronFlow { Manifest = new FlowManifest { Steps = _flow.Manifest.Steps } }]);
        var flowStore = Substitute.For<IFlowStore>();
        flowStore.GetByIdAsync(_flow.Id).Returns(new FlowDefinitionRecord { Id = _flow.Id, IsEnabled = true });
        var state = new InMemoryFlowScheduleStateStore();
        var options = new FlowSchedulerOptions { PersistOverrides = true };
        var services = new ServiceCollection()
            .AddSingleton(runner).AddSingleton(flows).AddSingleton(flowStore).AddSingleton<IFlowScheduleStateStore>(state).AddSingleton(options)
            .BuildServiceProvider();
        await new RecurringTriggerSync(flows, hub, state, options).SyncTriggersAsync(_flow.Id, isEnabled: true);
        await hub.CompleteStartupAsync();
        return new ServiceBusCronProcessorHostedService(
            client, new ServiceBusRuntimeOptions(), hub, services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ServiceBusCronProcessorHostedService>.Instance, _clock);
    }

    private async Task RunUntilAsync(DateTimeOffset until, ServiceBusCronProcessorHostedService replica)
    {
        while (_queue.TryReceive(until, out var message, out var due))
        {
            if (_clock.Now < due.AddMilliseconds(200))
            {
                _clock.Now = due.AddMilliseconds(200);
            }

            var onMessage = typeof(ServiceBusCronProcessorHostedService).GetMethod("OnMessageAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)onMessage.Invoke(replica, [new ProcessMessageEventArgs(message, _queue.CreateReceiver(), CancellationToken.None)])!;
        }

        _clock.Now = until;
    }

    private sealed class Runner(TimeProvider clock, List<DateTimeOffset> fires) : IServiceBusFlowRunner
    {
        public int Failures { get; set; }

        public ValueTask RunStepAsync(StepEnvelope envelope, ServiceBusReceivedMessage message, CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask TriggerByScheduleAsync(Guid flowId, string triggerKey, string messageId, CancellationToken ct)
        {
            if (Failures > 0)
            {
                Failures--;
                throw new TimeoutException("The store is failing over.");
            }

            fires.Add(clock.GetUtcNow());
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CronFlow : IFlowDefinition
    {
        public Guid Id { get; } = Guid.Parse("5f0e0000-0000-4000-8002-0000000000ad");
        public string Version => "1.0";
        public FlowManifest Manifest { get; set; } = new()
        {
            Triggers =
            {
                ["tick"] = new TriggerMetadata { Type = TriggerType.Cron, Inputs = new Dictionary<string, object?> { ["cronExpression"] = "* * * * *" } },
            },
            Steps = new StepCollection { ["a"] = new StepMetadata { Type = "Work" } },
        };
    }

    /// <summary>A control store whose calls fail after they took effect: <c>count</c> calls in a row, beginning with one method.</summary>
    private class ControlProxy : DispatchProxy
    {
        private IFlowRunControlStore _inner = null!;
        private string _from = null!;
        private int _left;
        private bool _started;

        public static IFlowRunControlStore Create(IFlowRunControlStore inner, string from, int count)
        {
            var proxy = Create<IFlowRunControlStore, ControlProxy>();
            var self = (ControlProxy)(object)proxy;
            (self._inner, self._from, self._left) = (inner, from, count);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            _started |= targetMethod!.Name == _from;
            var fails = _started && _left > 0;
            if (fails && targetMethod.Name != _from)
            {
                _left--;
                throw new TimeoutException($"{targetMethod.Name}: the store is failing over.");
            }

            var result = targetMethod.Invoke(_inner, args);
            if (fails)
            {
                _left--;
                throw new TimeoutException($"{targetMethod.Name}: the answer was lost.");
            }

            return result;
        }
    }
}
