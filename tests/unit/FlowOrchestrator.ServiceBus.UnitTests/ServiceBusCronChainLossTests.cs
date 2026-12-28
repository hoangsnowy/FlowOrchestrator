using System.Reflection;
using Azure.Messaging.ServiceBus;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace FlowOrchestrator.ServiceBus.UnitTests;

/// <summary>
/// Ways a Service Bus cron schedule could stop for good: a replica that starts while a tick is in progress, a replica of an
/// older deployment that does not know the flow, an edit undone on another replica, two chains meeting on one instant, and a
/// first tick that could not be sent.
/// </summary>
/// <remarks>
/// Replayed against <see cref="FakeServiceBusEntity"/>, which locks, redelivers, peeks and discards duplicates as the broker
/// does. A schedule that stopped is silent: the dashboard still lists the job with a next execution.
/// </remarks>
public sealed class ServiceBusCronChainLossTests
{
    private const string EveryMinute = "* * * * *";
    private const string EveryTwoMinutes = "*/2 * * * *";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly ManualClock _clock = new(At(12, 15, 30));
    private readonly FakeServiceBusEntity _queue;
    private readonly ServiceBusClient _client;
    private readonly Guid _flowId = Guid.Parse("5f0e0000-0000-4000-8002-000000000004");
    private readonly List<DateTimeOffset> _fires = [];
    private readonly Runner _runner;

    /// <summary>Creates the cron queue with the duplicate-detection window the runtime configures.</summary>
    public ServiceBusCronChainLossTests()
    {
        _queue = new FakeServiceBusEntity(_clock, new ServiceBusRuntimeOptions().DuplicateDetectionWindow);
        _client = _queue.CreateClient();
        _runner = new Runner(_clock, _fires);
    }

    private string JobId => RecurringTriggerJobId.Create(_flowId, "tick");

    [Fact]
    public async Task ReplicaStartsWhileAnotherOneIsFiringATick_ScheduleKeepsFiring()
    {
        // Arrange - replica A has scheduled the 12:17 tick and is still starting the run of the 12:16 tick.
        var a = await StartReplicaAsync();
        var (starting, release) = _runner.BlockNextTrigger();
        var tick = DeliverNextAsync(a, At(12, 16));
        await starting.WaitAsync(Timeout, TestContext.Current.CancellationToken);

        // Act - replica B starts at that moment; then A finishes its tick.
        var b = await StartReplicaAsync();
        release.SetResult();
        await tick.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        await RunUntilAsync(At(12, 19, 30), a, b);

        // Assert
        Assert.Equal("12:16,12:17,12:18,12:19", FiredMinutes());
    }

    [Fact]
    public async Task ReplicaKilledWhileFiringATick_ScheduleKeepsFiringAfterTheRestart()
    {
        // Arrange - the process dies after it scheduled the 12:17 tick and before it completed the 12:16 one.
        var killed = await StartReplicaAsync();
        var (starting, _) = _runner.BlockNextTrigger();
        _ = DeliverNextAsync(killed, At(12, 16));
        await starting.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        _queue.ExpireLocks();

        // Act
        _clock.Now = At(12, 16, 20);
        var restarted = await StartReplicaAsync();
        await RunUntilAsync(At(12, 19, 30), restarted);

        // Assert
        Assert.Contains("12:17,12:18,12:19", FiredMinutes());
    }

    [Fact]
    public async Task NewFlowDeployedWhileAnOldReplicaStillRuns_ItsScheduleSurvivesATickTheOldReplicaReceives()
    {
        // Arrange - a rolling deployment: only the new replica knows the flow.
        var oldReplica = await StartReplicaAsync(knowsFlow: false);
        var newReplica = await StartReplicaAsync();

        // Act - the first tick lands on the old replica, which is then shut down.
        await DeliverNextAsync(oldReplica, At(12, 16));
        await RunUntilAsync(At(12, 19, 30), newReplica);

        // Assert
        Assert.Contains("12:17,12:18,12:19", FiredMinutes());
    }

