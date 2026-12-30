using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Cronos;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.ServiceBus;

/// <summary>
/// Single-class implementation of <see cref="IRecurringTriggerDispatcher"/> and
/// <see cref="IRecurringTriggerInspector"/> for the Service Bus runtime; effective-cron resolution
/// is Core's <c>RecurringTriggerSync</c>, which calls <see cref="RegisterOrUpdate"/> /
/// <see cref="Remove(string)"/>. Schedules cron-trigger fires as
/// <see cref="ServiceBusMessage.ScheduledEnqueueTime">scheduled messages</see>
/// on the cron queue; the consumer (<see cref="ServiceBusCronProcessorHostedService"/>)
/// drains them, calls the engine, and self-perpetuates the next fire.
/// </summary>
/// <remarks>
/// <para>
/// Each job is ONE self-perpetuating chain of scheduled messages. A chain is identified by its epoch
/// (<see cref="CronEnvelope.ChainEpoch"/>): the instant of its first tick, raised above every epoch the hub has
/// seen for the job, carried unchanged by every tick the chain perpetuates. The hub keeps exactly one chain
/// alive per job:
/// </para>
/// <list type="bullet">
///   <item>Re-registering a job with the cron it already runs on looks for its tick on the queue and schedules one only
///         when there is none. The registration alone does not prove that the chain is alive: its first tick may not have
///         been sent, or another replica may have replaced the chain and this one is asked to change it back.</item>
///   <item><see cref="ReconcileAsync"/>, which the consumer calls once a minute where the state of the schedules is shared, starts a chain for every
///         schedule that has none on its cron. Whatever ended a chain, the schedule fires again a few minutes later instead of after the next restart.</item>
///   <item>Registering a different cron cancels the pending tick this process knows about and seeds a new
///         chain with a higher epoch; the consumer drops any tick of an older chain it still receives
///         (<see cref="ObserveTick"/>), and a replica that receives a tick of a NEWER chain than it knows
///         follows that chain, so replicas converge on the latest chain without shared state.</item>
///   <item>On the first registration after a process start (the startup sync) the hub peeks the cron queue
///         once and ADOPTS a tick the previous process left for the same job and cron instead of seeding a
///         second one. Without that, every restart seeded a tick for the same instant under the same
///         message id, and the queue's duplicate detection (10-minute window) could only absorb it when the
///         surviving tick had been sent less than 10 minutes earlier — any schedule with a longer period
///         fired twice after each restart.</item>
///   <item>Registering a job this process does not hold after startup (a resume or re-enable) peeks the queue
///         afresh and adopts the job's live tick the same way. A pause or disable keeps the chain alive, muted
///         (see <see cref="ServiceBusCronProcessorHostedService"/>), and <see cref="Remove"/> forgets the job here
///         without cancelling its tick, so exactly one chain survives a pause and resume made on any replicas.</item>
/// </list>
/// <para>
/// Multi-replica safety: Service Bus delivers each scheduled message exactly once to a single consumer, so
/// two replicas competing on the same queue cannot fire the same cron tick twice. Replicas starting together
/// both see (and adopt) the same surviving tick; with none, they seed the same
/// <c>{flowId}:{triggerKey}:{nextFire}</c> message id at the same moment, which duplicate detection absorbs.
/// </para>
/// </remarks>
internal sealed partial class ServiceBusRecurringTriggerHub
    : IRecurringTriggerDispatcher, IRecurringTriggerInspector, IAsyncDisposable
{
    private const int PeekPageSize = 250;
    private const int MaxInventoryMessages = 10_000;
    private static readonly TimeSpan InventoryTimeout = TimeSpan.FromSeconds(30);

    private readonly ServiceBusClient _client;
    private readonly ServiceBusRuntimeOptions _options;
    private readonly ILogger<ServiceBusRecurringTriggerHub> _logger;
    private readonly TimeProvider _timeProvider;

    private readonly ConcurrentDictionary<string, JobState> _jobs = new(StringComparer.Ordinal);

    // Highest chain epoch seen per job. Kept apart from _jobs so that Remove (a pause) does not forget it:
    // a chain seeded on resume must still outrank every tick of the chain the pause stopped.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _latestEpoch = new(StringComparer.Ordinal);
    private readonly Lazy<ServiceBusSender> _sender;

    // The last tick that this process has put on the queue for each job (ScheduleSuccessorAsync). Bounded by the number of jobs.
    private readonly ConcurrentDictionary<string, SentTick> _lastSent = new(StringComparer.Ordinal);

    // Checks in a row that found a schedule without a tick (ReconcileAsync). Bounded by the cron triggers of the registered flows.
    private readonly ConcurrentDictionary<string, int> _checksWithoutTick = new(StringComparer.Ordinal);

    // Startup adoption: ticks found on the cron queue by the one peek made when the first job registers, keyed
    // by job id. Consulted only for registrations made before the consumer starts processing
    // (CompleteStartupAsync) — afterwards the snapshot is stale, because the consumer completes ticks.
    private readonly Lock _startupGate = new();
    private readonly List<Task> _startupSeeds = new();
    private Task<Inventory>? _inventory;
    private bool _startupComplete;

    /// <summary>Initialises the hub.</summary>
    public ServiceBusRecurringTriggerHub(
        ServiceBusClient client,
        ServiceBusRuntimeOptions options,
        ILogger<ServiceBusRecurringTriggerHub> logger,
        TimeProvider? timeProvider = null)
    {
        _client = client;
        _options = options;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _sender = new Lazy<ServiceBusSender>(() => _client.CreateSender(_options.CronQueueName));
    }

    // ── IRecurringTriggerDispatcher ──────────────────────────────────────────

    /// <inheritdoc/>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="cronExpression"/> cannot be parsed; the job is left exactly as it was.
    /// </exception>
    public void RegisterOrUpdate(string jobId, Guid flowId, string triggerKey, string cronExpression)
    {
        // Parse before touching any state: a rejected expression must leave a live job on its previous chain.
        var nextFire = ParseAndComputeNext(cronExpression, _timeProvider.GetUtcNow());
        var neverFires = nextFire == DateTimeOffset.MaxValue;

        long? supersededSequence = null;
        var seed = false;
        var adoptFromInventory = false;
        var onlyIfMissing = false;
        var startupRegistration = false;
        DateTimeOffset epoch = default;
        DateTimeOffset? previousEpoch = null;
        lock (_startupGate)
        {
            if (_jobs.TryGetValue(jobId, out var existing))
            {
                existing.FlowId = flowId;
                existing.TriggerKey = triggerKey;
                existing.Paused = false;
                if (!string.Equals(existing.EffectiveCron, cronExpression, StringComparison.Ordinal))
                {
                    // A different schedule: retire the chain this process knows about, start the new one.
                    supersededSequence = existing.LastSequenceNumber;
                    existing.LastSequenceNumber = null;
                    existing.EffectiveCron = cronExpression;
                    existing.NextExecution = nextFire;
                    if (!neverFires)
                    {
                        epoch = NextEpochLocked(jobId, nextFire, out previousEpoch);
                        seed = true;
                    }
                }
                else if (_startupComplete)
                {
                    seed = true;
                    adoptFromInventory = true;
                    onlyIfMissing = true;
                }
            }
            else
            {
                _jobs[jobId] = new JobState
                {
                    FlowId = flowId,
                    TriggerKey = triggerKey,
                    EffectiveCron = cronExpression,
                    NextExecution = nextFire,
                };
                // Not held here — but its chain may well be alive: a pause or disable keeps it running muted, and
                // the pause, the resume and the tick that last perpetuated it may each have landed on a different
                // replica. Look on the queue before seeding: the startup snapshot while the host starts, a fresh
                // peek afterwards (a resume, a re-enable). Seeding blindly here started a second chain.
                seed = true;
                adoptFromInventory = true;
                startupRegistration = !_startupComplete;
            }
        }

        if (supersededSequence is { } seq)
        {
            _ = TryCancelScheduledAsync(seq);
        }

        if (neverFires)
        {
            // "0 0 31 2 *". There is no instant to schedule, and one at the end of time would outrank every later chain.
            LogRegistered(_logger, Sanitize(jobId), Sanitize(cronExpression));
            return;
        }

        if (!seed)
        {
            // Same job, same cron, while the host starts: the first registration is already looking for its chain.
            LogRegistrationUnchanged(_logger, Sanitize(jobId));
            return;
        }

        // Fire-and-forget — keeping RegisterOrUpdate synchronous matches the PeriodicTimer dispatcher's
        // signature. ScheduleNextAsync throws on failure so the self-perpetuating consumer can redeliver; for
        // the registration-time call we log and continue, since the next sync re-attempts.
        var seeding = SeedAsync(jobId, flowId, triggerKey, cronExpression, nextFire, epoch, previousEpoch, adoptFromInventory, startupRegistration, onlyIfMissing);
        if (startupRegistration)
        {
            lock (_startupGate)
            {
                _startupSeeds.Add(seeding);
            }
        }

        LogRegistered(_logger, Sanitize(jobId), Sanitize(cronExpression));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Forgets the job in this process only; the pending tick is NOT cancelled. Remove is how a pause and a
    /// disable reach the runtime, and with shared schedule state the consumer keeps such a job's chain alive
    /// without starting runs, so a resume or re-enable on any replica finds it. Cancelling the tick here ended
    /// that chain while the other replicas still held the job — a resume there saw "same cron, chain alive",
    /// seeded nothing, and the schedule never fired again. A job whose flow no longer declares the trigger has its
    /// chain ended by the consumer at the next tick.
    /// </remarks>
    public void Remove(string jobId)
    {
        if (_jobs.TryRemove(jobId, out _))
        {
            LogRemoved(_logger, Sanitize(jobId));
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Enqueues the one-off message with an EMPTY cron so the cron consumer
    /// (<see cref="ServiceBusCronProcessorHostedService.OnMessageAsync"/>) does NOT self-perpetuate
    /// a follow-up firing — its perpetuation branch only runs when <c>envelope.Cron</c> is non-empty.
    /// Passing <see cref="JobState.EffectiveCron"/> here would fork the schedule: the manual "Trigger now"
    /// message would spawn its own recurring chain on top of the existing one, firing the job twice
    /// forever. The already-scheduled chain keeps the recurrence alive, so the manual fire is purely additive.
    /// </remarks>
    public void TriggerOnce(string jobId)
    {
        // Schedule a one-off message for "now" — picked up immediately by the cron consumer.
        // cron: string.Empty => consumer fires once and does not perpetuate (see remarks).
        if (!TryBuildTriggerOnceMessage(jobId, out var flowId, out var triggerKey, out _))
        {
            return;
        }

        _ = EnqueueCronMessageAsync(
            jobId,
            flowId,
            triggerKey,
            cron: string.Empty,
            _timeProvider.GetUtcNow(),
            CancellationToken.None);
    }

    /// <summary>
    /// Resolves the registered job's identity for a one-off <see cref="TriggerOnce"/> fire and
    /// exposes the one-off <see cref="ServiceBusMessage"/> it would enqueue. Exists as a testable
    /// seam: the unit suite asserts that the produced message carries an EMPTY
    /// <see cref="CronEnvelope.Cron"/> so the cron consumer does not fork the recurring schedule.
    /// </summary>
    /// <param name="jobId">The registered job to fire once.</param>
    /// <param name="flowId">When found, the resolved flow id.</param>
    /// <param name="triggerKey">When found, the resolved trigger key.</param>
    /// <param name="message">When found, the one-off message (empty cron) that would be enqueued.</param>
    /// <returns><see langword="true"/> when the job is registered; otherwise <see langword="false"/>.</returns>
    internal bool TryBuildTriggerOnceMessage(string jobId, out Guid flowId, out string triggerKey, out ServiceBusMessage? message)
    {
        if (!_jobs.TryGetValue(jobId, out var state))
        {
            flowId = default;
            triggerKey = string.Empty;
            message = null;
            return false;
        }

        flowId = state.FlowId;
        triggerKey = state.TriggerKey;
        var now = _timeProvider.GetUtcNow();
        message = BuildCronMessage(jobId, flowId, triggerKey, cron: string.Empty, now, now);
        return true;
    }

    /// <inheritdoc/>
    public Task EnqueueTriggerAsync(Guid flowId, string triggerKey, CancellationToken ct = default)
    {
        var jobId = RecurringTriggerJobId.Create(flowId, triggerKey);
        return EnqueueCronMessageAsync(jobId, flowId, triggerKey, cron: string.Empty, _timeProvider.GetUtcNow(), ct);
    }

    // ── IRecurringTriggerInspector ───────────────────────────────────────────

    /// <inheritdoc/>
    public Task<IReadOnlyList<RecurringTriggerInfo>> GetJobsAsync()
    {
        // A muted job (paused or disabled, its chain kept alive) is not an active schedule: the dashboard lists it
        // from the persisted pause state, as with every other runtime, which drops a paused job altogether.
        IReadOnlyList<RecurringTriggerInfo> result = _jobs
            .Where(kvp => !kvp.Value.Paused)
            .Select(kvp => new RecurringTriggerInfo(
                Id: kvp.Key,
                Cron: kvp.Value.EffectiveCron,
                NextExecution: kvp.Value.NextExecution.UtcDateTime,
                LastExecution: kvp.Value.LastExecution?.UtcDateTime,
                LastJobId: kvp.Value.LastJobId,
                LastJobState: kvp.Value.LastJobState,
                TimeZoneId: null))
            .ToList();
        return Task.FromResult(result);
    }

    // ── Internal helpers ─────────────────────────────────────────────────────

    /// <summary>
    /// Ends the startup phase: waits for the first-registration seeds (and the one queue peek they share) to
    /// finish, then discards the peeked snapshot so later registrations always seed.
    /// </summary>
    /// <returns>A task that completes once every startup seed has been scheduled or adopted.</returns>
    /// <remarks>
    /// The cron consumer calls this before it starts processing. From then on it completes ticks, so the
    /// snapshot could name a tick that no longer exists, and adopting it would leave the job without a chain.
    /// Each seed already handles its own failure; this wait cannot throw.
    /// </remarks>
    internal async Task CompleteStartupAsync()
    {
        Task[] pending;
        lock (_startupGate)
        {
            _startupComplete = true;
            pending = _startupSeeds.ToArray();
            _startupSeeds.Clear();
        }

        await Task.WhenAll(pending).ConfigureAwait(false);

        lock (_startupGate)
        {
            _inventory = null;
        }
    }

    /// <summary>
    /// Classifies a recurring tick the consumer received against the job's chain, adopting a newer chain when
    /// the tick belongs to one.
    /// </summary>
    /// <param name="envelope">The received recurring tick (non-empty <see cref="CronEnvelope.Cron"/>).</param>
    /// <param name="registerIfMissing">
    /// <see langword="true"/> when the persisted state is the authority for the job although this process has no
    /// registration for it (it was paused or disabled here and resumed, or its chain kept alive, elsewhere): the
    /// job is then registered from the tick, without seeding, so the chain every replica shares keeps running.
    /// </param>
    /// <param name="paused">
    /// What the persisted state says: <see langword="true"/> paused or disabled (the tick is muted),
    /// <see langword="false"/> live, <see langword="null"/> unknown (the registration's flag is left as it is).
    /// </param>
    /// <param name="isCurrent">
    /// Whether the shared state says that the job runs on the cron of this tick. Then the age of its chain does not matter: which chain is the right one is known, and this one is.
    /// </param>
    /// <returns>What the consumer must do with the tick.</returns>
    /// <remarks>
    /// O(1): one dictionary lookup and a few comparisons, under the hub's gate.
    /// The epoch of a chain is the instant of its first tick, so one that once ran on a monthly cron is "newer" than any that is started this month. With shared state, two chains on the right cron
    /// become one by themselves: both schedule their next tick under the newest epoch that is known (<see cref="EpochOf"/>), with the same message id.
    /// </remarks>
    internal TickVerdict ObserveTick(CronEnvelope envelope, bool registerIfMissing, bool? paused = null, bool isCurrent = false)
    {
        lock (_startupGate)
        {
            if (!_jobs.TryGetValue(envelope.JobId, out var state))
            {
                if (!registerIfMissing)
                {
                    return TickVerdict.NotRegistered;
                }

                state = new JobState
                {
                    FlowId = envelope.FlowId,
                    TriggerKey = envelope.TriggerKey,
                    EffectiveCron = envelope.Cron,
                    NextExecution = envelope.ScheduledFor,
                };
                _jobs[envelope.JobId] = state;
            }

            if (paused is { } isPaused)
            {
                state.Paused = isPaused;
            }

            if (isCurrent)
            {
                if (!string.Equals(state.EffectiveCron, envelope.Cron, StringComparison.Ordinal))
                {
                    state.EffectiveCron = envelope.Cron;
                    state.LastSequenceNumber = null;
                }

                if (!_latestEpoch.TryGetValue(envelope.JobId, out var newest) || envelope.ChainEpoch > newest)
                {
                    _latestEpoch[envelope.JobId] = envelope.ChainEpoch;
                }

                return state.LastFiredFor >= envelope.ScheduledFor ? TickVerdict.CurrentMuted : TickVerdict.Current;
            }

            if (_latestEpoch.TryGetValue(envelope.JobId, out var latest))
            {
                if (envelope.ChainEpoch < latest)
                {
                    return TickVerdict.Superseded;
                }

                if (envelope.ChainEpoch == latest
                    && !string.Equals(state.EffectiveCron, envelope.Cron, StringComparison.Ordinal))
                {
                    // Same epoch, different cron: only pre-epoch ticks (epoch unset) can collide like this.
                    // The job's registered cron is the current one.
                    return TickVerdict.Superseded;
                }
            }

            var newerChain = !_latestEpoch.TryGetValue(envelope.JobId, out latest) || envelope.ChainEpoch > latest;
            if (newerChain)
            {
                // A newer chain than this process knows — started by another replica (a dashboard edit there)
                // or by a newer deployment. Follow it: later ticks of the older chain are dropped here too.
                _latestEpoch[envelope.JobId] = envelope.ChainEpoch;
                if (!string.Equals(state.EffectiveCron, envelope.Cron, StringComparison.Ordinal))
                {
                    state.EffectiveCron = envelope.Cron;
                    state.LastSequenceNumber = null;
                }
            }

            if (state.LastFiredFor is { } fired && fired >= envelope.ScheduledFor)
            {
                // The older chain fired this instant already. Dropping the tick would end the newer chain, and the older one
                // is dropped from now on: the job would be left without any.
                return newerChain ? TickVerdict.CurrentMuted : TickVerdict.Duplicate;
            }

            // Whether the job is paused could not be read: it is as far as this process knows.
            return paused is null && state.Paused ? TickVerdict.CurrentMuted : TickVerdict.Current;
        }
    }

    /// <summary>
    /// Records observed execution metadata after the cron consumer fires the trigger.
    /// Called by <see cref="ServiceBusCronProcessorHostedService"/>.
    /// </summary>
    /// <param name="jobId">The job that fired.</param>
    /// <param name="state">The outcome shown on the dashboard (<c>Succeeded</c> / <c>Failed</c>).</param>
    /// <param name="firedAt">When the consumer fired it.</param>
    /// <param name="scheduledFor">
    /// The fired tick's scheduled instant, recorded on success so a redelivered copy is not fired again;
    /// <see langword="null"/> for a failure (the redelivery must retry) or a one-off fire.
    /// </param>
    internal void NoteFireResult(string jobId, string state, DateTimeOffset firedAt, DateTimeOffset? scheduledFor = null)
    {
        if (_jobs.TryGetValue(jobId, out var js))
        {
            js.LastExecution = firedAt;
            js.LastJobId = jobId;
            js.LastJobState = state;
            if (scheduledFor is { } tick && (js.LastFiredFor is not { } fired || tick > fired))
            {
                js.LastFiredFor = tick;
            }
        }
    }

    /// <summary>
    /// Schedules the NEXT cron firing for an already-registered job. Throws on enqueue failure
    /// so the caller (cron consumer) can abandon the current message and let Service Bus
    /// redeliver — the alternative of swallowing the error would silently kill the cron until
    /// host restart.
    /// </summary>
    /// <remarks>
    /// Short-circuits when <paramref name="jobId"/> is no longer in the hub's job map, so a job removed
    /// in this process with no shared state to say otherwise stops perpetuating (the v1.22 disabled-flow
    /// self-perpetuation bug). A disabled flow or a paused job whose state the store does share is
    /// different: the consumer registers it from the tick and keeps its chain alive on purpose, starting no
    /// run (see <see cref="ServiceBusCronProcessorHostedService"/>), so a re-enable or resume on any replica
    /// finds the chain running.
    /// </remarks>
    internal Task ScheduleNextAsync(
        string jobId,
        Guid flowId,
        string triggerKey,
        string cron,
        DateTimeOffset fireAt,
        CancellationToken ct)
        => ScheduleNextAsync(jobId, flowId, triggerKey, cron, fireAt, chainEpoch: default, ct);

    /// <summary>
    /// Schedules the next tick of the chain identified by <paramref name="chainEpoch"/>; see
    /// <see cref="ScheduleNextAsync(string, Guid, string, string, DateTimeOffset, CancellationToken)"/>.
    /// </summary>
    /// <param name="jobId">The registered job.</param>
    /// <param name="flowId">The job's flow.</param>
    /// <param name="triggerKey">The job's manifest trigger key.</param>
    /// <param name="cron">The chain's cron, embedded in the tick.</param>
    /// <param name="fireAt">When the tick fires.</param>
    /// <param name="chainEpoch">The chain's epoch, carried unchanged into the tick.</param>
    /// <param name="ct">Cancellation token for the broker call.</param>
    /// <returns>A task that completes once the tick is scheduled, or at once when the job is not registered.</returns>
    internal async Task ScheduleNextAsync(
        string jobId,
        Guid flowId,
        string triggerKey,
        string cron,
        DateTimeOffset fireAt,
        DateTimeOffset chainEpoch,
        CancellationToken ct)
    {
        // If the job has been removed (flow disabled / unregistered), do NOT schedule the next fire.
        // Without this check the cron consumer self-perpetuates indefinitely for disabled flows.
        if (!_jobs.ContainsKey(jobId))
        {
            LogScheduleNextSkipped(_logger, Sanitize(jobId));
            return;
        }

        var seq = await EnqueueCronMessageAsync(jobId, flowId, triggerKey, cron, fireAt, ct, chainEpoch).ConfigureAwait(false);
        if (seq is not { } s)
        {
            return;
        }

        _lastSent[jobId] = new SentTick(cron, fireAt, chainEpoch);
        if (_jobs.TryGetValue(jobId, out var js) && string.Equals(js.EffectiveCron, cron, StringComparison.Ordinal))
        {
            js.NextExecution = fireAt;
            js.LastSequenceNumber = s;
        }
    }

    /// <summary>Schedules the tick after one that was received, unless this process has done so already.</summary>
    /// <param name="tick">The tick that was received.</param>
    /// <param name="fireAt">When the next one fires.</param>
    /// <returns>A task that completes once the next tick is on the queue; it fails when it could not be sent.</returns>
    /// <remarks>
    /// A tick whose run could not be started is delivered again, and schedules its successor each time. The broker discards the second one only when the queue has duplicate detection. One that somebody has
    /// created without it kept every copy, and each copy did the same: a store that was away for a few minutes left hundreds of ticks for each instant, for good.
    /// Here every copy that this process receives comes down to one, so there is never more than one for each host.
    /// Whether that tick was cancelled since is not known here. Whoever cancels one starts another chain or keeps one (<see cref="RegisterOrUpdate"/>, <see cref="TryAdoptSurvivingTickAsync"/>); should that fail, the
    /// schedule is without a tick, as it is with duplicate detection, until <see cref="ReconcileAsync"/> starts it again (with <c>PersistOverrides</c>).
    /// O(1): one lookup.
    /// </remarks>
    internal Task ScheduleSuccessorAsync(CronEnvelope tick, DateTimeOffset fireAt)
    {
        var epoch = EpochOf(tick.JobId, tick.ChainEpoch);
        return _lastSent.TryGetValue(tick.JobId, out var sent) && sent.FireAt == fireAt && sent.ChainEpoch >= epoch && IsSameCron(sent.Cron, tick.Cron)
            ? Task.CompletedTask
            : ScheduleNextAsync(tick.JobId, tick.FlowId, tick.TriggerKey, tick.Cron, fireAt, epoch, CancellationToken.None);
    }

    /// <summary>
    /// Builds the <see cref="ServiceBusMessage"/> (and embedded <see cref="CronEnvelope"/>) for a
    /// cron firing without touching the sender. Extracted as an <c>internal static</c> seam so the
    /// unit suite can assert envelope semantics — most importantly that <see cref="TriggerOnce"/>
    /// emits an EMPTY <see cref="CronEnvelope.Cron"/> (one-off, no self-perpetuation) — without a
    /// live Service Bus connection.
    /// </summary>
    /// <param name="jobId">Stable scheduler job identifier.</param>
    /// <param name="flowId">Flow whose cron trigger should fire.</param>
    /// <param name="triggerKey">Manifest trigger key.</param>
    /// <param name="cron">
    /// Cron expression to embed. Pass <see cref="string.Empty"/> for a one-off fire so the consumer
    /// does not schedule a follow-up tick.
    /// </param>
    /// <param name="fireAt">UTC instant the message should fire.</param>
    /// <param name="now">Current UTC instant, used to decide whether to set <c>ScheduledEnqueueTime</c>.</param>
    /// <param name="chainEpoch">The epoch of the chain the tick belongs to; <see langword="default"/> for a one-off fire.</param>
    /// <returns>A fully-populated message ready to hand to <c>ScheduleMessageAsync</c>.</returns>
    internal static ServiceBusMessage BuildCronMessage(
        string jobId,
        Guid flowId,
        string triggerKey,
        string cron,
        DateTimeOffset fireAt,
        DateTimeOffset now,
        DateTimeOffset chainEpoch = default)
    {
        var envelope = new CronEnvelope
        {
            FlowId = flowId,
            TriggerKey = triggerKey,
            Cron = cron,
            ScheduledFor = fireAt,
            JobId = jobId,
            ChainEpoch = chainEpoch,
        };
        var msg = new ServiceBusMessage(JsonSerializer.SerializeToUtf8Bytes(envelope))
        {
            // Deterministic id, so the same tick of the same chain scheduled twice (a redelivered tick
            // perpetuated again, replicas seeding the same chain at once) collapses under duplicate detection.
            // A recurring tick's id carries its chain epoch: without it a new chain whose first tick falls on
            // the same instant as the replaced chain's pending tick (a cron change to "*/2" while "* * * * *"
            // has 12:20 scheduled) got the same id, the broker discarded it as a duplicate, and once the old
            // tick was cancelled or dropped the job had no chain left. One-off fires keep the plain form.
            MessageId = FitMessageId(flowId, string.IsNullOrEmpty(cron) ? envelope.TickId : $"{envelope.TickId}:{chainEpoch.UtcTicks}"),
            ContentType = "application/json",
            Subject = jobId,
        };
        msg.ApplicationProperties["FlowId"] = flowId.ToString();
        msg.ApplicationProperties["TriggerKey"] = triggerKey;
        msg.ApplicationProperties["JobId"] = jobId;

        if (fireAt > now)
        {
            msg.ScheduledEnqueueTime = fireAt;
        }

        return msg;
    }

    /// <summary>
    /// Returns <paramref name="id"/>, or a digest of it when it is longer than the 128 characters Service Bus allows. A
    /// trigger key of more than 43 characters makes it so, and the tick could not be scheduled at all.
    /// </summary>
    /// <param name="flowId">The flow, kept readable in front of the digest.</param>
    /// <param name="id">The full id; equal ids give equal results.</param>
    /// <returns>An id the broker accepts.</returns>
    private static string FitMessageId(Guid flowId, string id)
        => id.Length <= ServiceBusStepDispatcher.MaxMessageIdLength
            ? id
            : $"{flowId}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))}";

    /// <summary>
    /// Schedules <paramref name="message"/>, which could not be handled, for later; see <see cref="DelayedRedelivery"/>.
    /// </summary>
    /// <param name="message">The message to bring back.</param>
    /// <param name="envelope">Its content.</param>
    /// <param name="attempt">The 1-based number of the delayed copy.</param>
    /// <param name="runOnly">
    /// <see langword="true"/> when the tick has scheduled its successor and only its run is missing; <see langword="false"/>
    /// to bring the whole tick back.
    /// </param>
    /// <returns>A task that completes once the copy is scheduled; it fails when it could not be.</returns>
    /// <remarks>
    /// The copy keeps <see cref="CronEnvelope.TickId"/>, so it cannot start a second run. Its message id is deterministic: when
    /// the original could not be completed afterwards and is handled again, the broker discards the second copy.
    /// </remarks>
    internal Task BringBackLaterAsync(ServiceBusReceivedMessage message, CronEnvelope envelope, int attempt, bool runOnly)
    {
        var copy = new ServiceBusMessage(message)
        {
            MessageId = FitMessageId(envelope.FlowId, $"{envelope.TickId}:{envelope.ChainEpoch.UtcTicks}:{(runOnly ? "run" : "tick")}:{attempt}"),
        };
        if (runOnly && !string.IsNullOrEmpty(envelope.Cron))
        {
            copy.Body = BinaryData.FromBytes(JsonSerializer.SerializeToUtf8Bytes(new CronEnvelope
            {
                FlowId = envelope.FlowId,
                TriggerKey = envelope.TriggerKey,
                Cron = string.Empty,
                RetryOfCron = envelope.Cron,
                ScheduledFor = envelope.ScheduledFor,
                JobId = envelope.JobId,
                ChainEpoch = envelope.ChainEpoch,
            }));
        }

        copy.ApplicationProperties[DelayedRedelivery.AttemptProperty] = attempt;
        return _sender.Value.ScheduleMessageAsync(copy, _timeProvider.GetUtcNow() + DelayedRedelivery.DelayFor(attempt), CancellationToken.None);
    }

    /// <summary>The newest epoch that is known for a job, which the next tick of any of its chains carries.</summary>
    /// <param name="jobId">The job.</param>
    /// <param name="epoch">The epoch of the chain that schedules its next tick.</param>
    /// <returns>The later one.</returns>
    internal DateTimeOffset EpochOf(string jobId, DateTimeOffset epoch)
        => _latestEpoch.TryGetValue(jobId, out var newest) && newest > epoch ? newest : epoch;

    /// <summary>Takes over the cron that the shared state has for a job, where this process holds the job on another one.</summary>
    /// <param name="jobId">The job; ignored when this process does not hold it.</param>
    /// <param name="cron">Its cron.</param>
    internal void CorrectCron(string jobId, string cron)
    {
        lock (_startupGate)
        {
            if (_jobs.TryGetValue(jobId, out var state) && !IsSameCron(state.EffectiveCron, cron))
            {
                state.EffectiveCron = cron;
                state.NextExecution = ComputeNext(cron, _timeProvider.GetUtcNow());
                state.LastSequenceNumber = null;
            }
        }
    }

    private readonly record struct SentTick(string Cron, DateTimeOffset FireAt, DateTimeOffset ChainEpoch);

    /// <summary>A schedule as the shared state has it.</summary>
    /// <param name="JobId">The job.</param>
    /// <param name="FlowId">Its flow.</param>
    /// <param name="TriggerKey">Its cron trigger.</param>
    /// <param name="Cron">The cron that it runs on.</param>
    /// <param name="IsOn">Whether it starts runs; not while it is paused or its flow is disabled.</param>
    internal readonly record struct SharedSchedule(string JobId, Guid FlowId, string TriggerKey, string Cron, bool IsOn);

    /// <summary>Two crons are the same schedule when they differ only in spaces at the ends.</summary>
    /// <param name="one">A cron.</param>
    /// <param name="other">Another one.</param>
    /// <returns>Whether they are the same.</returns>
    internal static bool IsSameCron(string? one, string? other) => one.AsSpan().Trim().SequenceEqual(other.AsSpan().Trim());

    /// <summary>
    /// Compares the schedules of the shared state with the ticks on the cron queue, and starts a chain for each schedule that is on and has no tick on its cron.
    /// </summary>
    /// <param name="schedules">Every schedule of the flows that this process knows.</param>
    /// <returns>A task that completes once every schedule was checked; it does not fail.</returns>
    /// <remarks>
    /// <para>
    /// A schedule is one message that schedules its successor, so whatever loses that message ends the schedule for good, and
    /// nothing shows it: the dashboard still lists the job with a next execution. This is the safety net under all of those: a broker that was away when the cron was
    /// changed, a host that has started the wrong chain from what it remembered, one that has stopped with the only registration.
    /// </para>
    /// <para>
    /// A tick is on the queue at every moment of a live chain, also while a replica is firing it, because the successor is
    /// scheduled before the tick is completed. Only a tick on the right cron counts: one of a replaced daily schedule says nothing about the new one, and is dropped when it is due.
    /// A changed schedule has a short gap between the cancelled tick and the new one, and its state may just be about to change,
    /// so a schedule counts as lost only when two checks in a row find nothing. A queue that could not be read to its end proves
    /// nothing and is ignored. Replicas that start a chain for the same job at the same time converge on one (<see cref="ObserveTick"/>).
    /// One peek per 250 messages on the queue, usually one per check, whatever the number of schedules.
    /// </para>
    /// </remarks>
    internal async Task ReconcileAsync(IReadOnlyCollection<SharedSchedule> schedules)
    {
        if (!schedules.Any(static schedule => schedule.IsOn))
        {
            foreach (var schedule in schedules)
            {
                Mute(schedule.JobId);
            }

            return;
        }

        var inventory = await LoadInventoryAsync().ConfigureAwait(false);
        if (!inventory.Complete)
        {
            return;
        }

        foreach (var schedule in schedules)
        {
            var (jobId, flowId, triggerKey, cron, isOn) = schedule;
            if (!isOn)
            {
                Mute(jobId);
                _checksWithoutTick.TryRemove(jobId, out _);
                continue;
            }

            var nextFire = ComputeNext(cron, _timeProvider.GetUtcNow());
            var isAlive = nextFire == DateTimeOffset.MaxValue
                || (inventory.Ticks.TryGetValue(jobId, out var ticks) && ticks.Any(tick => IsSameCron(tick.Cron, cron)));
            if (!isAlive && _checksWithoutTick.AddOrUpdate(jobId, 1, static (_, checks) => checks + 1) < 2)
            {
                continue;
            }

            _checksWithoutTick.TryRemove(jobId, out _);
            Hold(schedule, nextFire);
            if (isAlive)
            {
                continue;
            }

            // Cancels what is left of replaced chains, and remembers their epochs, so that the new one outranks them for hosts of an older version too.
            LogChainRevived(_logger, Sanitize(jobId), nextFire);
            await TryAdoptSurvivingTickAsync(jobId, cron, inventory.Ticks).ConfigureAwait(false);
            DateTimeOffset epoch;
            DateTimeOffset? previousEpoch;
            lock (_startupGate)
            {
                epoch = NextEpochLocked(jobId, nextFire, out previousEpoch);
            }

            await SeedAsync(
                jobId, flowId, triggerKey, cron, nextFire, epoch, previousEpoch,
                consultInventory: false, startupRegistration: false, onlyIfMissing: false).ConfigureAwait(false);
        }
    }

    // The registration of this process, without a message: what the dashboard lists here, and what the consumer falls back on.
    private void Hold(SharedSchedule schedule, DateTimeOffset nextFire)
    {
        lock (_startupGate)
        {
            if (!_jobs.TryGetValue(schedule.JobId, out var state))
            {
                _jobs[schedule.JobId] = new JobState { FlowId = schedule.FlowId, TriggerKey = schedule.TriggerKey, EffectiveCron = schedule.Cron, NextExecution = nextFire };
                return;
            }

            state.Paused = false;
            if (!IsSameCron(state.EffectiveCron, schedule.Cron))
            {
                (state.EffectiveCron, state.NextExecution, state.LastSequenceNumber) = (schedule.Cron, nextFire, null);
            }
        }
    }

    private void Mute(string jobId)
    {
        if (_jobs.TryGetValue(jobId, out var state))
        {
            state.Paused = true;
        }
    }

    /// <summary>Computes the next occurrence of <paramref name="cron"/> after <paramref name="baseUtc"/>.</summary>
    /// <param name="cron">A 5-field (minute) or 6-field (second) cron expression.</param>
    /// <param name="baseUtc">The instant to search from.</param>
    /// <returns>The next occurrence, or <see cref="DateTimeOffset.MaxValue"/> when there is none.</returns>
    /// <exception cref="CronFormatException">Thrown when <paramref name="cron"/> does not parse.</exception>
    internal static DateTimeOffset ComputeNext(string cron, DateTimeOffset baseUtc)
    {
        var fields = cron.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var format = fields.Length >= 6 ? CronFormat.IncludeSeconds : CronFormat.Standard;
        var expr = CronExpression.Parse(cron, format);
        var next = expr.GetNextOccurrence(baseUtc.UtcDateTime, TimeZoneInfo.Utc);
        return next.HasValue ? new DateTimeOffset(next.Value, TimeSpan.Zero) : DateTimeOffset.MaxValue;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_sender.IsValueCreated)
        {
            await _sender.Value.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal bool TryGetJob(string jobId, out (Guid FlowId, string TriggerKey, string EffectiveCron, DateTimeOffset NextExecution) snapshot)
    {
        if (_jobs.TryGetValue(jobId, out var s))
        {
            snapshot = (s.FlowId, s.TriggerKey, s.EffectiveCron, s.NextExecution);
            return true;
        }
        snapshot = default;
        return false;
    }

    private static DateTimeOffset ParseAndComputeNext(string cronExpression, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(cronExpression))
        {
            throw new ArgumentException("A cron expression is required.", nameof(cronExpression));
        }

        try
        {
            return ComputeNext(cronExpression, now);
        }
        catch (CronFormatException ex)
        {
            throw new ArgumentException(
                $"'{Sanitize(cronExpression)}' is not a valid cron expression: {ex.Message}", nameof(cronExpression), ex);
        }
    }

    /// <summary>
    /// Seeds the first tick of a job's chain — unless a tick for the same job and cron is already on the queue
    /// (left by the previous process, or kept alive while the job was paused), in which case that tick is adopted
    /// as the chain.
    /// </summary>
    /// <param name="jobId">The job.</param>
    /// <param name="flowId">The job's flow.</param>
    /// <param name="triggerKey">The job's manifest trigger key.</param>
    /// <param name="cron">The job's cron.</param>
    /// <param name="nextFire">The first tick's instant when a new chain is seeded.</param>
    /// <param name="epoch">The new chain's epoch; recomputed after the queue was consulted.</param>
    /// <param name="previousEpoch">The epoch known before, restored when the tick cannot be sent.</param>
    /// <param name="consultInventory">Whether to look on the queue before seeding (a job this process did not hold).</param>
    /// <param name="startupRegistration">
    /// <see langword="true"/> to use the one peek shared by every startup registration; otherwise the queue is
    /// peeked afresh, because the consumer has been completing ticks since that snapshot.
    /// </param>
    /// <param name="onlyIfMissing">
    /// <see langword="true"/> for a job this process holds on the same cron: a queue that could not be read to its end then
    /// counts as holding its tick, so a failed peek does not replace a chain that is alive.
    /// </param>
    private async Task SeedAsync(
        string jobId,
        Guid flowId,
        string triggerKey,
        string cron,
        DateTimeOffset nextFire,
        DateTimeOffset epoch,
        DateTimeOffset? previousEpoch,
        bool consultInventory,
        bool startupRegistration,
        bool onlyIfMissing)
    {
        try
        {
            if (consultInventory)
            {
                var inventory = await (startupRegistration ? GetInventoryAsync() : LoadInventoryAsync()).ConfigureAwait(false);
                if (await TryAdoptSurvivingTickAsync(jobId, cron, inventory.Ticks).ConfigureAwait(false)
                    || (onlyIfMissing && !inventory.Complete))
                {
                    return;
                }

                lock (_startupGate)
                {
                    epoch = NextEpochLocked(jobId, nextFire, out previousEpoch);
                }
            }

            await ScheduleNextAsync(jobId, flowId, triggerKey, cron, nextFire, epoch, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogSeedFailed(_logger, ex, Sanitize(jobId), nextFire);
            ForgetEpoch(jobId, epoch, previousEpoch);
        }
    }

    /// <summary>
    /// Adopts a tick of <paramref name="jobId"/>'s chain that survived the previous process, cancelling any of its
    /// ticks that belong to another chain.
    /// </summary>
    /// <returns><see langword="true"/> when a surviving tick on <paramref name="cron"/> was adopted.</returns>
    /// <remarks>
    /// Every tick of the adopted chain is kept. A replica that is firing the chain's tick at this moment, or died doing so, has
    /// already scheduled its successor: both are on the queue, and cancelling the successor ended the chain as soon as the tick
    /// was completed. The latest one is adopted, so the job's next execution is right and a later cron change can cancel it.
    /// </remarks>
    private async Task<bool> TryAdoptSurvivingTickAsync(string jobId, string cron, Dictionary<string, List<PendingTick>> inventory)
    {
        List<PendingTick>? ticks;
        lock (_startupGate)
        {
            if (!inventory.Remove(jobId, out ticks))
            {
                return false;
            }
        }

        // The chain to keep: the newest one still on the job's cron. Every tick of another chain belongs to a replaced
        // schedule (cron changed while the host was down).
        PendingTick? adopted = null;
        var newestEpoch = DateTimeOffset.MinValue;
        foreach (var tick in ticks)
        {
            if (tick.ChainEpoch > newestEpoch)
            {
                newestEpoch = tick.ChainEpoch;
            }

            if (IsSameCron(tick.Cron, cron)
                && (adopted is not { } best
                    || tick.ChainEpoch > best.ChainEpoch
                    || (tick.ChainEpoch == best.ChainEpoch && tick.ScheduledFor > best.ScheduledFor)))
            {
                adopted = tick;
            }
        }

        lock (_startupGate)
        {
            // Remember the newest epoch on the queue so a chain seeded below outranks every straggler.
            if (!_latestEpoch.TryGetValue(jobId, out var known) || newestEpoch > known)
            {
                _latestEpoch[jobId] = newestEpoch;
            }

            if (adopted is { } chosen && chosen.ChainEpoch >= _latestEpoch[jobId])
            {
                _latestEpoch[jobId] = chosen.ChainEpoch;
            }
            else
            {
                adopted = null;
            }
        }

        // Only a still-scheduled message can be cancelled; an active one is dropped by the consumer.
        // Startup-only (once per job, at its first registration), so the filter reads clearer as a Where.
        // A second copy of the adopted tick itself is surplus: the instant would fire once more or be dropped, never both.
        foreach (var tick in ticks.Where(t => t.IsScheduled && !(adopted is { } keep && keep.Keeps(t))))
        {
            await TryCancelScheduledAsync(tick.SequenceNumber).ConfigureAwait(false);
        }

        if (adopted is not { } kept)
        {
            return false;
        }

        if (_jobs.TryGetValue(jobId, out var js) && string.Equals(js.EffectiveCron, cron, StringComparison.Ordinal))
        {
            js.NextExecution = kept.ScheduledFor;
            js.LastSequenceNumber = kept.IsScheduled ? kept.SequenceNumber : null;
        }

        LogAdoptedSurvivingTick(_logger, Sanitize(jobId), kept.ScheduledFor);
        return true;
    }

    private Task<Inventory> GetInventoryAsync()
    {
        lock (_startupGate)
        {
            return _inventory ??= LoadInventoryAsync();
        }
    }

    /// <summary>
    /// Peeks the cron queue once and groups the recurring ticks on it by job id. Peeking returns scheduled
    /// messages (and locked or deferred ones) without changing them.
    /// </summary>
    /// <remarks>
    /// Bounded by <see cref="MaxInventoryMessages"/> and <see cref="InventoryTimeout"/>. Any failure yields what
    /// was read so far: a tick the peek missed is seeded again, and the consumer drops the second copy of a
    /// tick that has already fired.
    /// </remarks>
    private async Task<Inventory> LoadInventoryAsync()
    {
        var complete = false;
        var inventory = new Dictionary<string, List<PendingTick>>(StringComparer.Ordinal);
        ServiceBusReceiver? receiver = null;
        try
        {
            receiver = _client.CreateReceiver(_options.CronQueueName);
            if (receiver is null)
            {
                return new Inventory(inventory, Complete: false);
            }

            using var timeout = new CancellationTokenSource(InventoryTimeout);
            long? from = null;
            var seen = 0;
            while (seen < MaxInventoryMessages)
            {
                var page = await receiver.PeekMessagesAsync(PeekPageSize, from, timeout.Token).ConfigureAwait(false);
                if (page is null || page.Count == 0)
                {
                    complete = true;
                    break;
                }

                foreach (var message in page)
                {
                    seen++;
                    AddToInventory(inventory, message);
                }

                from = page[^1].SequenceNumber + 1;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogInventoryFailed(_logger, ex, _options.CronQueueName);
        }
        finally
        {
            if (receiver is not null)
            {
                try { await receiver.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { LogInventoryFailed(_logger, ex, _options.CronQueueName); }
            }
        }

        return new Inventory(inventory, complete);
    }

    private static void AddToInventory(Dictionary<string, List<PendingTick>> inventory, ServiceBusReceivedMessage message)
    {
        CronEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<CronEnvelope>(message.Body.ToMemory().Span);
        }
        catch (JsonException)
        {
            return;  // the consumer dead-letters it
        }

        // One-off fires (empty cron) are not part of any chain.
        if (envelope is null || string.IsNullOrEmpty(envelope.Cron) || string.IsNullOrEmpty(envelope.JobId))
        {
            return;
        }

        if (!inventory.TryGetValue(envelope.JobId, out var ticks))
        {
            ticks = new List<PendingTick>(1);
            inventory[envelope.JobId] = ticks;
        }

        ticks.Add(new PendingTick(
            envelope.Cron,
            envelope.ScheduledFor,
            envelope.ChainEpoch,
            message.SequenceNumber,
            message.State == ServiceBusMessageState.Scheduled));
    }

    private async Task<long?> EnqueueCronMessageAsync(
        string jobId,
        Guid flowId,
        string triggerKey,
        string cron,
        DateTimeOffset fireAt,
        CancellationToken ct,
        DateTimeOffset chainEpoch = default)
    {
        var msg = BuildCronMessage(jobId, flowId, triggerKey, cron, fireAt, _timeProvider.GetUtcNow(), chainEpoch);

        try
        {
            // Use ScheduleMessageAsync to get back a sequence number for later cancellation.
            var seq = await _sender.Value.ScheduleMessageAsync(msg, fireAt, ct).ConfigureAwait(false);
            return seq;
        }
        catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.MessagingEntityNotFound)
        {
            LogCronQueueNotFound(_logger, ex, _options.CronQueueName);
            throw;
        }
    }

    private async Task TryCancelScheduledAsync(long sequenceNumber)
    {
        try
        {
            await _sender.Value.CancelScheduledMessageAsync(sequenceNumber).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogCancelFailed(_logger, ex, sequenceNumber);
        }
    }

    /// <summary>
    /// Assigns the epoch of a chain about to be seeded: its first tick's instant, raised above every epoch
    /// already seen for the job. Caller holds <see cref="_startupGate"/>.
    /// </summary>
    /// <remarks>
    /// The first tick's instant (not the wall clock) makes the epoch deterministic: replicas seeding the same
    /// job at the same moment compute the same epoch and the same message id, so duplicate detection keeps one
    /// message and no replica treats the survivor as an older chain.
    /// </remarks>
    private DateTimeOffset NextEpochLocked(string jobId, DateTimeOffset firstFire, out DateTimeOffset? previous)
    {
        previous = _latestEpoch.TryGetValue(jobId, out var known) ? known : null;
        var epoch = firstFire;
        if (_latestEpoch.TryGetValue(jobId, out var latest) && latest >= epoch)
        {
            // An older version gave a cron that never fires an epoch at the end of time. Nothing is above that one; but the new chain needs another message id than one that began at the same instant.
            epoch = (latest < DateTimeOffset.MaxValue ? latest : epoch).AddTicks(1);
        }

        _latestEpoch[jobId] = epoch;
        return epoch;
    }

    /// <summary>
    /// Takes back the epoch of a chain whose first tick could not be sent. Kept, it made this process drop the ticks of the chain
    /// that is alive on the queue as those of an older one. When the tick did arrive and only the answer was lost, the chain
    /// is recognised as the newer one by its first tick.
    /// </summary>
    /// <param name="jobId">The job.</param>
    /// <param name="epoch">The epoch of the chain that did not start; ignored when a newer one is known by now.</param>
    /// <param name="previous">The epoch known before.</param>
    private void ForgetEpoch(string jobId, DateTimeOffset epoch, DateTimeOffset? previous)
    {
        lock (_startupGate)
        {
            if (!_latestEpoch.TryGetValue(jobId, out var latest) || latest != epoch)
            {
                return;
            }

            if (previous is { } known)
            {
                _latestEpoch[jobId] = known;
            }
            else
            {
                _latestEpoch.TryRemove(jobId, out _);
            }
        }
    }

    // Job ids and cron expressions can arrive from dashboard URLs and bodies; strip line breaks so they
    // cannot forge log entries. Cold path (registration, failures), so the chained Replace is fine.
    private static string Sanitize(string value) => value.Replace('\r', '_').Replace('\n', '_');

    [LoggerMessage(EventId = 3140, Level = LogLevel.Information, Message = "Registered recurring job {JobId} (cron='{Cron}').")]
    private static partial void LogRegistered(ILogger logger, string jobId, string cron);

    [LoggerMessage(EventId = 3141, Level = LogLevel.Debug, Message = "Recurring job {JobId} re-registered with its current cron; its chain is alive, nothing scheduled.")]
    private static partial void LogRegistrationUnchanged(ILogger logger, string jobId);

    [LoggerMessage(EventId = 3142, Level = LogLevel.Information, Message = "Removed recurring job {JobId}.")]
    private static partial void LogRemoved(ILogger logger, string jobId);

    [LoggerMessage(EventId = 3143, Level = LogLevel.Error, Message = "Failed to schedule first firing for {JobId} at {FireAt:O}.")]
    private static partial void LogSeedFailed(ILogger logger, Exception ex, string jobId, DateTimeOffset fireAt);

    [LoggerMessage(EventId = 3144, Level = LogLevel.Information, Message = "Recurring job {JobId}: adopted the tick for {ScheduledFor:O} left on the cron queue by the previous process instead of scheduling a second one.")]
    private static partial void LogAdoptedSurvivingTick(ILogger logger, string jobId, DateTimeOffset scheduledFor);

    [LoggerMessage(EventId = 3145, Level = LogLevel.Warning, Message = "Could not read the pending ticks on cron queue '{Queue}'; every job seeds a fresh tick (a duplicate of a surviving one is dropped by the consumer).")]
    private static partial void LogInventoryFailed(ILogger logger, Exception ex, string queue);

    [LoggerMessage(EventId = 3146, Level = LogLevel.Debug, Message = "Skipping ScheduleNextAsync for {JobId}: job is no longer registered (flow disabled or removed).")]
    private static partial void LogScheduleNextSkipped(ILogger logger, string jobId);

    [LoggerMessage(EventId = 3147, Level = LogLevel.Error, Message = "Cron queue '{Queue}' not found. Ensure topology is provisioned.")]
    private static partial void LogCronQueueNotFound(ILogger logger, Exception ex, string queue);

    [LoggerMessage(EventId = 3148, Level = LogLevel.Debug, Message = "Could not cancel scheduled message {Seq} (already delivered or queue gone).")]
    private static partial void LogCancelFailed(ILogger logger, Exception ex, long seq);

    [LoggerMessage(EventId = 3149, Level = LogLevel.Warning, Message = "Recurring job {JobId} had no tick left on the cron queue; scheduled a new one for {FireAt:O}. Runs that were due in the meantime were not started.")]
    private static partial void LogChainRevived(ILogger logger, string jobId, DateTimeOffset fireAt);

    /// <summary>The recurring ticks found on the cron queue.</summary>
    /// <param name="Ticks">The ticks by job id.</param>
    /// <param name="Complete">Whether the queue was read to its end; if not, a job without a tick here may still have one.</param>
    private readonly record struct Inventory(Dictionary<string, List<PendingTick>> Ticks, bool Complete);

    /// <summary>A recurring tick found on the cron queue by the startup peek.</summary>
    /// <param name="Cron">The cron its chain was scheduled with.</param>
    /// <param name="ScheduledFor">The instant it fires.</param>
    /// <param name="ChainEpoch">The epoch of the chain it belongs to.</param>
    /// <param name="SequenceNumber">Its broker sequence number (cancellation handle while still scheduled).</param>
    /// <param name="IsScheduled">Whether it is still scheduled (cancellable) rather than already due.</param>
    private readonly record struct PendingTick(string Cron, DateTimeOffset ScheduledFor, DateTimeOffset ChainEpoch, long SequenceNumber, bool IsScheduled)
    {
        /// <summary>Whether <paramref name="other"/> stays on the queue when this tick is adopted: it is this tick, or another instant of its chain.</summary>
        /// <param name="other">Another tick of the same job.</param>
        /// <returns><see langword="true"/> to leave it alone.</returns>
        public bool Keeps(PendingTick other)
            => other.SequenceNumber == SequenceNumber
                || (other.ChainEpoch == ChainEpoch && other.ScheduledFor != ScheduledFor && string.Equals(other.Cron, Cron, StringComparison.Ordinal));
    }

    /// <summary>What the cron consumer must do with a recurring tick (<see cref="ObserveTick"/>).</summary>
    internal enum TickVerdict
    {
        /// <summary>The tick belongs to the job's current chain and has not fired yet: fire it and perpetuate.</summary>
        Current,

        /// <summary>
        /// The tick belongs to the job's current chain but starts no run: its instant was fired by the chain it replaces, or
        /// the job is paused. Perpetuate only.
        /// </summary>
        CurrentMuted,

        /// <summary>The job is not registered in this process (paused, disabled or removed): drop the tick.</summary>
        NotRegistered,

        /// <summary>The tick belongs to an older chain the job has replaced: drop it, which ends that chain.</summary>
        Superseded,

        /// <summary>The same tick already fired (a redelivery or a second copy): drop it.</summary>
        Duplicate,
    }

    private sealed class JobState
    {
        public Guid FlowId;
        public string TriggerKey = "";
        public string EffectiveCron = "";
        public DateTimeOffset NextExecution;
        public DateTimeOffset? LastExecution;
        public string? LastJobId;
        public string? LastJobState;
        public bool Paused;
        public long? LastSequenceNumber;
        public DateTimeOffset? LastFiredFor;
    }
}
