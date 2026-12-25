using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.Serialization.Internal;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Core.Execution;

/// <summary>
/// Application-facing entry point for delivering signals to parked <c>WaitForSignal</c> steps.
/// Used by the dashboard signal endpoint and by tests/applications that prefer not to talk to HTTP.
/// </summary>
public interface IFlowSignalDispatcher
{
    /// <summary>
    /// Validates the run, persists the payload on the matching waiter, and nudges the engine
    /// to re-execute the parked step so it observes the delivered payload.
    /// </summary>
    /// <param name="runId">The run whose <c>WaitForSignal</c> step should receive the signal.</param>
    /// <param name="signalName">Logical signal name configured on the step's <c>signalName</c> input.</param>
    /// <param name="payloadJson">Pre-serialised JSON payload supplied by the caller.</param>
    /// <param name="ct">Cancellation token.</param>
    ValueTask<SignalDeliveryResult> DispatchAsync(
        Guid runId,
        string signalName,
        string payloadJson,
        CancellationToken ct = default);
}

/// <summary>Default implementation that delegates persistence to <see cref="IFlowSignalStore"/> and
/// re-dispatch to <see cref="IStepDispatcher"/>.</summary>
/// <remarks>
/// The resume nudge is dispatched immediately (<see cref="IStepDispatcher.EnqueueStepAsync"/>) whenever
/// the parked step no longer holds an execution claim, and only falls back to a short delayed dispatch
/// in the narrow window where it still does. This matters because runtimes route delayed work
/// differently from immediate work: on Hangfire any non-zero delay becomes <c>BackgroundJob.Schedule</c>,
/// which parks the job in the Scheduled set until the next <c>DelayedJobScheduler</c> tick
/// (<c>BackgroundJobServerOptions.SchedulePollingInterval</c>, 15 seconds by default). Always delaying
/// therefore turned a 500 ms intent into up to 15 seconds of observed resume latency.
/// <para>
/// A signal that was delivered wakes its step, whatever fails afterwards: the delivery marks the step's dispatch record as not sent yet, the nudge is noted there, and the sweep of
/// unsent dispatches (<see cref="Hosting.FlowUnsentDispatchRecoveryHostedService"/>) sends the step when there is no such note after a minute.
/// </para>
/// </remarks>
internal sealed class FlowSignalDispatcher : IFlowSignalDispatcher
{
    private static readonly TimeSpan ResumeDelay = TimeSpan.FromMilliseconds(500);

    private readonly IFlowSignalStore _signalStore;
    private readonly IFlowRunStore _runStore;
    private readonly FlowRegistry _flows;
    private readonly IStepDispatcher _dispatcher;
    private readonly IOutputsRepository _outputsRepository;
    private readonly FlowOrchestratorTelemetry? _telemetry;
    private readonly IFlowRunRuntimeStore _runtimeStore;
    private readonly ILogger<FlowSignalDispatcher>? _logger;

    /// <summary>Initialises the dispatcher with its dependencies.</summary>
    /// <param name="signalStore">Persistence for signal waiters and delivered payloads.</param>
    /// <param name="runStore">Used to resolve the run that owns the addressed waiter.</param>
    /// <param name="flows">Registry used to resolve the flow definition backing the run.</param>
    /// <param name="dispatcher">Runtime adapter that carries the resume nudge back to a worker.</param>
    /// <param name="outputsRepository">Supplies trigger data/headers for the rebuilt execution context.</param>
    /// <param name="runtimeStores">
    /// Registered runtime stores; the first is used, matching how <see cref="FlowOrchestratorEngine"/>
    /// selects its own store. Taking the sequence rather than a single service keeps the two in
    /// agreement when a consumer layers a decorator registration on top of the built-in one — a
    /// single-service resolution would bind to the LAST registration while the engine binds to the
    /// FIRST, and the dispatcher would then read claim state from a different store than the engine
    /// claims against.
    /// </param>
    /// <param name="telemetry">Optional — when omitted, signal-wait metrics are not emitted.</param>
    /// <param name="logger">Optional — when omitted, lost resume nudges are not reported anywhere.</param>
    public FlowSignalDispatcher(
        IFlowSignalStore signalStore,
        IFlowRunStore runStore,
        FlowRegistry flows,
        IStepDispatcher dispatcher,
        IOutputsRepository outputsRepository,
        IEnumerable<IFlowRunRuntimeStore> runtimeStores,
        FlowOrchestratorTelemetry? telemetry = null,
        ILogger<FlowSignalDispatcher>? logger = null)
    {
        _signalStore = signalStore;
        _runStore = runStore;
        _flows = flows;
        _dispatcher = dispatcher;
        _outputsRepository = outputsRepository;
        _telemetry = telemetry;
        _runtimeStore = RequiredStore.First(runtimeStores, nameof(FlowSignalDispatcher));
        _logger = logger;
    }