    [Fact]
    public async Task CronChangedAndChangedBack_OnTwoReplicas_ScheduleKeepsFiring()
    {
        // Arrange - overrides are persisted (the default); a load balancer spreads the dashboard's requests over the replicas.
        var state = new InMemoryFlowScheduleStateStore();
        var a = await StartReplicaAsync(state: state);
        var b = await StartReplicaAsync(state: state);

        // Act - A gets the edit, B gets the revert before it has seen a tick of the edited schedule.
        _clock.Now = At(12, 15, 35);
        await PutCronAsync(a, state, EveryTwoMinutes);
        _clock.Now = At(12, 15, 50);
        await PutCronAsync(b, state, EveryMinute);
        await RunUntilAsync(At(12, 19, 30), a, b);

        // Assert
        Assert.EndsWith("12:17,12:18,12:19", FiredMinutes());
    }

    [Fact]
    public async Task CronChangedOnAnotherReplica_FirstTicksOfBothChainsFallOnTheSameMinute_ScheduleKeepsFiring()
    {
        // Arrange - overrides are not persisted, so the replicas learn of the change from the ticks alone.
        var a = await StartReplicaAsync(persistOverrides: false);
        var b = await StartReplicaAsync(persistOverrides: false);
        await RunUntilAsync(At(12, 17, 10), a);

        // Act - the edit lands on B at 12:17:10; A then receives the 12:18 tick of the old chain and that of the new one.
        b.Hub.RegisterOrUpdate(JobId, _flowId, "tick", EveryTwoMinutes);
        await RunUntilAsync(At(12, 18), a);
        await RunUntilAsync(At(12, 24, 30), a, b);

        // Assert
        Assert.EndsWith("12:20,12:22,12:24", FiredMinutes());
    }

    [Fact]
    public async Task TwoReplicasSeedAroundAMinuteBoundary_ScheduleKeepsFiring()
    {
        // Arrange - both looked at the empty queue before either had seeded, one just before 12:16 and one just after.
        var peeked = _queue.CreateClientThatPeeksNothing();
        _clock.Now = At(12, 15, 59);
        var a = await StartReplicaAsync(client: peeked);
        _clock.Now = At(12, 16, 0).AddMilliseconds(50);
        var b = await StartReplicaAsync(client: peeked);

        // Act - A receives the ticks of 12:16 and 12:17, then both consume.
        await RunUntilAsync(At(12, 17), a);
        await RunUntilAsync(At(12, 20, 30), a, b);

        // Assert
        Assert.EndsWith("12:18,12:19,12:20", FiredMinutes());
    }

    [Fact]
    public async Task FirstTickCouldNotBeSent_RegisteringTheJobAgainSchedulesIt()
    {
        // Arrange - the broker is unreachable while the host starts.
        _queue.OnSend = _ => throw new ServiceBusException("broker unreachable", ServiceBusFailureReason.ServiceCommunicationProblem);
        var replica = await StartReplicaAsync();
        _queue.OnSend = null;

        // Act - the next sync, or an operator saving the schedule again on the dashboard.
        replica.Hub.RegisterOrUpdate(JobId, _flowId, "tick", EveryMinute);
        await RunUntilAsync(At(12, 17, 30), replica);

        // Assert
        Assert.Equal("12:16,12:17", FiredMinutes());
    }

    [Fact]
    public async Task CronEditCouldNotBeSent_SavingItAgainSchedulesIt()
    {
        // Arrange - a running schedule; the send of the new chain's first tick fails.
        var state = new InMemoryFlowScheduleStateStore();
        var replica = await StartReplicaAsync(state: state);
        await RunUntilAsync(At(12, 16, 30), replica);
        _queue.OnSend = _ => throw new ServiceBusException("throttled", ServiceBusFailureReason.ServiceBusy);
        await PutCronAsync(replica, state, EveryTwoMinutes);
        _queue.OnSend = null;

        // Act
        await PutCronAsync(replica, state, EveryTwoMinutes);
        await RunUntilAsync(At(12, 20, 30), replica);

        // Assert
        Assert.Equal("12:16,12:18,12:20", FiredMinutes());
    }

