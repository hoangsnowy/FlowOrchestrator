using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Messaging.ServiceBus;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.ServiceBus;

/// <summary>
/// Background service that drains the cron queue, fires the corresponding schedule trigger
/// on the engine, and self-perpetuates the next firing as a scheduled message.
/// </summary>
/// <remarks>
/// <para>
/// MaxConcurrentCalls is 1 so that the consumer processes one cron tick at a time —
/// cron is low-throughput and ordering is more useful than parallelism.
/// </para>
/// <para>
/// A recurring tick is fired only when it is still wanted. When the shared state says the job is paused on the
/// dashboard (with <see cref="FlowSchedulerOptions.PersistOverrides"/>) or its flow is disabled, the tick starts
/// no run but still schedules its successor: the chain stays alive, muted, so a resume or re-enable made on ANY
/// replica finds it running. Ending the chain instead left a resume on a replica that still held the job (and so
/// saw "same cron, chain alive" and seeded nothing) with no chain at all — the schedule never fired again.
/// </para>
/// <para>
/// A tick starts one run, however often it is delivered: the run is started with the tick's
/// <see cref="CronEnvelope.TickId"/> as its idempotency key. When the run cannot be started (the store or the broker is
/// unavailable), it is tried again later, see <see cref="DelayedRedelivery"/>, while the schedule itself goes on.
/// </para>
/// <para>
/// A tick is dropped (completed without a run and without scheduling a successor, which ends its chain) when:
/// </para>
/// <list type="bullet">
///   <item>the flow no longer declares the cron trigger, and has not for over two hours: until then the tick is handed back,
///         because during a rolling deployment it may be a schedule that only the other version knows;</item>
///   <item>the job is not registered in this process and no persisted state says otherwise;</item>
///   <item>the tick belongs to a chain the job has replaced (a cron change, a restart, a resume) — known
///         locally from the chain epoch, or on any replica from a persisted cron override that differs from
///         the tick's cron;</item>
///   <item>the same tick already fired here (a redelivery, or a second copy of one tick).</item>
/// </list>
/// <para>
/// Processing starts only once the host has started (<see cref="IHostApplicationLifetime.ApplicationStarted"/>),
/// i.e. after the startup sync registered every job, and after the hub's startup seeds are settled.
/// </para>
/// </remarks>
internal sealed partial class ServiceBusCronProcessorHostedService : BackgroundService
{
    private readonly ServiceBusClient _client;
    private readonly ServiceBusRuntimeOptions _options;
    private readonly ServiceBusRecurringTriggerHub _hub;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ServiceBusCronProcessorHostedService> _logger;
    private readonly TimeProvider _timeProvider;

    /// <summary>How often the hub looks for schedules whose tick was lost.</summary>
    internal static readonly TimeSpan ChainCheckInterval = TimeSpan.FromMinutes(1);
    private readonly IHostApplicationLifetime? _lifetime;

    private ServiceBusProcessor? _processor;

