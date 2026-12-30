using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace FlowOrchestrator.ServiceBus.UnitTests;

/// <summary>
/// Cron schedules on several replicas, with deploys, stops, pauses, disabled flows and changes of the cron in any order: a schedule that is on always comes back to the cron that the
/// shared state has for it, and never stops for good. Runs the real hub, consumer and startup sync on a simulated queue and clock.
/// </summary>
/// <remarks>Each theory row takes 250 seeds. <c>FO_CRON_SEEDS</c> sets another number, for a long run by hand.</remarks>
public sealed class ServiceBusCronSimulationTests
{
    private const string EveryMinute = "* * * * *";
    private const string EveryTwoMinutes = "*/2 * * * *";
    private const string EveryThreeMinutes = "*/3 * * * *";
    private const string Daily = "0 3 * * *";
    private const string Monthly = "0 0 1 * *";
    private static readonly Guid _flowId = Guid.Parse("5f0e0000-0000-4000-8002-0000000000aa");
    private static readonly string _jobId = RecurringTriggerJobId.Create(_flowId, "tick");

    private sealed class Runner(ManualClock clock, Dictionary<string, DateTimeOffset> runs) : IServiceBusFlowRunner
    {
        public ValueTask RunStepAsync(StepEnvelope envelope, ServiceBusReceivedMessage message, CancellationToken ct) => ValueTask.CompletedTask;