    /// <inheritdoc/>
    public async ValueTask<SignalDeliveryResult> DispatchAsync(
        Guid runId,
        string signalName,
        string payloadJson,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(signalName))
        {
            return new SignalDeliveryResult(SignalDeliveryStatus.NotFound, null, null);
        }

        // CancellationToken.None, not `ct`: this IS the durable write, and `ct` is the dashboard request's
        // RequestAborted. SqlClient reports a cancel that arrives while the UPDATE is in flight by throwing
        // even when the statement has already committed, so the waiter ended up delivered while this method
        // threw before the resume nudge below — the step stayed parked until its timeout and every retry of
        // the signal was answered "already delivered". The stress harness measured 51 of 630 runs stranded
        // that way on SQL Server (0 on PostgreSQL). Cancellation is honoured nowhere after this point.
        var token = Guid.NewGuid();
        var result = await _signalStore.DeliverSignalAsync(runId, signalName.Trim(), payloadJson, token, CancellationToken.None).ConfigureAwait(false);
        if (result.Status != SignalDeliveryStatus.Delivered || result.StepKey is not { } stepKey)
        {
            return result;
        }

        var isRecorded = result.IsDispatchRecorded || await TryRecordDispatchAsync(runId, stepKey, token).ConfigureAwait(false);
        FlowRunRecord? run;
        try
        {
            // Header only — the sole field read below is run.FlowId. GetRunDetailAsync would issue three
            // queries and pull every step and attempt row with their unbounded JSON columns, on a path
            // that runs once per signal delivery.
            run = await _runStore.GetRunAsync(runId).ConfigureAwait(false);
            if (run is null)
            {
                return new SignalDeliveryResult(SignalDeliveryStatus.NotFound, null, null);
            }

            await WakeAsync(run, stepKey, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (isRecorded)
        {
            // The step's dispatch record says that it is to be sent, and the sweep of unsent dispatches does so. Up to 2.1 the caller got the exception, sent the
            // signal again and was told that it had been delivered already, and nobody woke the step.
            SignalLog.ResumeDispatchFailed(_logger, ex, runId, stepKey);
            return result;
        }

        await RecordWaitAsync(run, stepKey, signalName, result.DeliveredAt).ConfigureAwait(false);
        return result;
    }

    /// <summary>Records the dispatch for a signal store that only delivers.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="stepKey">The step whose signal has come.</param>
    /// <param name="token">Tells this dispatch from every other one of the step.</param>
    /// <returns><see langword="false"/> when the store has failed. The step can still be woken, but nobody will when that fails as well.</returns>
    private async Task<bool> TryRecordDispatchAsync(Guid runId, string stepKey, Guid token)
    {
        try
        {
            // Whatever it answers: when somebody else has recorded the step in between, they send it.
            _ = await _runStore.RenewDispatchAsync(runId, stepKey, token, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not null)
        {
            // Any failure. No token was passed, so a cancellation is the store's own timeout.
            SignalLog.DispatchNotRecorded(_logger, ex, runId, stepKey);
            return false;
        }
    }

    /// <summary>Sends the step whose signal has come to the runtime, and notes that.</summary>
    /// <param name="run">The run.</param>
    /// <param name="stepKey">The step.</param>
    /// <param name="token">The token its dispatch was recorded with.</param>
    /// <remarks>
    /// Whatever fails here, or is left out because this host does not know the flow, leaves the record as it is: not sent, for the sweep of unsent dispatches.
    /// </remarks>
    private async Task WakeAsync(FlowRunRecord run, string stepKey, Guid token)
    {
        if (!_flows.TryGetFlow(run.FlowId, out var flow))
        {
            return;
        }

        string stepType;
        IDictionary<string, object?> inputs;
        if (flow.Manifest.Steps.FindStep(stepKey) is { } stepMeta)
        {
            stepType = stepMeta.Type;
            inputs = new Dictionary<string, object?>(stepMeta.Inputs);
        }
        else if (await _runStore.GetStepAsync(run.Id, stepKey).ConfigureAwait(false) is { } parked)
        {
            // This replica's manifest does not have the step: a deploy removed it, or this replica has not been
            // restarted yet. Wake it anyway, rebuilt from its own row, which holds what the parked message holds.
            // RunStepAsync then decides: a removed step is recorded Skipped and the run moves on, an unknown one is
            // handed to a replica that has it.
            stepType = parked.StepType;
            inputs = StepInputsJson.Read(parked.InputJson);
        }
        else
        {
            return;
        }

        var ctx = new ExecutionContext { RunId = run.Id };
        ctx.TriggerData = await _outputsRepository.GetTriggerDataAsync(run.Id).ConfigureAwait(false);
        ctx.TriggerHeaders = await _outputsRepository.GetTriggerHeadersAsync(run.Id).ConfigureAwait(false);

        // The step's own scheduled check is still under way, and a second nudge may follow: the ones that come too late end at once.
        inputs[FlowOrchestratorEngine.RecheckInput] = true;
        var mustDelay = await RequiresDelayedResumeAsync(run.Id, stepKey).ConfigureAwait(false);

        var step = new StepInstance(stepKey, stepType)
        {
            RunId = run.Id,
            ScheduledTime = mustDelay ? DateTimeOffset.UtcNow + ResumeDelay : DateTimeOffset.UtcNow,
            Inputs = inputs
        };

        // The nudge deliberately runs with CancellationToken.None rather than the caller's token.
        // The signal is already durably delivered by this point, so the resume must survive the
        // request that delivered it: the dashboard endpoint passes http.RequestAborted, which trips
        // the moment the caller disconnects or the response flushes. InMemoryStepDispatcher drops the
        // token inside ScheduleStepAsync for exactly this reason (the v1.26.1 "WaitForSignal never
        // resumes" regression), but EnqueueStepAsync honours it — a cancelled token there fails the
        // channel write and strands the step until somebody else wakes it. Dropping the token here covers every dispatcher.
        if (mustDelay)
        {
            // Not noted as sent. The invocation that has the step can keep it for longer than the delay, and this message then comes too early. That invocation looks
            // for the signal itself once it lets go of the step (FlowOrchestratorEngine.NextLookAsync); when it ends before that, the sweep sends the step.
            await _dispatcher.ScheduleStepAsync(ctx, flow, step, ResumeDelay, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        var jobId = await _dispatcher.EnqueueStepAsync(ctx, flow, step, CancellationToken.None).ConfigureAwait(false);
        try
        {
            await _runStore.AnnotateDispatchAsync(run.Id, stepKey, token, DispatchLedgerMarker.For(jobId), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not null)
        {
            // Any failure: the step is on its way. Should it still wait after a minute, it is sent once more, and one of the two ends at once.
            SignalLog.DispatchNotNoted(_logger, ex, run.Id, stepKey);
        }
    }

    /// <summary>Measures how long the step has waited, from the registration of its waiter to the delivery. Nothing depends on it.</summary>
    private async Task RecordWaitAsync(FlowRunRecord run, string stepKey, string signalName, DateTimeOffset? deliveredAt)
    {
        if (_telemetry is null || deliveredAt is not { } delivered)
        {
            return;
        }

        try
        {
            var waiter = await _signalStore.GetWaiterAsync(run.Id, stepKey, CancellationToken.None).ConfigureAwait(false);
            if (waiter is not null)
            {
                _telemetry.SignalWaitMs.Record(
                    Math.Max(0, (delivered - waiter.CreatedAt).TotalMilliseconds),
                    new KeyValuePair<string, object?>("flow_id", run.FlowId.ToString()),
                    new KeyValuePair<string, object?>("step_key", MetricStepKey.For(stepKey)),
                    new KeyValuePair<string, object?>("signal_name", signalName));
            }
        }
        catch (Exception ex) when (ex is not null)
        {
            // Any failure: the signal is delivered and the step is on its way, and the caller is to be told so.
            SignalLog.WaitNotMeasured(_logger, ex, run.Id, stepKey);
        }
    }

    /// <summary>
    /// Decides whether the resume nudge must be delayed instead of enqueued immediately.
    /// </summary>
    /// <param name="runId">The run owning the parked step.</param>
    /// <param name="stepKey">Key of the step being resumed.</param>
    /// <returns>
    /// <see langword="true"/> when the invocation that parked the step still holds its execution
    /// claim, or when claim state cannot be read; otherwise <see langword="false"/>.
    /// </returns>
    /// <remarks>
    /// The step registers its waiter — which is what makes a delivery possible at all — a few
    /// milliseconds before the engine releases the execution claim on the Pending path. A resume
    /// enqueued inside that window loses <see cref="IFlowRunRuntimeStore.TryClaimStepAsync"/> and is
    /// dropped silently. Detecting the window costs one claim read and lets every other delivery — the
    /// overwhelming majority, where the step has been parked for seconds or longer — resume immediately.
    /// </remarks>
    private async ValueTask<bool> RequiresDelayedResumeAsync(Guid runId, string stepKey)
    {
        try
        {
            // Point lookup, not an enumeration: claims are never released on terminal statuses, so
            // the run's claim set grows with every executed step and would be O(n) per delivery.
            return await _runtimeStore.IsStepClaimedAsync(runId, stepKey).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not null)
        {
            // Any failure. No token was passed, so a cancellation is the store's own timeout.
            // Unreadable claim state is not worth racing over, so take the safe path — but say so.
            // A persistently failing claim store would otherwise silently reinstate the very latency
            // this class exists to remove, indistinguishable from the original bug.
            SignalLog.ClaimStateUnreadable(_logger, ex, runId, stepKey);
            return true;
        }
    }
}