    [Fact]
    public async Task PausedSchedule_OneFailedReadOfItsState_DoesNotFireIt()
    {
        // Arrange - paused, and the mute has already been seen here once.
        var state = new FlakyScheduleStateStore();
        await state.SaveAsync(new FlowScheduleState { JobId = JobId, FlowId = _flowId, TriggerKey = "tick" });
        var replica = await StartReplicaAsync(state: state);
        await state.SaveAsync(new FlowScheduleState { JobId = JobId, FlowId = _flowId, TriggerKey = "tick", IsPaused = true });
        await RunUntilAsync(At(12, 16, 30), replica);

        // Act - the store times out once.
        state.FailNextRead = true;
        await RunUntilAsync(At(12, 17, 30), replica);

        // Assert
        Assert.Empty(_fires);
    }

    [Fact]
    public async Task PausedJob_ItsStateCannotBeRead_KeepsItsChain()
    {
        // Arrange
        var state = new FlakyScheduleStateStore();
        await state.SaveAsync(new FlowScheduleState { JobId = JobId, FlowId = _flowId, TriggerKey = "tick", IsPaused = true });
        var replica = await StartReplicaAsync(state: state);
        replica.Hub.RegisterOrUpdate(JobId, _flowId, "tick", EveryMinute);
        await RunUntilAsync(At(12, 16, 30), replica);
        state.FailNextRead = true;
        await RunUntilAsync(At(12, 17, 30), replica);

        // Act - resumed.
        await state.SaveAsync(new FlowScheduleState { JobId = JobId, FlowId = _flowId, TriggerKey = "tick" });
        await RunUntilAsync(At(12, 19, 30), replica);

        // Assert
        Assert.Equal("12:18,12:19", FiredMinutes());
    }

    [Fact]
    public async Task TickIsLostFromTheQueue_TwoChecksLater_TheScheduleFiresAgain()
    {
        // Arrange - whatever the cause, no message is left to continue the schedule.
        var replica = await StartReplicaAsync();
        await RunUntilAsync(At(12, 16, 30), replica);
        _queue.Purge();

        // Act
        await replica.Consumer.CheckChainsAsync();
        var afterOneCheck = _queue.Count;
        await replica.Consumer.CheckChainsAsync();
        await RunUntilAsync(At(12, 18, 30), replica);

        // Assert - one empty look can be the moment between a cancelled tick and its replacement.
        Assert.Equal(0, afterOneCheck);
        Assert.Equal("12:16,12:17,12:18", FiredMinutes());
    }

    [Fact]
    public async Task TickIsLostFromTheQueue_TwoReplicasBringItBack_EachMinuteFiresOnOneChain()
    {
        // Arrange
        var a = await StartReplicaAsync();
        var b = await StartReplicaAsync();
        await RunUntilAsync(At(12, 16, 30), a, b);
        _queue.Purge();

        // Act
        foreach (var replica in new[] { a, b, a, b })
        {
            await replica.Consumer.CheckChainsAsync();
        }

        await RunUntilAsync(At(12, 20, 30), a, b);

        // Assert
        Assert.EndsWith("12:18,12:19,12:20", FiredMinutes());
        Assert.Equal(1, _queue.Count);
    }

    [Fact]
    public async Task HealthySchedule_Checks_AddNoTick()
    {
        // Arrange - a tick waits, and later one is being fired on another replica.
        var a = await StartReplicaAsync();
        var b = await StartReplicaAsync();

        // Act
        await a.Consumer.CheckChainsAsync();
        await a.Consumer.CheckChainsAsync();
        var whileWaiting = _queue.Count;
        var (starting, release) = _runner.BlockNextTrigger();
        var tick = DeliverNextAsync(b, At(12, 16));
        await starting.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        await a.Consumer.CheckChainsAsync();
        await a.Consumer.CheckChainsAsync();
        release.SetResult();
        await tick.WaitAsync(Timeout, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, whileWaiting);
        Assert.Equal(1, _queue.Count);
    }

    [Fact]
    public async Task QueueCannotBeRead_Checks_AddNoTick()
    {
        // Arrange - the peek fails, which looks like an empty queue.
        var replica = await StartReplicaAsync();
        _queue.OnPeek = () => throw new ServiceBusException("throttled", ServiceBusFailureReason.ServiceBusy);

        // Act - the periodic check, and an operator saving the schedule unchanged.
        await replica.Consumer.CheckChainsAsync();
        await replica.Consumer.CheckChainsAsync();
        replica.Hub.RegisterOrUpdate(JobId, _flowId, "tick", EveryMinute);

        // Assert
        Assert.Equal(1, _queue.Count);
    }