    /// <summary>Initialises the service.</summary>
    /// <param name="client">Service Bus client the cron-queue processor is created from.</param>
    /// <param name="options">Runtime options (cron queue name).</param>
    /// <param name="hub">The recurring-trigger hub that owns the job registrations and chains.</param>
    /// <param name="scopeFactory">Creates the per-tick scope the engine and stores are resolved from.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="timeProvider">Clock; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="lifetime">
    /// Host lifetime; when supplied, processing waits for <see cref="IHostApplicationLifetime.ApplicationStarted"/>
    /// so no tick is judged before the startup sync has registered the jobs.
    /// </param>
    public ServiceBusCronProcessorHostedService(
        ServiceBusClient client,
        ServiceBusRuntimeOptions options,
        ServiceBusRecurringTriggerHub hub,
        IServiceScopeFactory scopeFactory,
        ILogger<ServiceBusCronProcessorHostedService> logger,
        TimeProvider? timeProvider = null,
        IHostApplicationLifetime? lifetime = null)
    {
        _client = client;
        _options = options;
        _hub = hub;
        _scopeFactory = scopeFactory;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _lifetime = lifetime;
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // FlowSyncHostedService is registered after the runtime's hosted services, so it registers the
            // jobs AFTER this service has started. A tick judged before that would look unregistered and be
            // dropped, ending its chain.
            await WaitForHostStartedAsync(stoppingToken).ConfigureAwait(false);
            await _hub.CompleteStartupAsync().ConfigureAwait(false);

            _processor = _client.CreateProcessor(_options.CronQueueName, new ServiceBusProcessorOptions
            {
                MaxConcurrentCalls = 1,
                AutoCompleteMessages = false,
                ReceiveMode = ServiceBusReceiveMode.PeekLock,
            });
            _processor.ProcessMessageAsync += OnMessageAsync;
            _processor.ProcessErrorAsync += OnErrorAsync;

            await _processor.StartProcessingAsync(stoppingToken).ConfigureAwait(false);

            using var chainCheck = new PeriodicTimer(ChainCheckInterval, _timeProvider);
            while (await chainCheck.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await CheckChainsAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { /* shutting down */ }
        finally
        {
            if (_processor is not null)
            {
                // Dispose path: any exception (incl. OCE) must not break shutdown.
                try { await _processor.StopProcessingAsync(CancellationToken.None).ConfigureAwait(false); } catch (Exception ex) when (ex is not null) { /* swallow */ }
                await _processor.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Compares the schedules of the shared state with the cron queue and starts what is missing (<see cref="ServiceBusRecurringTriggerHub.ReconcileAsync"/>); a failure is logged.</summary>
    /// <returns>A task that completes once the schedules were checked.</returns>
    /// <remarks>
    /// Only where every replica can see that a job is paused. Without shared pause state, the replica a job was paused on ends
    /// its chain on purpose, and the others must not bring it back.
    /// Two store reads per check, whatever the number of flows, and one for each schedule whose row has its id in another spelling; none when no registered flow has a cron trigger.
    /// </remarks>
    internal async Task CheckChainsAsync()
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var services = scope.ServiceProvider;
            if (services.GetService<FlowSchedulerOptions>() is not { PersistOverrides: true }
                || services.GetService<IFlowScheduleStateStore>() is not { } stateStore
                || services.GetService<IFlowStore>() is not { } flowStore
                || services.GetService<FlowRegistry>() is not { } flows)
            {
                return;
            }

            var triggers = flows.Flows
                .SelectMany(static flow => flow.Manifest.Triggers, static (flow, trigger) => (flow.Id, trigger.Key, Cron: CronOf(trigger.Value)))
                .Where(static trigger => trigger.Cron is not null)
                .ToList();
            if (triggers.Count == 0)
            {
                return;
            }

            var records = (await flowStore.GetAllAsync().ConfigureAwait(false)).ToDictionary(static record => record.Id);
            var states = (await stateStore.GetAllAsync().ConfigureAwait(false)).ToDictionary(static state => state.JobId, StringComparer.Ordinal);
            var spellings = states.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var schedules = new List<ServiceBusRecurringTriggerHub.SharedSchedule>(triggers.Count);
            foreach (var trigger in triggers)
            {
                var jobId = RecurringTriggerJobId.Create(trigger.Id, trigger.Key);
                if (!states.TryGetValue(jobId, out var state) && spellings.Contains(jobId))
                {
                    // Up to 2.3 a row could be written under an id with an upper-case GUID. SQL Server finds it under this id, too, and PostgreSQL does not. The consumer asks the store,
                    // so this has to do the same: otherwise each would take the other's ticks for those of a replaced schedule.
                    state = await stateStore.GetAsync(jobId).ConfigureAwait(false);
                }

                var schedule = Judge(records.GetValueOrDefault(trigger.Id), state, trigger.Key, trigger.Cron!);
                // A cron that does not parse was reported when it was registered. It must not keep the others from being checked.
                if (schedule.Cron is { } cron)
                {
                    schedules.Add(new(jobId, trigger.Id, trigger.Key, cron, schedule.Authority == ScheduleAuthority.Active));
                }
            }

            await _hub.ReconcileAsync(schedules).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The check is a safety net: it must not take the consumer down with it. The next one runs in a minute.
            LogChainCheckFailed(_logger, ex);
        }
    }

    private static string? CronOf(TriggerMetadata trigger) => trigger.Type == TriggerType.Cron && trigger.TryGetCronExpression(out var cron) ? cron : null;

    private async Task WaitForHostStartedAsync(CancellationToken stoppingToken)
    {
        if (_lifetime is null)
        {
            return;
        }

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var onStarted = _lifetime.ApplicationStarted.Register(static s => ((TaskCompletionSource)s!).TrySetResult(), started);
        using var onStopping = stoppingToken.Register(static s => ((TaskCompletionSource)s!).TrySetCanceled(), started);
        await started.Task.ConfigureAwait(false);
    }

    // CancellationToken.None throughout: args.CancellationToken is cancelled as soon as the processor is asked to stop, and a
    // tick that has started its run must still be completed, or it is delivered again after the restart.
    private async Task OnMessageAsync(ProcessMessageEventArgs args)
    {
        CronEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<CronEnvelope>(args.Message.Body.ToArray());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogDeserialisationFailed(_logger, ex, args.Message.MessageId);
            await args.DeadLetterMessageAsync(args.Message, "deserialisation-failed", ex.Message, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        if (envelope is null)
        {
            await args.DeadLetterMessageAsync(args.Message, "null-envelope", null, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        var recurring = !string.IsNullOrEmpty(envelope.Cron);
        var perpetuated = false;
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();

            if (!recurring && envelope.RetryOfCron is { } retriedCron)
            {
                var schedule = await ReadScheduleAsync(scope.ServiceProvider, envelope.JobId, envelope.FlowId, envelope.TriggerKey).ConfigureAwait(false);
                if (schedule.Authority == ScheduleAuthority.Inactive)
                {
                    await HandBackAsync(args, envelope).ConfigureAwait(false);
                    return;
                }

                ThrowIfUnreadable(schedule);

                // The run was due before the delay. A deploy that has changed the cron since does not take it back; somebody who has set another one, or that of the manifest again, does.
                if (schedule.Authority == ScheduleAuthority.Muted
                    || (schedule.Cron is not null && !ServiceBusRecurringTriggerHub.IsSameCron(schedule.Cron, retriedCron) && (schedule.IsOverridden || schedule.ChangedAt > envelope.ScheduledFor)))
                {
                    LogTickDropped(_logger, Sanitize(envelope.JobId), envelope.ScheduledFor, "its run was delayed, and the schedule was paused, disabled or changed since");
                    await args.CompleteMessageAsync(args.Message, CancellationToken.None).ConfigureAwait(false);
                    return;
                }
            }

            if (recurring)
            {
                var schedule = await ReadScheduleAsync(scope.ServiceProvider, envelope.JobId, envelope.FlowId, envelope.TriggerKey).ConfigureAwait(false);
                var action = Decide(schedule, envelope);
                if (action == TickAction.HandBack)
                {
                    await HandBackAsync(args, envelope).ConfigureAwait(false);
                    return;
                }

                if (action == TickAction.Drop)
                {
                    // Completing without a successor ends this chain; the job's current chain (if any) is a
                    // different message stream.
                    await args.CompleteMessageAsync(args.Message, CancellationToken.None).ConfigureAwait(false);
                    return;
                }

                // Self-perpetuate first: schedule the next firing BEFORE completing the current
                // message. If ScheduleNextAsync throws (transient SB error), abandon-redeliver lets
                // us retry on the same message — this is what protects the cron loop from going dark
                // forever after a single broker blip. If we crash AFTER scheduling but BEFORE
                // CompleteMessageAsync, the message is redelivered and the next fire is not enqueued twice:
                // this process knows that it was sent, and duplicate detection discards the copy of another one.
                //
                // v1.22.0 cron-drift fix: compute the next fire from envelope.ScheduledFor (the
                // tick we just consumed), not from the consumer's wall-clock. Otherwise a backlogged
                // consumer skips ticks. Clamp to "now or later" so a cron whose schedule already
                // passed (e.g. processed late) still fires the upcoming tick rather than the past one.
                var fromInstant = envelope.ScheduledFor == default
                    ? _timeProvider.GetUtcNow()
                    : envelope.ScheduledFor;
                var nextFire = ServiceBusRecurringTriggerHub.ComputeNext(envelope.Cron, fromInstant);
                if (nextFire <= _timeProvider.GetUtcNow())
                {
                    nextFire = ServiceBusRecurringTriggerHub.ComputeNext(envelope.Cron, _timeProvider.GetUtcNow());
                }
                if (nextFire < DateTimeOffset.MaxValue)
                {
                    await _hub.ScheduleSuccessorAsync(envelope, nextFire).ConfigureAwait(false);
                }

                perpetuated = true;

                if (action == TickAction.Perpetuate)
                {
                    // Muted (paused / disabled): the successor is scheduled, no run is started.
                    LogTickMuted(_logger, Sanitize(envelope.JobId), envelope.ScheduledFor);
                    await args.CompleteMessageAsync(args.Message, CancellationToken.None).ConfigureAwait(false);
                    return;
                }

                // The chain goes on. Whether this run may start is asked again when the message comes back.
                ThrowIfUnreadable(schedule);
            }

            var runner = scope.ServiceProvider.GetRequiredService<IServiceBusFlowRunner>();
            await runner.TriggerByScheduleAsync(envelope.FlowId, envelope.TriggerKey, envelope.TickId, CancellationToken.None)
                        .ConfigureAwait(false);
            _hub.NoteFireResult(envelope.JobId, "Succeeded", _timeProvider.GetUtcNow(), recurring ? envelope.ScheduledFor : null);
            await args.CompleteMessageAsync(args.Message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not null)
        {
            // Cancellation included: no token is passed, so it is a driver's or the SDK's own timeout.
            _hub.NoteFireResult(envelope.JobId, "Failed", _timeProvider.GetUtcNow());
            LogFireFailed(_logger, ex, Sanitize(envelope.JobId), envelope.FlowId, Sanitize(envelope.TriggerKey));
            if (!await TryBringBackLaterAsync(args, envelope, runOnly: perpetuated || !recurring).ConfigureAwait(false))
            {
                await args.AbandonMessageAsync(args.Message, propertiesToModify: null, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Returns a tick this process has no schedule for to the queue, for a replica that has one; drops it once
    /// <see cref="DelayedRedelivery"/> has no attempt left.
    /// </summary>
    /// <param name="args">The delivered message.</param>
    /// <param name="envelope">Its content.</param>
    private async Task HandBackAsync(ProcessMessageEventArgs args, CronEnvelope envelope)
    {
        if (await TryBringBackLaterAsync(args, envelope, runOnly: string.IsNullOrEmpty(envelope.Cron)).ConfigureAwait(false))
        {
            return;
        }

        _ = DelayedRedelivery.IsDue(args.Message, _options.MaxDeliveryCount, out var attempt);
        if (attempt <= DelayedRedelivery.MaxDelayedDeliveries)
        {
            await args.AbandonMessageAsync(args.Message, propertiesToModify: null, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        LogTickDropped(_logger, Sanitize(envelope.JobId), envelope.ScheduledFor, "its flow no longer declares the cron trigger");
        await args.CompleteMessageAsync(args.Message, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Schedules a copy of a message that keeps failing and completes the original; see <see cref="DelayedRedelivery"/>.</summary>
    /// <param name="args">The delivered message.</param>
    /// <param name="envelope">Its content.</param>
    /// <param name="runOnly">Whether only the run is missing; see <see cref="ServiceBusRecurringTriggerHub.BringBackLaterAsync"/>.</param>
    /// <returns><see langword="false"/> when no copy was scheduled: it is too early for one, there were enough, or it could not be sent.</returns>
    private async Task<bool> TryBringBackLaterAsync(ProcessMessageEventArgs args, CronEnvelope envelope, bool runOnly)
    {
        if (!DelayedRedelivery.IsDue(args.Message, _options.MaxDeliveryCount, out var attempt))
        {
            return false;
        }

        try
        {
            await _hub.BringBackLaterAsync(args.Message, envelope, attempt, runOnly).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogBringBackFailed(_logger, ex, Sanitize(envelope.JobId), envelope.ScheduledFor);
            return false;
        }

        LogBroughtBackLater(_logger, Sanitize(envelope.JobId), envelope.ScheduledFor, DelayedRedelivery.DelayFor(attempt), attempt);
        await args.CompleteMessageAsync(args.Message, CancellationToken.None).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Decides whether a recurring tick fires, is kept alive without a run, or is dropped; see the class remarks.
    /// </summary>
    /// <param name="schedule">What the shared state says.</param>
    /// <param name="envelope">The recurring tick.</param>
    /// <returns>What the consumer does with the tick.</returns>
    private TickAction Decide(Schedule schedule, CronEnvelope envelope)
    {
        var authority = schedule.Authority;
        if (authority == ScheduleAuthority.Inactive)
        {
            // This process does not know the schedule. Either it was removed for good, or this replica is the older one of a
            // rolling deployment and a newer one has just added it. Completing the tick here ended the new schedule.
            _hub.Remove(envelope.JobId);
            return TickAction.HandBack;
        }

        if (schedule.Cron is { } current && !ServiceBusRecurringTriggerHub.IsSameCron(current, envelope.Cron))
        {
            // The schedule runs on another cron: this tick belongs to a replaced chain. Every replica
            // sharing the store reaches the same answer, so a replica that has not yet seen the new chain does
            // not fire (and perpetuate) the old one. Whoever changed the cron has started the right chain; if that went wrong, CheckChainsAsync does.
            _hub.CorrectCron(envelope.JobId, current);
            LogTickDropped(_logger, Sanitize(envelope.JobId), envelope.ScheduledFor, "its cron is not the one of the schedule any more (the chain was replaced)");
            return TickAction.Drop;
        }

        // Muted and Active both register the job from the tick where this process does not hold it: the shared
        // state is the authority, and this tick's chain is the one every replica must keep.
        var muted = authority == ScheduleAuthority.Muted;
        var verdict = _hub.ObserveTick(
            envelope,
            registerIfMissing: authority is ScheduleAuthority.Active or ScheduleAuthority.Muted,
            paused: authority == ScheduleAuthority.Unknown ? null : muted,
            isCurrent: schedule.Cron is not null);
        switch (verdict)
        {
            case ServiceBusRecurringTriggerHub.TickVerdict.Current:
                return muted ? TickAction.Perpetuate : TickAction.Fire;
            case ServiceBusRecurringTriggerHub.TickVerdict.CurrentMuted:
                return TickAction.Perpetuate;
            case ServiceBusRecurringTriggerHub.TickVerdict.NotRegistered when schedule.IsUnreadable:
                // Paused here, or never known: only the store could tell. Dropping it would end a schedule that may be on.
                ThrowIfUnreadable(schedule);
                return TickAction.Drop;
            case ServiceBusRecurringTriggerHub.TickVerdict.NotRegistered:
                LogTickDropped(_logger, Sanitize(envelope.JobId), envelope.ScheduledFor, "the job is not registered (paused or removed)");
                return TickAction.Drop;
            case ServiceBusRecurringTriggerHub.TickVerdict.Superseded:
                LogTickDropped(_logger, Sanitize(envelope.JobId), envelope.ScheduledFor, "it belongs to a chain the job has replaced (cron change, restart or resume)");
                return TickAction.Drop;
            default:
                LogTickDropped(_logger, Sanitize(envelope.JobId), envelope.ScheduledFor, "this tick already fired");
                return TickAction.Drop;
        }
    }

    /// <summary>What the shared state says about a schedule.</summary>
    /// <param name="Authority">Whether it runs, and who can tell.</param>
    /// <param name="Cron">The cron that it runs on; <see langword="null"/> when only this process's registration knows it, or there is none that parses.</param>
    /// <param name="IsOverridden">Whether somebody has set that cron, in place of the one in the manifest.</param>
    /// <param name="ChangedAt">When somebody last paused, resumed or changed the schedule, if ever.</param>
    /// <param name="IsUnreadable">Whether the store did not answer.</param>
    private readonly record struct Schedule(ScheduleAuthority Authority, string? Cron = null, bool IsOverridden = false, DateTimeOffset? ChangedAt = null, bool IsUnreadable = false);

    // A schedule may have been paused on another replica, and this one would not know. The message is delivered again, or comes back later.
    private static void ThrowIfUnreadable(Schedule schedule)
    {
        if (schedule.IsUnreadable)
        {
            throw new InvalidOperationException("The state of the schedule could not be read, so it is not known whether it is paused. The run is started when the state can be read.");
        }
    }

    /// <summary>
    /// Reads the shared, persisted view of a schedule: the flow registry, the flow's enabled flag and stored manifest and — with
    /// <see cref="FlowSchedulerOptions.PersistOverrides"/> — the dashboard's pause state and cron override.
    /// </summary>
    /// <param name="services">The scope to resolve the stores from.</param>
    /// <param name="jobId">The job, as the message names it; for the log.</param>
    /// <param name="flowId">Its flow.</param>
    /// <param name="triggerKey">Its cron trigger.</param>
    /// <returns>
    /// <see cref="ScheduleAuthority.Inactive"/> when the flow does not declare the trigger in this process;
    /// <see cref="ScheduleAuthority.Muted"/> when the flow is disabled or the job paused;
    /// <see cref="ScheduleAuthority.Active"/> when the shared state says the job is live;
    /// <see cref="ScheduleAuthority.Unknown"/> when only this process's registration can decide (no shared
    /// pause state, services missing, or the store unreachable).
    /// </returns>
    /// <remarks>
    /// The cron is the override if there is one, else that of the stored manifest: the version that was started last has written it, and every replica reads the same. During a rolling deploy
    /// a replica of the older version keeps the schedule of the newer one alive, and the other way round after a rollback.
    /// Two store reads per recurring tick (flow record, schedule state) — cron-rate, not step-rate.
    /// </remarks>
    private async Task<Schedule> ReadScheduleAsync(IServiceProvider services, string jobId, Guid flowId, string triggerKey)
    {
        var flows = services.GetService<FlowRegistry>();
        var flowStore = services.GetService<IFlowStore>();
        if (flows is null || flowStore is null)
        {
            return new Schedule(ScheduleAuthority.Unknown);
        }

        if (!flows.TryGetFlow(flowId, out var flow)
            || !flow.Manifest.Triggers.TryGetValue(triggerKey, out var trigger)
            || trigger.Type != TriggerType.Cron
            || !trigger.TryGetCronExpression(out var ownCron))
        {
            return new Schedule(ScheduleAuthority.Inactive);
        }

        try
        {
            var record = await flowStore.GetByIdAsync(flowId).ConfigureAwait(false);
            var disabled = record is { IsEnabled: false };

            var schedulerOptions = services.GetService<FlowSchedulerOptions>();
            var stateStore = services.GetService<IFlowScheduleStateStore>();
            if (schedulerOptions is not { PersistOverrides: true } || stateStore is null)
            {
                // The pause state is process-local: only this process's registration knows it. The enabled flag
                // is still shared.
                return new Schedule(disabled ? ScheduleAuthority.Muted : ScheduleAuthority.Unknown);
            }

            // Not by the id in the message: up to 2.3 an id with an upper-case GUID made a chain of its own, and the pause is stored under the right one.
            return Judge(record, await stateStore.GetAsync(RecurringTriggerJobId.Create(flowId, triggerKey)).ConfigureAwait(false), triggerKey, ownCron);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogAuthorityUnavailable(_logger, ex, Sanitize(jobId));
            return new Schedule(ScheduleAuthority.Unknown, IsUnreadable: true);
        }
    }

    private Schedule Judge(FlowDefinitionRecord? record, FlowScheduleState? state, string triggerKey, string ownCron)
    {
        // An unparseable override is ignored, as the startup sync ignores it.
        var isOverridden = !string.IsNullOrWhiteSpace(state?.CronOverride) && IsParseable(state.CronOverride);
        var cron = isOverridden ? state!.CronOverride! : CronOfManifest(record?.ManifestJson, triggerKey) is { } stored && IsParseable(stored) ? stored : IsParseable(ownCron) ? ownCron : null;
        return new Schedule(record is { IsEnabled: false } || state?.IsPaused == true ? ScheduleAuthority.Muted : ScheduleAuthority.Active, cron, isOverridden, state?.UpdatedAtUtc);
    }

    private static string? CronOfManifest(string? manifestJson, string triggerKey)
    {
        try
        {
            return manifestJson is not null
                && JsonNode.Parse(manifestJson) is JsonObject manifest
                && (manifest["triggers"] ?? manifest["Triggers"]) is JsonObject triggers
                && triggers[triggerKey] is JsonObject trigger
                && (trigger["inputs"] ?? trigger["Inputs"]) is JsonObject inputs
                && inputs["cronExpression"] is JsonValue value
                && value.TryGetValue<string>(out var cron)
                ? cron
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private bool IsParseable(string cron)
    {
        try
        {
            ServiceBusRecurringTriggerHub.ComputeNext(cron, _timeProvider.GetUtcNow());
            return true;
        }
        catch (Cronos.CronFormatException)
        {
            return false;
        }
    }

    private Task OnErrorAsync(ProcessErrorEventArgs args)
    {
        LogProcessorError(_logger, args.Exception, args.ErrorSource.ToString(), args.EntityPath);
        return Task.CompletedTask;
    }

    private static string Sanitize(string value) => value.Replace('\r', '_').Replace('\n', '_');

    [LoggerMessage(EventId = 3150, Level = LogLevel.Error, Message = "Failed to deserialise cron message {MessageId}; dead-lettering.")]
    private static partial void LogDeserialisationFailed(ILogger logger, Exception ex, string messageId);

    [LoggerMessage(EventId = 3151, Level = LogLevel.Error, Message = "Cron firing failed for {JobId} (Flow={FlowId}, TriggerKey={TriggerKey}).")]
    private static partial void LogFireFailed(ILogger logger, Exception ex, string jobId, Guid flowId, string triggerKey);

    [LoggerMessage(EventId = 3152, Level = LogLevel.Information, Message = "Dropped cron tick for {JobId} scheduled for {ScheduledFor:O}: {Reason}.")]
    private static partial void LogTickDropped(ILogger logger, string jobId, DateTimeOffset scheduledFor, string reason);

    [LoggerMessage(EventId = 3153, Level = LogLevel.Warning, Message = "Could not read the persisted schedule state for {JobId}; deciding the cron tick on this process's registration only.")]
    private static partial void LogAuthorityUnavailable(ILogger logger, Exception ex, string jobId);

    [LoggerMessage(EventId = 3154, Level = LogLevel.Error, Message = "Service Bus cron processor error (Source={Source}, Entity={Entity}).")]
    private static partial void LogProcessorError(ILogger logger, Exception ex, string source, string entity);

    [LoggerMessage(EventId = 3155, Level = LogLevel.Debug, Message = "Cron tick for {JobId} scheduled for {ScheduledFor:O} started no run (the schedule is paused, its flow disabled, or the instant already fired); its chain is kept alive.")]
    private static partial void LogTickMuted(ILogger logger, string jobId, DateTimeOffset scheduledFor);

    [LoggerMessage(EventId = 3170, Level = LogLevel.Warning, Message = "Cron tick for {JobId} scheduled for {ScheduledFor:O} could not be handled; it is tried again in {Delay} (delayed delivery {Attempt}).")]
    private static partial void LogBroughtBackLater(ILogger logger, string jobId, DateTimeOffset scheduledFor, TimeSpan delay, int attempt);

    [LoggerMessage(EventId = 3171, Level = LogLevel.Warning, Message = "Cron tick for {JobId} scheduled for {ScheduledFor:O} could not be handled and could not be scheduled for later; abandoning it.")]
    private static partial void LogBringBackFailed(ILogger logger, Exception ex, string jobId, DateTimeOffset scheduledFor);

    [LoggerMessage(EventId = 3172, Level = LogLevel.Warning, Message = "The check for recurring jobs without a tick on the cron queue failed; it runs again in a minute.")]
    private static partial void LogChainCheckFailed(ILogger logger, Exception ex);

    /// <summary>What the consumer does with a recurring tick.</summary>
    private enum TickAction
    {
        /// <summary>Schedule the successor and start a run.</summary>
        Fire,

        /// <summary>Schedule the successor without starting a run (the job is paused or its flow disabled).</summary>
        Perpetuate,

        /// <summary>Return the tick to the queue for a replica that knows its schedule.</summary>
        HandBack,

        /// <summary>Complete the tick without a run and without a successor, ending its chain.</summary>
        Drop,
    }

    /// <summary>What the shared, persisted state says about a recurring job.</summary>
    private enum ScheduleAuthority
    {
        /// <summary>No shared view is available; this process's registration decides.</summary>
        Unknown,

        /// <summary>The shared state says the job is live.</summary>
        Active,

        /// <summary>This process's flows do not declare the trigger.</summary>
        Inactive,

        /// <summary>
        /// The shared state says the job is paused or its flow disabled: no run, but the chain is kept alive so a
        /// resume on any replica needs no new one.
        /// </summary>
        Muted,
    }
}
