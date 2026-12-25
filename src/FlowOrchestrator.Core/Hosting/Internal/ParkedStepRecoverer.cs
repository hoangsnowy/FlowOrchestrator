using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Core.Hosting.Internal;

/// <summary>
/// Sends the messages of parked steps that are due, and reports steps that have been parked for long.
/// </summary>
/// <remarks>
/// <para>
/// The only sender of a parked step. The message is the one that parked it, with the id of the park: when the queue is slower than the sweep, several are
/// under way, and all but the one that starts the step end without doing anything. Whether the step can run now is decided where the message is
/// delivered, which may be another host.
/// </para>
/// <para>One leasing query per pass on a table that is normally empty; then O(1) work per due step.</para>
/// </remarks>
internal sealed class ParkedStepRecoverer
{
    /// <summary>Steps leased per store call; the pass goes on while a call comes back full.</summary>
    internal const int BatchSize = 100;

    /// <summary>Upper bound on store calls per pass, so that one pass cannot run unbounded behind a flood.</summary>
    internal const int MaxBatchesPerPass = 10;

    private readonly IFlowManifestPinStore _pinStore;
    private readonly IFlowRunControlStore? _runControlStore;
    private readonly FlowRegistry _flows;
    private readonly IStepDispatcher _dispatcher;
    private readonly IOutputsRepository _outputsRepository;
    private readonly IFlowEventNotifier _eventNotifier;
    private readonly ManifestPinningOptions _options;
    private readonly ILogger _logger;

    /// <summary>Creates the recoverer.</summary>
    /// <param name="pinStore">Holds the parked steps.</param>
    /// <param name="runControlStore">Ends a run whose step has been parked for longer than <see cref="ManifestPinningOptions.ParkTimeout"/>.</param>
    /// <param name="flows">The flows of this host. Parks of others are left alone.</param>
    /// <param name="dispatcher">Runtime adapter the messages are handed to.</param>
    /// <param name="outputsRepository">Source of the run's trigger payload and headers.</param>
    /// <param name="eventNotifier">Told about steps that have been parked for long.</param>
    /// <param name="options">When steps are tried again, reported and given up.</param>
    /// <param name="logger">Logger of the hosting service.</param>
    public ParkedStepRecoverer(
        IFlowManifestPinStore pinStore,
        IFlowRunControlStore? runControlStore,
        FlowRegistry flows,
        IStepDispatcher dispatcher,
        IOutputsRepository outputsRepository,
        IFlowEventNotifier eventNotifier,
        ManifestPinningOptions options,
        ILogger logger)
    {
        _pinStore = pinStore;
        _runControlStore = runControlStore;
        _flows = flows;
        _dispatcher = dispatcher;
        _outputsRepository = outputsRepository;
        _eventNotifier = eventNotifier;
        _options = options;
        _logger = logger;
    }

    /// <summary>Sends every due step.</summary>
    /// <param name="cancellationToken">Stops the pass between batches; never interrupts the hand-off of a step that was leased.</param>
    /// <returns>The number of messages handed to the runtime.</returns>
    public async Task<int> RecoverAsync(CancellationToken cancellationToken)
    {
        var flowIds = _flows.Flows.Select(flow => flow.Id).ToArray();
        var schedule = new ParkSchedule { MinDelay = ManifestPinningOptions.ParkMinDelay, MaxDelay = _options.ParkMaxDelay, ReportAfter = _options.ParkReportAfter };
        var sent = 0;
        for (var batch = 0; batch < MaxBatchesPerPass && !cancellationToken.IsCancellationRequested; batch++)
        {
            var due = await _pinStore.LeaseDueParksAsync(flowIds, schedule, BatchSize, cancellationToken).ConfigureAwait(false);
            foreach (var park in due)
            {
                await ReportAsync(park).ConfigureAwait(false);
                await EndOverdueRunAsync(park).ConfigureAwait(false);
                sent += await SendAsync(park, cancellationToken).ConfigureAwait(false) ? 1 : 0;
            }

            if (due.Count < BatchSize)
            {
                break;
            }
        }

        return sent;
    }

    private async Task ReportAsync(DuePark park)
    {
        if (!park.ReportNow)
        {
            return;
        }

        PinningLog.RunBlocked(_logger, park.StepKey, park.RunId, park.ParkedFor, park.Reason, park.Detail);
        try
        {
            await _eventNotifier.PublishAsync(
                new RunBlockedEvent { RunId = park.RunId, FlowId = park.FlowId, StepKey = park.StepKey, Reason = park.Reason, Detail = park.Detail }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A notifier never stops the sweep, as it never stops a run.
            EngineLog.EventNotifierFailed(_logger, ex, "run.blocked");
        }
    }

    /// <summary>Times the run out when the step has been parked for too long. The message that follows then ends the step.</summary>
    private async Task EndOverdueRunAsync(DuePark park)
    {
        if (_options.ParkTimeout is not { } timeout || park.ParkedFor < timeout || _runControlStore is null)
        {
            return;
        }

        // The reason is shown to everybody who may see the run; the detail of a missing version is its hash, which is not.
        var cause = park.Reason == RunBlockedReason.MissingHandler ? $"no handler for '{park.Detail}'" : park.Reason.ToString();
        try
        {
            if (await _runControlStore.MarkTimedOutAsync(park.RunId, $"Step '{park.StepKey}' could not run in this deployment for {timeout}: {cause}.").ConfigureAwait(false))
            {
                PinningLog.ParkTimedOut(_logger, park.StepKey, park.RunId, timeout);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Tried again with the next message of the park.
            PinningLog.ParkTimeoutFailed(_logger, ex, park.RunId);
        }
    }

    private async Task<bool> SendAsync(DuePark park, CancellationToken stoppingToken)
    {
        if (!_flows.TryGetFlow(park.FlowId, out var flow))
        {
            return false;
        }

        try
        {
            var ctx = new Execution.ExecutionContext
            {
                RunId = park.RunId,
                PrincipalId = park.PrincipalId,
                TriggerData = await _outputsRepository.GetTriggerDataAsync(park.RunId).ConfigureAwait(false),
                TriggerHeaders = await _outputsRepository.GetTriggerHeadersAsync(park.RunId).ConfigureAwait(false)
            };
            var inputs = StepInputsJson.Read(park.InputsJson);
            inputs[ReservedInputs.Park] = park.ParkId.ToString();
            var step = new StepInstance(park.StepKey, park.StepType)
            {
                RunId = park.RunId,
                PrincipalId = park.PrincipalId,
                TriggerData = ctx.TriggerData,
                TriggerHeaders = ctx.TriggerHeaders,
                ScheduledTime = DateTimeOffset.UtcNow,
                Inputs = inputs
            };

            // CancellationToken.None: the lease above is a durable write.
            await _dispatcher.EnqueueStepAsync(ctx, flow, step, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            // Any failure: the step is due again later.
            PinningLog.ParkedStepNotSent(_logger, ex, park.StepKey, park.RunId);
            return false;
        }

        PinningLog.ParkedStepSent(_logger, park.StepKey, park.RunId, park.ParkedFor);
        return true;
    }
}