    [Fact]
    public async Task PauseStateIsNotShared_Checks_DoNotBringAScheduleBack()
    {
        // Arrange - paused on another replica, which ends the chain when the tick reaches it.
        var a = await StartReplicaAsync(persistOverrides: false);
        var b = await StartReplicaAsync(persistOverrides: false);
        b.Hub.Remove(JobId);
        await RunUntilAsync(At(12, 16, 30), b);

        // Act
        await a.Consumer.CheckChainsAsync();
        await a.Consumer.CheckChainsAsync();

        // Assert
        Assert.Equal(0, _queue.Count);
        Assert.Empty(_fires);
    }

    [Fact]
    public async Task TriggerRemovedFromTheFlow_ItsTickLeavesTheQueueInTheEnd_WithoutARun()
    {
        // Arrange - every replica runs the version without the trigger.
        var old = await StartReplicaAsync();
        var replica = await StartReplicaAsync(knowsFlow: false);

        // Act - three hours of redeliveries.
        await RunUntilAsync(At(15, 30), replica);

        // Assert
        Assert.NotNull(old);
        Assert.Empty(_fires);
        Assert.Equal(0, _queue.Count);
        Assert.Empty(_queue.DeadLettered);
    }

    [Fact]
    public async Task TriggerKeyTooLongForAMessageId_TheScheduleFires()
    {
        // Arrange - Service Bus allows 128 characters; the flow id, the instant and the chain take 85 of them.
        var key = new string('k', 100);
        var hub = new ServiceBusRecurringTriggerHub(_client, new ServiceBusRuntimeOptions(), NullLogger<ServiceBusRecurringTriggerHub>.Instance, _clock);

        // Act
        hub.RegisterOrUpdate(RecurringTriggerJobId.Create(_flowId, key), _flowId, key, EveryMinute);
        await hub.CompleteStartupAsync();

        // Assert
        Assert.True(_queue.TryReceive(At(12, 16), out var message, out _));
        Assert.InRange(message.MessageId.Length, 1, 128);
        Assert.Equal(key, message.Body.ToObjectFromJson<CronEnvelope>()!.TriggerKey);
    }

    private static DateTimeOffset At(int hour, int minute, int second = 0) => new(2026, 11, 24, hour, minute, second, TimeSpan.Zero);

    private string FiredMinutes() => string.Join(",", _fires.Select(f => f.ToString("HH:mm")));

    private async Task<Replica> StartReplicaAsync(
        bool knowsFlow = true, bool persistOverrides = true, IFlowScheduleStateStore? state = null, ServiceBusClient? client = null)
    {
        var hub = new ServiceBusRecurringTriggerHub(client ?? _client, new ServiceBusRuntimeOptions(), NullLogger<ServiceBusRecurringTriggerHub>.Instance, _clock);
        var flows = new FlowRegistry(knowsFlow ? [new CronFlow(_flowId)] : []);
        var flowStore = Substitute.For<IFlowStore>();
        flowStore.GetByIdAsync(_flowId).Returns(new FlowDefinitionRecord { Id = _flowId, IsEnabled = true });
        flowStore.GetAllAsync().Returns([new FlowDefinitionRecord { Id = _flowId, IsEnabled = true }]);
        state ??= new InMemoryFlowScheduleStateStore();
        var options = new FlowSchedulerOptions { PersistOverrides = persistOverrides };
        var services = new ServiceCollection()
            .AddSingleton<IServiceBusFlowRunner>(_runner)
            .AddSingleton(flows)
            .AddSingleton(flowStore)
            .AddSingleton(state)
            .AddSingleton(options)
            .BuildServiceProvider();

        // What FlowSyncHostedService and the consumer's start do.
        await new RecurringTriggerSync(flows, hub, state, options).SyncTriggersAsync(_flowId, isEnabled: true);
        await hub.CompleteStartupAsync();
        return new Replica(hub, new ServiceBusCronProcessorHostedService(
            _client,
            new ServiceBusRuntimeOptions(),
            hub,
            services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ServiceBusCronProcessorHostedService>.Instance,
            _clock));
    }