        // The engine starts one run for each tick id, whoever asks.
        public ValueTask TriggerByScheduleAsync(Guid flowId, string triggerKey, string messageId, CancellationToken ct)
        {
            runs.TryAdd(messageId, clock.Now);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CronFlow(string cron) : IFlowDefinition
    {
        public Guid Id => _flowId;

        public string Version => cron;

        public FlowManifest Manifest { get; set; } = new()
        {
            Triggers = { ["tick"] = new TriggerMetadata { Type = TriggerType.Cron, Inputs = new Dictionary<string, object?> { ["cronExpression"] = cron } } },
        };
    }

    private sealed record Replica(string Name, ServiceBusRecurringTriggerHub Hub, ServiceBusCronProcessorHostedService Consumer, RecurringTriggerSync Sync);

    /// <summary>The queue, the clock, the stores and the replicas that are up. The methods do what the endpoints of the dashboard do.</summary>
    private sealed class World
    {
        private static readonly MethodInfo _onMessage = typeof(ServiceBusCronProcessorHostedService).GetMethod("OnMessageAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        private readonly FakeServiceBusEntity _queue;
        private readonly InMemoryFlowScheduleStateStore _state = new();
        private readonly StringBuilder _trace = new();
        private string? _manifest;
        private int _started;

        public World() => _queue = new FakeServiceBusEntity(Clock, new ServiceBusRuntimeOptions().DuplicateDetectionWindow);

        public ManualClock Clock { get; } = new(new DateTimeOffset(2026, 11, 24, 12, 0, 30, TimeSpan.Zero));

        public Dictionary<string, DateTimeOffset> Runs { get; } = [];

        public List<Replica> Replicas { get; } = [];

        public bool IsEnabled { get; private set; } = true;

        /// <summary>Whether the flow store fails.</summary>
        public bool IsStoreAway { get; set; }

        /// <summary>Whether the queue takes no message, no cancellation and no peek.</summary>
        public bool IsBrokerAway
        {
            set
            {
                _queue.OnSend = value ? _ => throw new ServiceBusException("away", ServiceBusFailureReason.ServiceCommunicationProblem) : null;
                _queue.OnPeek = value ? () => throw new ServiceBusException("away", ServiceBusFailureReason.ServiceCommunicationProblem) : null;
            }
        }

        public async Task<bool> IsPausedAsync() => (await _state.GetAsync(_jobId))?.IsPaused == true;

        public async Task<string> CurrentCronAsync() => (await _state.GetAsync(_jobId))?.CronOverride ?? StoredCron;

        public override string ToString() => _trace.ToString();

        private string StoredCron => JsonDocument.Parse(_manifest!).RootElement.GetProperty("triggers").GetProperty("tick").GetProperty("inputs").GetProperty("cronExpression").GetString()!;

        private void Log(string text) => _trace.Append(Clock.Now.ToString("dd HH:mm:ss ", CultureInfo.InvariantCulture)).AppendLine(text);

        public async Task<Replica> StartAsync(string cron)
        {
            var client = _queue.CreateClient();
            var hub = new ServiceBusRecurringTriggerHub(client, new ServiceBusRuntimeOptions(), NullLogger<ServiceBusRecurringTriggerHub>.Instance, Clock);
            var flow = new CronFlow(cron);
            var flows = new FlowRegistry([flow]);
            var store = Substitute.For<IFlowStore>();
            store.GetByIdAsync(_flowId).Returns(_ => IsStoreAway ? throw new TimeoutException("away") : new FlowDefinitionRecord { Id = _flowId, IsEnabled = IsEnabled, ManifestJson = _manifest });
            store.GetAllAsync().Returns(_ => [new FlowDefinitionRecord { Id = _flowId, IsEnabled = IsEnabled, ManifestJson = _manifest }]);
            var options = new FlowSchedulerOptions { PersistOverrides = true };
            var services = new ServiceCollection()
                .AddSingleton<IServiceBusFlowRunner>(new Runner(Clock, Runs)).AddSingleton(flows).AddSingleton(store).AddSingleton<IFlowScheduleStateStore>(_state).AddSingleton(options)
                .BuildServiceProvider();
            _manifest = RegisteredManifest.Serialize(flow);
            var sync = new RecurringTriggerSync(flows, hub, _state, options);
            await sync.SyncTriggersAsync(_flowId, IsEnabled);
            await hub.CompleteStartupAsync();
            var consumer = new ServiceBusCronProcessorHostedService(
                client, new ServiceBusRuntimeOptions(), hub, services.GetRequiredService<IServiceScopeFactory>(), NullLogger<ServiceBusCronProcessorHostedService>.Instance, Clock);
            var replica = new Replica($"r{_started++}", hub, consumer, sync);
            Replicas.Add(replica);
            Log($"start {replica.Name} with [{cron}]");
            return replica;
        }

        public void Stop(Replica replica)
        {
            Replicas.Remove(replica);
            Log($"stop {replica.Name}");
        }

        public async Task EnableAsync(Replica replica, bool isEnabled)
        {
            IsEnabled = isEnabled;
            await replica.Sync.SyncTriggersAsync(_flowId, isEnabled);
            Log($"{(isEnabled ? "enable" : "disable")} on {replica.Name}");
        }

        public async Task PauseAsync(Replica replica)
        {
            await SaveAsync(isPaused: true, (await _state.GetAsync(_jobId))?.CronOverride);
            replica.Hub.Remove(_jobId);
            Log($"pause on {replica.Name}");
        }

        public async Task ResumeAsync(Replica replica)
        {
            await SaveAsync(isPaused: false, (await _state.GetAsync(_jobId))?.CronOverride);
            replica.Hub.RegisterOrUpdate(_jobId, _flowId, "tick", await CurrentCronAsync());
            Log($"resume on {replica.Name}");
        }

        public async Task PutCronAsync(Replica replica, string cron)
        {
            var isPaused = await IsPausedAsync();
            await SaveAsync(isPaused, cron);
            if (!isPaused)
            {
                replica.Hub.RegisterOrUpdate(_jobId, _flowId, "tick", cron);
            }

            Log($"put [{cron}] on {replica.Name}");
        }

        private Task SaveAsync(bool isPaused, string? cron) => _state.SaveAsync(new FlowScheduleState
        {
            JobId = _jobId, FlowId = _flowId, FlowName = "CronFlow", TriggerKey = "tick", IsPaused = isPaused, CronOverride = cron?.Trim() == StoredCron.Trim() ? null : cron,
        });

        /// <summary>Lets time pass. Each tick goes to the replica that <paramref name="pick"/> names, and every replica checks its schedules once a minute.</summary>
        public async Task RunAsync(int minutes, Func<int, int> pick)
        {
            for (var i = 0; i < minutes; i++)
            {
                var until = Clock.Now.AddMinutes(1);
                while (_queue.TryReceive(until, out var message, out var due))
                {
                    if (Clock.Now < due.AddMilliseconds(200))
                    {
                        Clock.Now = due.AddMilliseconds(200);
                    }

                    var replica = Replicas[pick(Replicas.Count)];
                    var before = Runs.Count;
                    await (Task)_onMessage.Invoke(replica.Consumer, [new ProcessMessageEventArgs(message, _queue.CreateReceiver(), CancellationToken.None)])!;
                    Log($"  tick [{message.Body.ToObjectFromJson<CronEnvelope>()!.Cron}] on {replica.Name}: {(Runs.Count > before ? "a run" : "no run")}");
                }

                Clock.Now = until;
                foreach (var replica in Replicas.ToArray())
                {
                    await replica.Consumer.CheckChainsAsync();
                }
            }
        }
    }

    public static TheoryData<int> SeedStarts() => [0, 100_000, 200_000, 300_000];

    [Theory]
    [MemberData(nameof(SeedStarts))]
    public async Task Schedule_that_is_on_comes_back_to_its_cron_after_anything(int firstSeed)
    {
        // Arrange
        var count = int.TryParse(Environment.GetEnvironmentVariable("FO_CRON_SEEDS"), out var set) ? set : 250;
        // A slow cron leaves a tick on the queue for a long time, and a chain that seems to be newer than all others.
        string[] crons = [EveryMinute, EveryTwoMinutes, EveryThreeMinutes, Daily, Monthly];
        var failures = new List<string>();
        var judged = 0;

        // Act
        for (var seed = firstSeed; seed < firstSeed + count; seed++)
        {
            var random = new Random(seed);
            var world = new World();
            await world.StartAsync(EveryMinute);
            if (random.Next(2) == 0)
            {
                await world.StartAsync(EveryMinute);
            }

            for (var i = 0; i < 8; i++)
            {
                await world.RunAsync(random.Next(0, 4), random.Next);
                var replica = world.Replicas[random.Next(world.Replicas.Count)];
                switch (random.Next(8))
                {
                    case 0: await world.EnableAsync(replica, false); break;
                    case 1: await world.EnableAsync(replica, true); break;
                    case 2: await world.PauseAsync(replica); break;
                    case 3: await world.ResumeAsync(replica); break;
                    case 4: await world.PutCronAsync(replica, crons[random.Next(5)]); break;
                    case 7 when world.Replicas.Count > 1: world.Stop(replica); break;
                    case 5 or 6 when world.Replicas.Count < 4: await world.StartAsync(crons[random.Next(5)]); break;
                }
            }

            // Then nothing changes any more. A lost chain is noticed at the second check, and starts with the next tick.
            await world.RunAsync(12, random.Next);
            var before = world.Runs.Count;
            await world.RunAsync(12, random.Next);
            var runs = world.Runs.Count - before;
            var expected = !world.IsEnabled || await world.IsPausedAsync() ? 0 : await world.CurrentCronAsync() switch { EveryMinute => 12, EveryTwoMinutes => 6, EveryThreeMinutes => 4, _ => 0 };
            judged += expected > 0 ? 1 : 0;
            if (runs != expected)
            {
                failures.Add($"seed {seed}: {runs} runs in 12 minutes, expected {expected}\n{world}");
            }
        }

        // Assert
        Assert.True(judged > count / 10, $"Only {judged} of {count} seeds ended with a schedule that is on.");
        Assert.True(failures.Count == 0, $"{failures.Count} of {count} seeds went wrong. The first:\n{failures.FirstOrDefault()}");
    }

    [Theory]
    [InlineData("* * * * * ")]
    [InlineData(" * * * * *")]
    public async Task Cron_of_the_manifest_with_a_space_at_an_end_keeps_the_schedule_alive(string cron)
    {
        // Arrange
        var world = new World();
        var replica = await world.StartAsync(EveryMinute);
        await world.PutCronAsync(replica, EveryTwoMinutes);
        await world.RunAsync(5, _ => 0);

        // Act
        await world.PutCronAsync(replica, cron);
        var before = world.Runs.Count;
        await world.RunAsync(60, _ => 0);

        // Assert
        Assert.Equal(60, world.Runs.Count - before);
    }

    [Theory]
    [InlineData("0 4 * * *", false)]
    [InlineData("0 4 * * *", true)]
    [InlineData("0 3 * * 1-5", false)]
    [InlineData("0 3 * * 1-5", true)]
    public async Task Override_changed_on_one_replica_and_removed_on_the_other_leaves_the_daily_schedule(string second, bool isOtherFirst)
    {
        // Arrange - an override that both replicas know.
        var world = new World();
        var one = await world.StartAsync(Daily);
        var other = await world.StartAsync(Daily);
        var next = 0;
        await world.PutCronAsync(one, "0 5 * * *");
        await world.RunAsync(3 * 1440, count => next++ % count);

        // Act - changed on the one, and 20 seconds later set back on the other.
        await world.PutCronAsync(one, second);
        world.Clock.Now = world.Clock.Now.AddSeconds(20);
        await world.PutCronAsync(other, Daily);
        if (isOtherFirst)
        {
            world.Replicas.Reverse();
        }

        var before = world.Runs.Count;
        await world.RunAsync(10 * 1440, count => next++ % count);

        // Assert - each day at three, and at no other time.
        var runs = world.Runs.Values.Skip(before).ToList();
        Assert.Equal(10, runs.Count);
        Assert.All(runs, run => Assert.Equal(3, run.Hour));
    }

    [Fact]
    public async Task Flow_enabled_on_the_old_replica_of_a_deploy_goes_on_when_that_one_stops()
    {
        // Arrange - the flow is disabled when the new version starts, so that one holds no schedule.
        var world = new World();
        var old = await world.StartAsync(EveryMinute);
        await world.EnableAsync(old, false);
        await world.RunAsync(2, _ => 0);
        await world.StartAsync(EveryTwoMinutes);

        // Act
        await world.EnableAsync(old, true);
        world.Stop(old);
        await world.RunAsync(4, _ => 0);
        var before = world.Runs.Count;
        await world.RunAsync(60, _ => 0);

        // Assert - on the cron of the new version.
        Assert.Equal(30, world.Runs.Count - before);
    }

    [Fact]
    public async Task Slow_schedule_whose_tick_is_left_on_the_queue_does_not_stand_for_the_new_one()
    {
        // Arrange - the broker is away while the cron is changed: the tick of the daily schedule stays, and that of the new one is not sent.
        var world = new World();
        var replica = await world.StartAsync(Daily);
        await world.RunAsync(1, _ => 0);
        world.IsBrokerAway = true;
        await world.PutCronAsync(replica, EveryMinute);
        world.IsBrokerAway = false;

        // Act
        await world.RunAsync(4, _ => 0);
        var before = world.Runs.Count;
        await world.RunAsync(60, _ => 0);

        // Assert
        Assert.Equal(60, world.Runs.Count - before);
    }

    [Fact]
    public async Task Chain_that_once_ran_on_a_monthly_cron_does_not_outrank_the_current_one()
    {
        // Arrange - the other replica remembers a chain whose first tick is next month, and has forgotten the job by a pause.
        var world = new World();
        var one = await world.StartAsync(Monthly);
        var other = await world.StartAsync(Monthly);
        await world.PutCronAsync(other, EveryMinute);
        await world.PauseAsync(other);
        await world.PutCronAsync(other, EveryTwoMinutes);
        await world.RunAsync(5, _ => 1);
        var next = 0;

        // Act - the first one starts a chain, without knowing of that one.
        await world.ResumeAsync(one);
        await world.RunAsync(4, count => next++ % count);
        var before = world.Runs.Count;
        await world.RunAsync(60, count => next++ % count);

        // Assert
        Assert.Equal(30, world.Runs.Count - before);
    }

    [Fact]
    public async Task Cron_that_never_fires_can_be_replaced()
    {
        // Arrange - the 31st of February.
        var world = new World();
        var replica = await world.StartAsync(EveryMinute);
        await world.PutCronAsync(replica, "0 0 31 2 *");
        await world.RunAsync(5, _ => 0);

        // Act
        await world.PutCronAsync(replica, EveryMinute);
        var before = world.Runs.Count;
        await world.RunAsync(60, _ => 0);

        // Assert
        Assert.Equal(60, world.Runs.Count - before);
    }

    [Fact]
    public async Task Tick_whose_schedule_cannot_be_read_starts_its_run_when_it_can_and_none_when_it_is_paused()
    {
        // Arrange - paused on the one; the other one has not heard of it, and the store does not answer it.
        var world = new World();
        var one = await world.StartAsync(EveryMinute);
        await world.StartAsync(EveryMinute);
        await world.RunAsync(3, _ => 1);
        await world.PauseAsync(one);
        world.IsStoreAway = true;

        // Act
        await world.RunAsync(1, _ => 1);
        var whileAway = world.Runs.Count;
        world.IsStoreAway = false;
        await world.RunAsync(3, _ => 1);
        var whilePaused = world.Runs.Count;
        await world.ResumeAsync(one);
        await world.RunAsync(10, _ => 1);

        // Assert
        Assert.Equal((3, 3), (whileAway, whilePaused));
        Assert.InRange(world.Runs.Count - whilePaused, 9, 11);
    }
}
