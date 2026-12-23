using System.Reflection;
using Azure.Messaging.ServiceBus;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Hosting;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace FlowOrchestrator.ServiceBus.UnitTests;

/// <summary>
/// A store or broker failure in the middle of handling a Service Bus message, driven through the real processors, dispatcher
/// and engine: one cron tick must start one run, and a run must not wait for ever on a step whose message is gone.
/// </summary>
/// <remarks>
/// The entities redeliver an abandoned message at once and dead-letter it after ten deliveries, as Service Bus does with the
/// runtime's default <see cref="ServiceBusRuntimeOptions.MaxDeliveryCount"/>.
/// </remarks>
public sealed class ServiceBusRedeliveryRecoveryTests
{
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 11, 24, 12, 15, 30, TimeSpan.Zero));
    private readonly FakeServiceBusEntity _cron;
    private readonly FakeServiceBusEntity _steps;
    private readonly FailingStore _store = FailingStore.Create();
    private readonly InMemoryOutputsRepository _outputs = new();
    private readonly IFlowStore _flowStore = Substitute.For<IFlowStore>();
    private readonly TwoStepFlow _flow = new();
    private readonly FlowRegistry _flows;
    private readonly List<string> _executed = [];
    private readonly ServiceBusStepDispatcher _dispatcher;
    private readonly ServiceProvider _services;

    /// <summary>Wires the runtime over an in-memory store, a cron queue and a step subscription.</summary>
    public ServiceBusRedeliveryRecoveryTests()
    {
        _cron = new FakeServiceBusEntity(_clock, TimeSpan.FromMinutes(10));
        _steps = new FakeServiceBusEntity(_clock, TimeSpan.FromMinutes(10));
        _flows = new FlowRegistry([_flow]);
        _dispatcher = new ServiceBusStepDispatcher(_steps.CreateClient(), new ServiceBusRuntimeOptions());
        _services = new ServiceCollection()
            .AddTransient<IServiceBusFlowRunner>(_ => new ServiceBusFlowOrchestrator(CreateEngine(), _flows))
            .BuildServiceProvider();
    }

    [Fact]
    public async Task CronTick_StepTopicRejectsTheFirstSends_StartsOneRun()
    {
        // Arrange - the step topic is throttled for the first three attempts; the cron queue is not.
        var hub = CreateHub();
        var consumer = CreateCronConsumer(hub);
        var rejected = 0;
        _steps.OnSend = _ =>
        {
            if (rejected++ < 3)
            {
                throw new ServiceBusException("throttled", ServiceBusFailureReason.ServiceBusy);
            }
        };

        // Act
        await DrainCronAsync(consumer);
        _clock.Now = new DateTimeOffset(2026, 11, 24, 12, 16, 50, TimeSpan.Zero);
        await DrainCronAsync(consumer, _clock.Now);

        // Assert
        Assert.Equal(1, await CountRunsAsync());
    }

    [Fact]
    public async Task CronTick_CompletionFails_AndAnotherReplicaReceivesTheRedelivery_StartsOneRun()
    {
        // Arrange - A starts the run, then loses its connection before it can complete the tick.
        var a = CreateCronConsumer(CreateHub());
        var b = CreateCronConsumer(CreateHub());
        _cron.OnComplete = () => throw new ServiceBusException("connection lost", ServiceBusFailureReason.ServiceCommunicationProblem);
        await DeliverCronAsync(a);
        _cron.OnComplete = null;

        // Act
        await DeliverCronAsync(b);

        // Assert
        Assert.Equal(1, await CountRunsAsync());
    }

    [Fact]
    public async Task CronTick_StoreIsDownForTenDeliveries_ItsRunStillStartsOnceItIsBack()
    {
        // Arrange - the store fails over at 12:16. An abandoned message is redelivered at once, so ten deliveries take moments.
        var consumer = CreateCronConsumer(CreateHub());
        var down = true;
        _flowStore.GetByIdAsync(_flow.Id).Returns(_ => down ? throw new TimeoutException("The store is failing over.") : (FlowDefinitionRecord?)null);
        await DrainCronAsync(consumer);
        down = false;

        // Act - the broker's clock moves on; nothing but the 12:16 tick and its successor were ever sent.
        _clock.Now = new DateTimeOffset(2026, 11, 24, 12, 16, 50, TimeSpan.Zero);
        await DrainCronAsync(consumer, _clock.Now);

        // Assert
        Assert.Equal(1, await CountRunsAsync());
    }

    [Fact]
    public async Task TriggerPayloadLargerThanAServiceBusMessage_TheRunStarts()
    {
        // Arrange - 300 KB: below the dashboard's 1 MB webhook limit, above the 256 KB message limit of the Standard tier.
        _steps.OnSend = message =>
        {
            if (message.Body.ToMemory().Length > 256 * 1024)
            {
                throw new ServiceBusException("The message is too large.", ServiceBusFailureReason.MessageSizeExceeded);
            }
        };
        var context = new TriggerContext { RunId = Guid.NewGuid(), Flow = _flow, Trigger = new Trigger("manual", "Manual", new { blob = new string('x', 300 * 1024) }) };

        // Act
        var failure = await Record.ExceptionAsync(() => CreateEngine().TriggerAsync(context).AsTask());
        await DrainStepsAsync();

        // Assert
        Assert.Null(failure);
        Assert.Equal(["a", "b"], _executed);
    }

    [Fact]
    public async Task StepMessage_RedeliveredAfterTheStepSucceeded_IsDiscarded()
    {
        // Arrange - the lock is lost while the host is stopping: step "a" ran, its message could not be completed.
        var runId = await TriggerAsync();
        var lost = false;
        _steps.OnComplete = () =>
        {
            if (!lost)
            {
                lost = true;
                throw new ServiceBusException("lock lost", ServiceBusFailureReason.MessageLockLost);
            }
        };

        // Act
        await DrainStepsAsync();

        // Assert
        Assert.True(lost);
        Assert.Equal(["a", "b"], _executed);
        Assert.Empty(_steps.DeadLettered);
        Assert.Equal("Succeeded", (await _store.Inner.GetRunDetailAsync(runId))!.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StepMessage_StoreIsDownForTenDeliveries_TheStepStillRunsOnceItIsBack(bool failsAsCancellation)
    {
        // Arrange - the store fails over while the message of step "a" is delivered. Some drivers report a timeout as a cancellation.
        var runId = await TriggerAsync();
        _store.Failure = failsAsCancellation ? () => new TaskCanceledException("The command timed out.") : _store.Failure;
        _store.FailLeases = true;
        await DrainStepsAsync(includeScheduled: false);
        _store.FailLeases = false;

        // Act - everything that could bring the step back: both sweeps and a restart.
        await RecoverAsync();
        await DrainStepsAsync();

        // Assert
        Assert.Equal(["a", "b"], _executed);
        Assert.Equal("Succeeded", (await _store.Inner.GetRunDetailAsync(runId))!.Status);
    }

    [Fact]
    public async Task StepMessage_SendOfTheNextStepFailsOnce_TheRedeliverySendsIt()
    {
        // Arrange - step "a" succeeds, the send of step "b" is rejected once, and the message of "a" is delivered again.
        var runId = await TriggerAsync();
        var rejected = false;
        _steps.OnSend = message =>
        {
            if (!rejected && message.Subject == "b")
            {
                rejected = true;
                throw new ServiceBusException("throttled", ServiceBusFailureReason.ServiceBusy);
            }
        };

        // Act - no restart: the hosts are healthy.
        await DrainStepsAsync();
        await SweepAsync();
        await DrainStepsAsync();

        // Assert
        Assert.Equal(["a", "b"], _executed);
        Assert.Equal("Succeeded", (await _store.Inner.GetRunDetailAsync(runId))!.Status);
    }

    [Fact]
    public async Task StepMessage_StoreFailsWhileTheNextStepIsLookedUp_TheRedeliveryContinuesTheRun()
    {
        // Arrange - step "a" is recorded Succeeded, then the read of the statuses fails once.
        var runId = await TriggerAsync();
        _store.FailNextStatusRead = true;

        // Act - no restart: the hosts are healthy.
        await DrainStepsAsync();
        await SweepAsync();
        await DrainStepsAsync();

        // Assert
        Assert.False(_store.FailNextStatusRead);
        Assert.Equal(["a", "b"], _executed);
        Assert.Equal("Succeeded", (await _store.Inner.GetRunDetailAsync(runId))!.Status);
    }

    [Fact]
    public async Task CronTick_RunIsDelayedByAnOutage_AndTheScheduleIsPausedMeanwhile_StartsNoRun()
    {
        // Arrange - the pause is shared state; the run of the 12:16 tick waits for its delayed delivery.
        var state = new InMemoryFlowScheduleStateStore();
        var jobId = RecurringTriggerJobId.Create(_flow.Id, "tick");
        var hub = CreateHub();
        var consumer = CreateCronConsumer(hub, state);
        var down = true;
        _flowStore.GetByIdAsync(_flow.Id).Returns(_ => down ? throw new TimeoutException("The store is failing over.") : (FlowDefinitionRecord?)null);
        await DrainCronAsync(consumer);
        down = false;

        // Act
        await state.SaveAsync(new FlowScheduleState { JobId = jobId, FlowId = _flow.Id, TriggerKey = "tick", IsPaused = true });
        _clock.Now = new DateTimeOffset(2026, 11, 24, 12, 16, 50, TimeSpan.Zero);
        await DrainCronAsync(consumer, _clock.Now);

        // Assert - only the successor is left.
        Assert.Equal(0, await CountRunsAsync());
        Assert.Equal(1, _cron.Count);
    }

    [Fact]
    public async Task CronTick_SuccessorCannotBeSent_TheWholeTickComesBack_AndTheScheduleGoesOn()
    {
        // Arrange - the cron queue takes delayed copies but rejects the 12:17 tick for a while.
        var consumer = CreateCronConsumer(CreateHub());
        var rejects = true;
        _cron.OnSend = message =>
        {
            if (rejects && message.Body.ToObjectFromJson<CronEnvelope>()!.ScheduledFor.Minute == 17)
            {
                throw new ServiceBusException("throttled", ServiceBusFailureReason.ServiceBusy);
            }
        };
        await DrainCronAsync(consumer);
        rejects = false;

        // Act
        foreach (var second in new[] { 20, 80 })
        {
            _clock.Now = new DateTimeOffset(2026, 11, 24, 12, 16, 0, TimeSpan.Zero).AddSeconds(second);
            await DrainCronAsync(consumer, _clock.Now);
        }

        // Assert - the runs of 12:16 and 12:17, and the 12:18 tick.
        Assert.Equal(2, await CountRunsAsync());
        Assert.Equal(1, _cron.Count);
        Assert.Empty(_cron.DeadLettered);
    }

    [Fact]
    public async Task StepMessage_KeepsFailing_ComesBackLessAndLessOften_AndIsDeadLetteredInTheEnd()
    {
        // Arrange - a message no replica can handle, for as long as it lives.
        await TriggerAsync();
        _store.FailLeases = true;
        List<int> attempts = [];
        _steps.OnSend = message => attempts.Add((int)message.ApplicationProperties[DelayedRedelivery.AttemptProperty]);

        // Act
        await DrainStepsAsync(maxDeliveries: 200);

        // Assert
        Assert.Equal(Enumerable.Range(1, DelayedRedelivery.MaxDelayedDeliveries), attempts);
        Assert.Single(_steps.DeadLettered);
        Assert.Equal(0, _steps.Count);
    }

    [Fact]
    public async Task StepMessage_StoreAndTopicAreBothDown_IsAbandonedAsBefore()
    {
        // Arrange - the delayed copy cannot be sent, so the original must not be completed.
        await TriggerAsync();
        _store.FailLeases = true;
        _steps.OnSend = _ => throw new ServiceBusException("unreachable", ServiceBusFailureReason.ServiceCommunicationProblem);

        // Act
        await DrainStepsAsync(includeScheduled: false);

        // Assert
        Assert.Equal(10, Assert.Single(_steps.DeadLettered).DeliveryCount);
    }

    [Theory]
    [InlineData(1, 15)]
    [InlineData(2, 30)]
    [InlineData(5, 240)]
    [InlineData(6, 300)]
    [InlineData(30, 300)]
    public void DelayFor_DoublesUpToFiveMinutes(int attempt, int seconds)
    {
        // Arrange

        // Act
        var delay = DelayedRedelivery.DelayFor(attempt);

        // Assert
        Assert.Equal(TimeSpan.FromSeconds(seconds), delay);
    }

    private async Task<Guid> TriggerAsync()
    {
        var context = new TriggerContext { RunId = Guid.NewGuid(), Flow = _flow, Trigger = new Trigger("manual", "Manual", null) };
        await CreateEngine().TriggerAsync(context);
        return context.RunId;
    }

    private async Task<int> CountRunsAsync() => (await _store.Inner.GetActiveRunsAsync()).Count;

    private FlowOrchestratorEngine CreateEngine()
    {
        var executor = Substitute.For<IStepExecutor>();
        executor.ExecuteAsync(Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>())
            .Returns(call =>
            {
                var key = call.Arg<IStepInstance>().Key;
                _executed.Add(key);
                return new ValueTask<IStepResult>(new StepResult { Key = key, Status = StepStatus.Succeeded });
            });
        var options = new FlowRunControlOptions();
        return new FlowOrchestratorEngine(
            _dispatcher,
            new FlowGraphPlanner(),
            executor,
            _flowStore,
            _store.Inner,
            _outputs,
            Substitute.For<IExecutionContextAccessor>(),
            _flows,
            [_store.Runtime],
            [_store.Inner],
            options,
            new FlowObservabilityOptions { EnableOpenTelemetry = false },
            new FlowOrchestratorTelemetry(),
            NullLogger<FlowOrchestratorEngine>.Instance,
            NoopFlowEventNotifier.Instance,
            leaseKeeper: new StepLeaseKeeper(options));
    }

    private ServiceBusRecurringTriggerHub CreateHub()
    {
        var hub = new ServiceBusRecurringTriggerHub(_cron.CreateClient(), new ServiceBusRuntimeOptions(), NullLogger<ServiceBusRecurringTriggerHub>.Instance, _clock);
        hub.RegisterOrUpdate(RecurringTriggerJobId.Create(_flow.Id, "tick"), _flow.Id, "tick", "* * * * *");
        return hub;
    }

    private ServiceBusCronProcessorHostedService CreateCronConsumer(ServiceBusRecurringTriggerHub hub, IFlowScheduleStateStore? sharedState = null)
    {
        var services = sharedState is null
            ? _services
            : new ServiceCollection()
                .AddTransient<IServiceBusFlowRunner>(_ => new ServiceBusFlowOrchestrator(CreateEngine(), _flows))
                .AddSingleton(_flows)
                .AddSingleton(_flowStore)
                .AddSingleton(sharedState)
                .AddSingleton(new FlowSchedulerOptions { PersistOverrides = true })
                .BuildServiceProvider();
        return new ServiceBusCronProcessorHostedService(
            _cron.CreateClient(), new ServiceBusRuntimeOptions(), hub, services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ServiceBusCronProcessorHostedService>.Instance, _clock);
    }

    /// <summary>Delivers the 12:16 tick until it is settled.</summary>
    private async Task DrainCronAsync(ServiceBusCronProcessorHostedService consumer, DateTimeOffset? until = null)
    {
        while (_cron.TryReceive(until ?? new DateTimeOffset(2026, 11, 24, 12, 16, 0, TimeSpan.Zero), out var message, out _))
        {
            await InvokeAsync(consumer, message, _cron);
        }
    }

    private async Task DeliverCronAsync(ServiceBusCronProcessorHostedService consumer)
    {
        Assert.True(_cron.TryReceive(new DateTimeOffset(2026, 11, 24, 12, 16, 0, TimeSpan.Zero), out var message, out _));
        await InvokeAsync(consumer, message, _cron);
    }

    /// <summary>Delivers step messages until none is left; without <paramref name="includeScheduled"/>, only those already due.</summary>
    private async Task DrainStepsAsync(bool includeScheduled = true, int maxDeliveries = 100)
    {
        var processor = new ServiceBusFlowProcessorHostedService(
            _steps.CreateClient(),
            new ServiceBusRuntimeOptions(),
            new ServiceBusTopologyManager(
                Substitute.For<Azure.Messaging.ServiceBus.Administration.ServiceBusAdministrationClient>(), new ServiceBusRuntimeOptions(), NullLogger<ServiceBusTopologyManager>.Instance),
            _flows,
            _flowStore,
            _services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ServiceBusFlowProcessorHostedService>.Instance);
        for (var deliveries = 0; _steps.TryReceive(includeScheduled ? DateTimeOffset.MaxValue : _clock.Now, out var message, out _); deliveries++)
        {
            Assert.True(deliveries < maxDeliveries, "The messages keep coming back.");
            await InvokeAsync(processor, message, _steps);
        }
    }

    private async Task InvokeAsync(object service, ServiceBusReceivedMessage message, FakeServiceBusEntity entity)
    {
        _clock.Now = _clock.Now < new DateTimeOffset(2026, 11, 24, 12, 16, 0, TimeSpan.Zero) ? new DateTimeOffset(2026, 11, 24, 12, 16, 0, 200, TimeSpan.Zero) : _clock.Now;
        var onMessage = service.GetType().GetMethod("OnMessageAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)onMessage.Invoke(service, [new ProcessMessageEventArgs(message, entity.CreateReceiver(), CancellationToken.None)])!;
    }

    /// <summary>One pass of the two periodic sweeps, with every age limit already reached.</summary>
    private async Task SweepAsync()
    {
        await using var services = new ServiceCollection()
            .AddSingleton<IFlowRunStore>(_store.Inner)
            .AddSingleton<IFlowRunRuntimeStore>(_store.Inner)
            .AddSingleton(_flows)
            .AddSingleton<IStepDispatcher>(_dispatcher)
            .AddSingleton<IOutputsRepository>(_outputs)
            .BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        await new FlowUnsentDispatchRecoveryHostedService(scopes, new FlowRunControlOptions(), NullLogger<FlowUnsentDispatchRecoveryHostedService>.Instance)
            .SweepOnceAsync(TimeSpan.Zero, CancellationToken.None);
        await new FlowStepLeaseHostedService(scopes, new StepLeaseKeeper(new FlowRunControlOptions()), NullLogger<FlowStepLeaseHostedService>.Instance)
            .SweepOnceAsync(TimeSpan.Zero, CancellationToken.None);
    }

    /// <summary><see cref="SweepAsync"/>, then what a host restart does.</summary>
    private async Task RecoverAsync()
    {
        await SweepAsync();
        await new FlowRunRecoveryHostedService(
            _store.Inner, [_store.Inner], _flows, new FlowGraphPlanner(), _dispatcher, _outputs,
            NullLogger<FlowRunRecoveryHostedService>.Instance, new FlowRunControlOptions { OrphanedClaimTimeout = TimeSpan.FromTicks(1) })
            .StartAsync(CancellationToken.None);
    }

    private sealed class TwoStepFlow : IFlowDefinition
    {
        public Guid Id { get; } = Guid.Parse("5f0e0000-0000-4000-8002-000000000005");
        public string Version => "1.0";
        public FlowManifest Manifest { get; set; } = new()
        {
            Triggers =
            {
                ["tick"] = new TriggerMetadata { Type = TriggerType.Cron, Inputs = new Dictionary<string, object?> { ["cronExpression"] = "* * * * *" } },
            },
            Steps = new StepCollection
            {
                ["a"] = new StepMetadata { Type = "Work" },
                ["b"] = new StepMetadata { Type = "Work", RunAfter = new RunAfterCollection { ["a"] = [StepStatus.Succeeded] } },
            },
        };
    }

    /// <summary>The in-memory store, seen by the engine through a proxy that can fail the calls a store outage hits.</summary>
    private class FailingStore : DispatchProxy
    {
        public InMemoryFlowRunStore Inner { get; } = new();

        public IFlowRunRuntimeStore Runtime { get; private set; } = null!;

        public bool FailLeases { get; set; }

        public Func<Exception> Failure { get; set; } = static () => new TimeoutException("The store is failing over.");

        public bool FailNextStatusRead { get; set; }

        public static FailingStore Create()
        {
            var proxy = Create<IFlowRunRuntimeStore, FailingStore>();
            var store = (FailingStore)(object)proxy;
            store.Runtime = proxy;
            return store;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (FailLeases && targetMethod!.Name == nameof(IFlowRunRuntimeStore.TryAcquireStepLeaseAsync))
            {
                throw Failure();
            }

            if (FailNextStatusRead && targetMethod!.Name == nameof(IFlowRunRuntimeStore.GetStepStatusesAsync))
            {
                FailNextStatusRead = false;
                throw new TimeoutException("The store is failing over.");
            }

            return targetMethod!.Invoke(Inner, args);
        }
    }
}