    /// <summary>The dashboard's cron edit: persist the override, then register on the replica that got the request.</summary>
    private async Task PutCronAsync(Replica replica, IFlowScheduleStateStore state, string cron)
    {
        await state.SaveAsync(new FlowScheduleState { JobId = JobId, FlowId = _flowId, TriggerKey = "tick", CronOverride = cron });
        replica.Hub.RegisterOrUpdate(JobId, _flowId, "tick", cron);
    }

    /// <summary>Delivers the next tick due by <paramref name="until"/> to <paramref name="replica"/>, 200 ms late.</summary>
    private Task DeliverNextAsync(Replica replica, DateTimeOffset until)
    {
        Assert.True(_queue.TryReceive(until, out var message, out var due), $"No tick due by {until:HH:mm:ss}.");
        if (_clock.Now < due.AddMilliseconds(200))
        {
            _clock.Now = due.AddMilliseconds(200);
        }

        return DeliverAsync(replica, message);
    }

    private async Task RunUntilAsync(DateTimeOffset until, params Replica[] replicas)
    {
        for (var next = 0; _queue.TryReceive(until, out var message, out var due); next++)
        {
            if (_clock.Now < due.AddMilliseconds(200))
            {
                _clock.Now = due.AddMilliseconds(200);
            }

            await DeliverAsync(replicas[next % replicas.Length], message);
        }

        _clock.Now = until;
    }

    private async Task DeliverAsync(Replica replica, ServiceBusReceivedMessage message)
    {
        var onMessage = typeof(ServiceBusCronProcessorHostedService).GetMethod("OnMessageAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)onMessage.Invoke(replica.Consumer, [new ProcessMessageEventArgs(message, _queue.CreateReceiver(), CancellationToken.None)])!;
    }

    private sealed record Replica(ServiceBusRecurringTriggerHub Hub, ServiceBusCronProcessorHostedService Consumer);

    /// <summary>Records the instant of every run; can hold one trigger back.</summary>
    private sealed class Runner(TimeProvider clock, List<DateTimeOffset> fires) : IServiceBusFlowRunner
    {
        private TaskCompletionSource? _starting;
        private TaskCompletionSource? _release;

        public (Task Starting, TaskCompletionSource Release) BlockNextTrigger()
        {
            _starting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return (_starting.Task, _release);
        }

        public ValueTask RunStepAsync(StepEnvelope envelope, ServiceBusReceivedMessage message, CancellationToken ct) => ValueTask.CompletedTask;

        public async ValueTask TriggerByScheduleAsync(Guid flowId, string triggerKey, string messageId, CancellationToken ct)
        {
            var at = clock.GetUtcNow();
            if (_starting is { } starting)
            {
                var release = _release!;
                _starting = _release = null;
                starting.SetResult();
                await release.Task;
            }

            fires.Add(at);
        }
    }

    private sealed class CronFlow(Guid id) : IFlowDefinition
    {
        public Guid Id { get; } = id;
        public string Version => "1.0";
        public FlowManifest Manifest { get; set; } = new()
        {
            Triggers =
            {
                ["tick"] = new TriggerMetadata
                {
                    Type = TriggerType.Cron,
                    Inputs = new Dictionary<string, object?> { ["cronExpression"] = EveryMinute },
                },
            },
        };
    }

    /// <summary>An in-memory state store whose next read can be made to time out.</summary>
    private sealed class FlakyScheduleStateStore : IFlowScheduleStateStore
    {
        private readonly InMemoryFlowScheduleStateStore _inner = new();

        public bool FailNextRead { get; set; }

        public Task<FlowScheduleState?> GetAsync(string jobId)
        {
            if (FailNextRead)
            {
                FailNextRead = false;
                throw new TimeoutException("The schedule state could not be read.");
            }

            return _inner.GetAsync(jobId);
        }

        public Task<IReadOnlyList<FlowScheduleState>> GetAllAsync() => _inner.GetAllAsync();

        public Task SaveAsync(FlowScheduleState state) => _inner.SaveAsync(state);

        public Task DeleteAsync(string jobId) => _inner.DeleteAsync(jobId);
    }
}
