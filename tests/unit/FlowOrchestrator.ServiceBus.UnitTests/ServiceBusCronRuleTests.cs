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
/// The rules of the cron consumer and the hub that only show in one situation each: a queue without duplicate detection, a run that comes late, a cron that never fires or does not parse, and
/// what a host does with a schedule that was changed on another one.
/// </summary>
public sealed class ServiceBusCronRuleTests
{
    private const string EveryMinute = "* * * * *";
    private const string EveryTwoMinutes = "*/2 * * * *";
    private const string Never = "0 0 31 2 *";

    private static readonly Guid _flowId = Guid.Parse("5f0e0000-0000-4000-8002-0000000000bb");
    private static readonly string _jobId = RecurringTriggerJobId.Create(_flowId, "tick");

    private readonly ManualClock _clock = new(At(12, 15, 30));
    private readonly List<DateTimeOffset> _fires = [];
    private readonly StateStore _state;
    private readonly Runner _runner;
    private FakeServiceBusEntity _queue;
    private string? _storedCron;

    /// <summary>Creates a cron queue as the runtime does.</summary>
    public ServiceBusCronRuleTests()
    {
        _queue = new FakeServiceBusEntity(_clock, new ServiceBusRuntimeOptions().DuplicateDetectionWindow);
        _state = new StateStore(_clock);
        _runner = new Runner(_clock, _fires);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 2)]
    [InlineData(3, 1)]
    [InlineData(3, 2)]
    public async Task Queue_without_duplicate_detection_keeps_at_most_one_tick_for_each_host(int failuresInARow, int hosts)
    {
        // Arrange - each delivery whose run fails schedules the successor again, and the broker keeps every copy.
        _queue = new FakeServiceBusEntity(_clock, duplicateDetectionWindow: null);
        var replicas = new List<Replica>();
        for (var i = 0; i < hosts; i++)
        {
            replicas.Add(await StartAsync());
        }

        // Act
        for (var minute = 16; minute < 30; minute += 2)
        {
            _runner.Failures = failuresInARow;
            await RunUntilAsync(At(12, minute, 50), [.. replicas]);
        }

        _runner.Failures = 0;
        await RunUntilAsync(At(12, 40, 30), [.. replicas]);

        // Assert - and with one host, one run for each minute.
        Assert.InRange(_queue.Count, 1, hosts);
        Assert.Equal(Enumerable.Range(31, 10).Select(minute => $"12:{minute}"), Fired().Where(at => string.CompareOrdinal(at, "12:30") > 0).Distinct());
        if (hosts == 1)
        {
            Assert.Equal(Fired().Distinct(), Fired());
        }
    }

    [Fact]
    public async Task Two_copies_of_a_tick_on_one_host_start_one_run()
    {
        // Arrange - the key of the run is not counted on here: a host can have switched it off.
        _queue = new FakeServiceBusEntity(_clock, duplicateDetectionWindow: null);
        var replica = await StartAsync();
        await PutOnQueueAsync(EveryMinute, At(12, 16), epoch: At(12, 16));
        var copies = _queue.Count;

        // Act
        await RunUntilAsync(At(12, 16, 30), replica);

        // Assert
        Assert.Equal(2, copies);
        Assert.Single(_fires);
        Assert.Equal(1, _queue.Count);
    }

    [Fact]
    public async Task Tick_of_a_new_cron_goes_on_although_this_host_has_scheduled_the_old_one_for_the_same_instant()
    {
        // Arrange - this host has scheduled 12:17 for every minute, when another one changes the cron to every 30 seconds.
        var (here, there) = (await StartAsync(), await StartAsync());
        await RunUntilAsync(At(12, 16, 10), here);
        await SaveAsync(new() { CronOverride = "*/30 * * * * *" }, _clock.Now);
        there.Hub.RegisterOrUpdate(_jobId, _flowId, "tick", "*/30 * * * * *");

        // Act
        await RunUntilAsync(At(12, 18, 10), here);

        // Assert
        Assert.Equal([At(12, 16), At(12, 16, 30), At(12, 17), At(12, 17, 30), At(12, 18)], _fires);
    }

    [Fact]
    public async Task Tick_of_a_newer_chain_or_another_cron_is_scheduled_beside_the_one_that_was_sent()
    {
        // Arrange - a host of version 2.3 that knows the newer chain drops the ticks of the older one, and every host those of a replaced cron, so that neither can stand for the other.
        _queue = new FakeServiceBusEntity(_clock, duplicateDetectionWindow: null);
        var replica = await StartAsync();
        _queue.Purge();
        async Task<int> SendAsync(string cron, DateTimeOffset epoch)
        {
            await replica.Hub.ScheduleSuccessorAsync(new() { JobId = _jobId, FlowId = _flowId, TriggerKey = "tick", Cron = cron, ScheduledFor = At(12, 16), ChainEpoch = epoch }, At(12, 18));
            return _queue.Count;
        }

        // Act
        int[] counts =
        [
            await SendAsync(EveryMinute, At(12, 16)),
            await SendAsync(EveryMinute, At(12, 16)),
            await SendAsync(EveryMinute, At(12, 16, 30)),
            await SendAsync(EveryTwoMinutes, At(12, 16, 30)),
        ];

        // Assert
        Assert.Equal([1, 1, 2, 3], counts);
    }

    [Theory]
    [InlineData("nothing", true)]
    [InlineData("deploy with another cron", true)]
    [InlineData("deploy with another cron, resumed before the tick", true)]
    [InlineData("override set", false)]
    [InlineData("override set, by a clock that is behind", false)]
    [InlineData("override removed", false)]
    [InlineData("paused", false)]
    public async Task Run_that_comes_late_starts_unless_somebody_has_changed_the_schedule(string change, bool isStarted)
    {
        // Arrange - the store fails while the run of 12:16 is started, so that it is tried again at 12:16:15.
        _storedCron = EveryMinute;
        if (change == "override removed")
        {
            _storedCron = EveryTwoMinutes;
            await SaveAsync(new() { CronOverride = EveryMinute }, At(12, 0));
        }
        else if (change.EndsWith("before the tick", StringComparison.Ordinal))
        {
            await SaveAsync(new(), At(12, 0));
        }

        var replica = await StartAsync();
        _runner.Failures = 3;
        await RunUntilAsync(At(12, 16, 5), replica);

        // Act
        switch (change)
        {
            case "override set": await SaveAsync(new() { CronOverride = EveryTwoMinutes }, At(12, 16, 5)); break;
            case "override set, by a clock that is behind": await SaveAsync(new() { CronOverride = EveryTwoMinutes }, At(12, 15, 59)); break;
            case "override removed": await SaveAsync(new(), At(12, 16, 5)); break;
            case "paused": await SaveAsync(new() { IsPaused = true }, At(12, 16, 5)); break;
            case "nothing": break;
            default: _storedCron = EveryTwoMinutes; break;
        }

        await RunUntilAsync(At(12, 16, 50), replica);

        // Assert
        Assert.Equal(0, _runner.Failures);
        Assert.Equal(isStarted ? ["12:16"] : [], Fired());
    }

    [Fact]
    public async Task Chain_whose_id_is_in_upper_case_follows_the_pause_of_the_schedule()
    {
        // Arrange - up to 2.3 the dashboard made one for such an id. A store that compares ids by character does not find the pause under it.
        var replica = await StartAsync();
        var before = _queue.Count;
        await PutOnQueueAsync(EveryMinute, At(12, 16), epoch: At(12, 15, 1), $"flow-{_flowId.ToString("D").ToUpperInvariant()}-tick");
        var isQueued = _queue.Count == before + 1;
        await SaveAsync(new() { IsPaused = true }, At(12, 15, 40));

        // Act
        await RunUntilAsync(At(12, 20, 30), replica);

        // Assert
        Assert.True(isQueued);
        Assert.Empty(_fires);
    }

    [Theory]
    [InlineData(true, "*/10 * * * *")]
    [InlineData(false, EveryMinute)]
    public async Task Check_takes_a_row_with_its_id_in_upper_case_as_the_consumer_does(bool storeIgnoresCase, string expected)
    {
        // Arrange - up to 2.3 the dashboard stored a change under the id as it was sent. SQL Server finds that row under the right id, PostgreSQL does not.
        _state.IgnoresCase = storeIgnoresCase;
        await _state.SaveAsync(new() { JobId = $"flow-{_flowId.ToString("D").ToUpperInvariant()}-tick", FlowId = _flowId, TriggerKey = "tick", CronOverride = "*/10 * * * *" }, At(12, 0));
        var replica = await StartAsync();

        // Act
        for (var check = 0; check < 3; check++)
        {
            await replica.Consumer.CheckChainsAsync();
        }

        // Assert - otherwise the check puts a tick on the queue that the consumer drops, and the schedule is without one.
        Assert.Equal(1, _queue.Count);
        Assert.True(_queue.TryReceive(At(23, 59), out var tick, out _));
        Assert.Equal(expected, tick.Body.ToObjectFromJson<CronEnvelope>()!.Cron);
    }

    [Fact]
    public async Task Tick_that_this_host_does_not_hold_waits_until_the_state_can_be_read()
    {
        // Arrange - paused and resumed, the second time on another host: this one has forgotten the job.
        var replica = await StartAsync();
        replica.Hub.Remove(_jobId);
        _state.FailingReads = 2;

        // Act
        await RunUntilAsync(At(12, 17, 30), replica);

        // Assert
        Assert.Equal(["12:16", "12:17"], Fired());
    }

    [Fact]
    public async Task Tick_of_a_replaced_schedule_tells_the_host_the_new_cron()
    {
        // Arrange - the cron was changed on another host.
        var replica = await StartAsync();
        await SaveAsync(new() { CronOverride = "0 3 * * *" }, _clock.Now);

        // Act
        await RunUntilAsync(At(12, 16, 30), replica);

        // Assert
        var job = Assert.Single(await replica.Hub.GetJobsAsync());
        Assert.Equal(("0 3 * * *", new DateTime(2026, 11, 25, 3, 0, 0, DateTimeKind.Utc)), (job.Cron, job.NextExecution));
        Assert.Empty(_fires);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Check_hides_a_schedule_that_was_paused_on_another_host(bool isAnotherOneOn)
    {
        // Arrange
        var replica = await StartAsync();
        var other = new ServiceBusRecurringTriggerHub.SharedSchedule("other", Guid.NewGuid(), "tick", EveryMinute, isAnotherOneOn);

        // Act - a schedule without a tick is taken up at the second check.
        await replica.Hub.ReconcileAsync([new(_jobId, _flowId, "tick", EveryMinute, IsOn: false), other]);
        await replica.Hub.ReconcileAsync([new(_jobId, _flowId, "tick", EveryMinute, IsOn: false), other]);

        // Assert
        Assert.Equal(isAnotherOneOn ? ["other"] : [], (await replica.Hub.GetJobsAsync()).Select(job => job.Id));
    }

    [Fact]
    public async Task Check_takes_the_ticks_of_a_replaced_schedule_off_the_queue()
    {
        // Arrange - the host that changed the cron stopped before it had scheduled anything.
        var replica = await StartAsync();

        // Act
        for (var check = 0; check < 2; check++)
        {
            await replica.Hub.ReconcileAsync([new(_jobId, _flowId, "tick", "0 3 * * *", IsOn: true)]);
        }

        // Assert
        Assert.Equal(1, _queue.Count);
        Assert.True(_queue.TryReceive(At(23, 59).AddDays(1), out var tick, out var due));
        Assert.Equal(("0 3 * * *", new DateTimeOffset(2026, 11, 25, 3, 0, 0, TimeSpan.Zero)), (tick.Body.ToObjectFromJson<CronEnvelope>()!.Cron, due));
    }

    [Fact]
    public async Task Stored_cron_that_does_not_parse_is_ignored()
    {
        // Arrange
        _storedCron = "every minute";
        var replica = await StartAsync();

        // Act
        await RunUntilAsync(At(12, 17, 30), replica);
        await replica.Consumer.CheckChainsAsync();

        // Assert
        Assert.Equal(["12:16", "12:17"], Fired());
        Assert.Equal(1, _queue.Count);
    }

    [Fact]
    public async Task Schedule_whose_cron_does_not_parse_does_not_keep_the_others_from_being_checked()
    {
        // Arrange - its flow was disabled when the host started, so that nothing has refused the cron.
        var replica = await StartAsync(extra: new CronFlow(Guid.Parse("00000000-0000-4000-8002-000000000001"), "every minute"));
        _queue.Purge();

        // Act
        await replica.Consumer.CheckChainsAsync();
        await replica.Consumer.CheckChainsAsync();

        // Assert
        Assert.Equal(1, _queue.Count);
    }

    [Fact]
    public async Task Cron_that_never_fires_puts_nothing_on_the_queue()
    {
        // Arrange - valid, and there is no such day.
        _storedCron = Never;
        var replica = await StartAsync(cron: Never);

        // Act
        await replica.Consumer.CheckChainsAsync();
        await replica.Consumer.CheckChainsAsync();
        var atFirst = _queue.Count;
        await PutOnQueueAsync(Never, At(12, 15), epoch: At(12, 15));
        await RunUntilAsync(At(12, 15, 40), replica);

        // Assert - also when a tick with it comes from a host of an older version.
        Assert.Equal((0, 0), (atFirst, _queue.Count));
    }

    [Fact]
    public async Task Epoch_at_the_end_of_time_from_an_older_version_does_not_block_the_schedule()
    {
        // Arrange
        var replica = await StartAsync();
        await PutOnQueueAsync(EveryMinute, At(12, 15), epoch: DateTimeOffset.MaxValue);
        await RunUntilAsync(At(12, 15, 40), replica);

        // Act
        await SaveAsync(new() { CronOverride = EveryTwoMinutes }, _clock.Now);
        replica.Hub.RegisterOrUpdate(_jobId, _flowId, "tick", EveryTwoMinutes);
        _fires.Clear();
        await RunUntilAsync(At(12, 20, 30), replica);

        // Assert
        Assert.Equal(["12:16", "12:18", "12:20"], Fired());
    }

    private static DateTimeOffset At(int hour, int minute, int second = 0) => new(2026, 11, 24, hour, minute, second, TimeSpan.Zero);

    private IEnumerable<string> Fired() => _fires.Select(at => at.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture));

    private Task SaveAsync(FlowScheduleState state, DateTimeOffset at)
    {
        (state.JobId, state.FlowId, state.TriggerKey) = (_jobId, _flowId, "tick");
        return _state.SaveAsync(state, at);
    }

    private Task PutOnQueueAsync(string cron, DateTimeOffset scheduledFor, DateTimeOffset epoch, string? jobId = null)
        => _queue.CreateClient().CreateSender("flow-cron-triggers").ScheduleMessageAsync(
            ServiceBusRecurringTriggerHub.BuildCronMessage(jobId ?? _jobId, _flowId, "tick", cron, scheduledFor, _clock.Now, epoch), scheduledFor, TestContext.Current.CancellationToken);

    private FlowDefinitionRecord Record(Guid id) => new()
    {
        Id = id,
        IsEnabled = true,
        ManifestJson = id != _flowId || _storedCron is null ? null : """{"triggers":{"tick":{"type":"Cron","inputs":{"cronExpression":"CRON"}}}}""".Replace("CRON", _storedCron, StringComparison.Ordinal),
    };

    private async Task<Replica> StartAsync(string cron = EveryMinute, IFlowDefinition? extra = null)
    {
        var client = _queue.CreateClient();
        var hub = new ServiceBusRecurringTriggerHub(client, new ServiceBusRuntimeOptions(), NullLogger<ServiceBusRecurringTriggerHub>.Instance, _clock);
        var flow = new CronFlow(_flowId, cron);
        var flows = new FlowRegistry(extra is null ? [flow] : [extra, flow]);
        var flowStore = Substitute.For<IFlowStore>();
        flowStore.GetByIdAsync(Arg.Any<Guid>()).Returns(call => Record(call.Arg<Guid>()));
        flowStore.GetAllAsync().Returns(_ => [.. flows.Flows.Select(known => Record(known.Id))]);
        var options = new FlowSchedulerOptions { PersistOverrides = true };
        var services = new ServiceCollection()
            .AddSingleton<IServiceBusFlowRunner>(_runner).AddSingleton(flows).AddSingleton(flowStore).AddSingleton<IFlowScheduleStateStore>(_state).AddSingleton(options)
            .BuildServiceProvider();
        await new RecurringTriggerSync(flows, hub, _state, options).SyncTriggersAsync(_flowId, isEnabled: true);
        await hub.CompleteStartupAsync();
        return new Replica(hub, new ServiceBusCronProcessorHostedService(
            client, new ServiceBusRuntimeOptions(), hub, services.GetRequiredService<IServiceScopeFactory>(), NullLogger<ServiceBusCronProcessorHostedService>.Instance, _clock));
    }

    private async Task RunUntilAsync(DateTimeOffset until, params Replica[] replicas)
    {
        for (var next = 0; _queue.TryReceive(until, out var message, out var due); next++)
        {
            if (_clock.Now < due)
            {
                _clock.Now = due;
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

    private sealed class CronFlow(Guid id, string cron) : IFlowDefinition
    {
        public Guid Id { get; } = id;
        public string Version => "1.0";
        public FlowManifest Manifest { get; set; } = new()
        {
            Triggers = { ["tick"] = new TriggerMetadata { Type = TriggerType.Cron, Inputs = new Dictionary<string, object?> { ["cronExpression"] = cron } } },
        };
    }

    /// <summary>A state store that can fail, and that takes the time of a change from the test.</summary>
    private sealed class StateStore(ManualClock clock) : IFlowScheduleStateStore
    {
        private FlowScheduleState? _saved;

        public int FailingReads { get; set; }

        /// <summary>As SQL Server with its usual collation.</summary>
        public bool IgnoresCase { get; set; }

        public Task<FlowScheduleState?> GetAsync(string jobId)
        {
            if (FailingReads > 0)
            {
                FailingReads--;
                throw new TimeoutException("The schedule state could not be read.");
            }

            return Task.FromResult(string.Equals(jobId, _saved?.JobId, IgnoresCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ? _saved : null);
        }

        public Task<IReadOnlyList<FlowScheduleState>> GetAllAsync() => Task.FromResult<IReadOnlyList<FlowScheduleState>>(_saved is null ? [] : [_saved]);

        public Task SaveAsync(FlowScheduleState state) => SaveAsync(state, clock.Now);

        public Task SaveAsync(FlowScheduleState state, DateTimeOffset at)
        {
            state.UpdatedAtUtc = at;
            _saved = state;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string jobId)
        {
            _saved = null;
            return Task.CompletedTask;
        }
    }
}
