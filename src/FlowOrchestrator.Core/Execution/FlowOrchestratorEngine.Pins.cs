using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.Core.Execution;

/// <summary>
/// Pinned-run partial of <see cref="FlowOrchestratorEngine"/>: decides from which manifest a delivered step is executed, and puts it aside when this
/// deployment cannot run it.
/// </summary>
internal sealed partial class FlowOrchestratorEngine
{
    /// <summary>When a message is delivered again that could not be judged because the store did not answer; plus up to as much again.</summary>
    private static readonly TimeSpan UnreadablePinDelay = TimeSpan.FromSeconds(5);

    /// <summary>When a message is delivered again that has to continue a run whose version is not there.</summary>
    private static readonly TimeSpan MissingGraphDelay = TimeSpan.FromMinutes(1);

    private bool HonoursPins => _pinStore is not null && _manifests is { Options.Enabled: true };

    /// <summary>What to do with a delivered step.</summary>
    private enum Admission
    {
        /// <summary>Claim it and execute it.</summary>
        Execute,

        /// <summary>
        /// Claim it only to end it, because the run was cancelled or is out of time. This process cannot execute it.
        /// </summary>
        EndOnly,

        /// <summary>Do not claim it: another message drives the step. Finish what an earlier delivery may have left undone.</summary>
        ContinueOnly
    }

    /// <summary>A delivered step, with the marks taken out of its message.</summary>
    /// <param name="Admission">What to do with it.</param>
    /// <param name="Flow">What it is executed from; the registered flow when the run's version is missing.</param>
    /// <param name="Step">The step, with the type and inputs of that flow.</param>
    /// <param name="IsRecheck">Whether the message had <see cref="RecheckInput"/>.</param>
    /// <param name="IsRetry">Whether it had <see cref="RetryInput"/>.</param>
    /// <param name="ParkId">The park it was sent for, while that lasts.</param>
    /// <param name="MayBeParked">Whether another host can park a step of the run: it is pinned, or was until not long ago.</param>
    /// <param name="HasParks">Whether a step of the run is parked, maybe this one.</param>
    private sealed record Delivery(
        Admission Admission, IFlowDefinition Flow, IStepInstance Step, bool IsRecheck, bool IsRetry, Guid? ParkId = null, bool MayBeParked = false, bool HasParks = false);

    /// <summary>
    /// Takes the engine's marks out of a message, finds the manifest its run is executed from, and gives the step the type and inputs it has there.
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="flow">The flow the runtime found for the message. In memory, that can be a view of a version the run is not on any more.</param>
    /// <param name="step">The delivered step.</param>
    /// <returns>What to do with it, or <see langword="null"/> when the delivery is over: the step was parked, handed back, or is nobody's any more.</returns>
    /// <remarks>
    /// <para>
    /// Before the claim, so that a step this process cannot run is left as it is. Without <c>UseManifestPinning()</c> this reads nothing, except for a
    /// message that was sent for a park. With it: one read by primary key for each delivery, also for runs that are not pinned, because another host may
    /// have pinned them; and one dictionary lookup. Neither grows with the run.
    /// </para>
    /// <para>
    /// <b>A message whose park is over</b> changes nothing: the step has been started by another message of the same park. Except that it was this one,
    /// which the runtime delivers again because something failed afterwards. The step's row has its job id then.
    /// </para>
    /// </remarks>
    private async ValueTask<Delivery?> AdmitAsync(IExecutionContext ctx, IFlowDefinition flow, IStepInstance step)
    {
        var isRecheck = step.Inputs.Remove(RecheckInput);
        var isRetry = step.Inputs.Remove(RetryInput);
        var stamp = ReservedInputs.TakeText(step.Inputs, ReservedInputs.Manifest);
        var hasParkId = ReservedInputs.TryTakePark(step.Inputs, out var parkId) && _pinStore is not null;
        if (!HonoursPins && stamp is null && !hasParkId)
        {
            return new Delivery(Admission.Execute, flow, ResolveStep(flow, step), isRecheck, isRetry);
        }

        var registered = _flows.Find(flow.Id) ?? flow.GetRegisteredDefinition();
        var message = new Delivery(Admission.Execute, registered, step, isRecheck, isRetry, hasParkId ? parkId : null);
        RunPin pin = default;
        RunManifest? manifest = null;
        Guid? endedPark = null;
        try
        {
            if (HonoursPins)
            {
                pin = await _pinStore!.GetRunPinAsync(ctx.RunId).ConfigureAwait(false);
                if (!pin.RunExists && stamp is not null)
                {
                    // A stamped message had a run, so retention has removed it. Up to 2.2 the steps of an unpinned flow ran also when their run could not be recorded.
                    EngineLog.PurgedRunDelivered(_logger, step.Key, ctx.RunId);
                    return null;
                }
            }

            if (message.ParkId is { } id
                && ((HonoursPins && !pin.HasParks) || await _pinStore!.GetParkIdAsync(ctx.RunId, step.Key).ConfigureAwait(false) != id))
            {
                endedPark = await HasStartedStepAsync(ctx, step.Key).ConfigureAwait(false) ? null : id;
                message = message with { ParkId = null };
            }

            if (pin.ManifestHash is not null)
            {
                manifest = await _manifests!.GetAsync(_pinStore!, registered, pin, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!hasParkId)
        {
            // Any failure, cancellation included: no token was passed. With a park id the exception goes to the runtime instead, which delivers the
            // same message again: under a new id nobody could tell any more whether it is the one that started the step.
            EngineLog.PinUnreadable(_logger, ex, step.Key, ctx.RunId);
            await HandBackAsync(ctx, message, stamp, UnreadablePinDelay * (1 + Random.Shared.NextDouble())).ConfigureAwait(false);
            return null;
        }

        message = message with { MayBeParked = pin.FlowVersion is not null, HasParks = pin.HasParks, Flow = manifest?.Flow ?? registered };
        var hasGraph = manifest is null or { Flow: not null };
        if (endedPark is not null)
        {
            return await FinishOnlyAsync(ctx, message, stamp, hasGraph, endedPark).ConfigureAwait(false);
        }

        if (manifest is null)
        {
            // Not pinned, or not honoured here. A message with a stamp was built from a version that the run is not executed from.
            return stamp is null
                ? message with { Step = ResolveStep(registered, step) }
                : message with { Step = Rebuild(registered, step) };
        }

        if (manifest.Flow is not { } view)
        {
            var reason = manifest.Status == RunManifestStatus.IntegrityMismatch ? RunBlockedReason.IntegrityMismatch : RunBlockedReason.VersionMissing;
            return await PutAsideAsync(ctx, message, stamp, hasGraph: false, reason, manifest.Detail).ConfigureAwait(false);
        }

        if (!string.Equals(stamp, pin.ManifestHash, StringComparison.Ordinal))
        {
            Rebuild(view, step);
        }

        if (view.Manifest.Steps.FindStep(step.Key) is not { } metadata)
        {
            // Only a host that ignores pins sends one. The ordinary path records it Skipped.
            EngineLog.StepNotInPinnedVersion(_logger, step.Key, ctx.RunId, pin.ManifestHash!);
            return message;
        }

        return _handlers?.HasHandler(metadata.Type) != false
            ? message
            : await PutAsideAsync(ctx, message, pin.ManifestHash, hasGraph: true, RunBlockedReason.MissingHandler, metadata.Type).ConfigureAwait(false);
    }

    /// <summary>Whether this message is the one that the step was last started with. Not so when the runtime gives messages no ids.</summary>
    private async Task<bool> HasStartedStepAsync(IExecutionContext ctx, string stepKey)
        => ctx.JobId is not null
            && string.Equals((await _runStore.GetStepAsync(ctx.RunId, stepKey).ConfigureAwait(false))?.JobId, ctx.JobId, StringComparison.Ordinal);

    /// <summary>Gives a step the type and inputs it has in <paramref name="flow"/>. A step that is not there is sent on as one whose type is not known.</summary>
    private static IStepInstance Rebuild(IFlowDefinition flow, IStepInstance step)
    {
        var metadata = flow.Manifest.Steps.FindStep(step.Key);
        step.Type = metadata?.Type ?? UnresolvedStepType;
        step.Inputs = metadata is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(metadata.Inputs);
        return step;
    }

    /// <summary>
    /// Parks a step that this process cannot run, or finds out why it is not to be parked.
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="message">The delivered message.</param>
    /// <param name="stamp">The version its inputs were built from.</param>
    /// <param name="hasGraph">Whether the run's version is there.</param>
    /// <param name="reason">Why the step cannot run.</param>
    /// <param name="detail">What is missing.</param>
    /// <returns>What is left to do, or <see langword="null"/>.</returns>
    /// <remarks>
    /// Recording the step Skipped or Failed would run the wrong branches of the flow because of a mistake in the deployment. The message is stored
    /// as it is and sent again by <c>ParkedStepRecoverer</c>; nothing is scheduled here, so that any number of deliveries give one park.
    /// </remarks>
    private async Task<Delivery?> PutAsideAsync(
        IExecutionContext ctx, Delivery message, string? stamp, bool hasGraph, RunBlockedReason reason, string? detail)
    {
        ParkStepResult result;
        try
        {
            result = await ParkAsync(ctx, message, stamp, reason, detail).ConfigureAwait(false);
        }
        catch (Exception ex) when (message.ParkId is null)
        {
            // As for a pin that cannot be read.
            EngineLog.PinUnreadable(_logger, ex, message.Step.Key, ctx.RunId);
            await HandBackAsync(ctx, message, stamp, UnreadablePinDelay * (1 + Random.Shared.NextDouble())).ConfigureAwait(false);
            return null;
        }

        switch (result)
        {
            case ParkStepResult.Parked:
                EngineLog.StepParked(_logger, message.Step.Key, ctx.RunId, reason, detail);
                if (_observabilityOptions.EnableOpenTelemetry)
                {
                    _telemetry.StepParkedCounter.Add(
                        1,
                        new KeyValuePair<string, object?>("flow_id", message.Flow.Id.ToString()),
                        new KeyValuePair<string, object?>("reason", reason.ToString()));
                }

                return null;
            case ParkStepResult.AlreadyParked or ParkStepResult.RunEnded:
                return null;
            case ParkStepResult.RunTerminating:
                return message with { Admission = Admission.EndOnly };
            default:
                return await FinishOnlyAsync(
                    ctx, message with { ParkId = null }, stamp, hasGraph, endedPark: result == ParkStepResult.ParkEnded ? message.ParkId : null).ConfigureAwait(false);
        }
    }

    private async Task<ParkStepResult> ParkAsync(IExecutionContext ctx, Delivery message, string? stamp, RunBlockedReason reason, string? detail)
    {
        var step = message.Step;
        string? inputs;
        try
        {
            inputs = JsonSerializer.Serialize(await MarkAgainAsync(ctx, message, stamp).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException)
        {
            // A handler put something into the inputs that JSON cannot hold. A poll starts again then.
            inputs = null;
        }

        return await _pinStore!.ParkStepAsync(new StepPark
        {
            RunId = ctx.RunId,
            FlowId = message.Flow.Id,
            StepKey = step.Key,
            StepType = inputs is null ? UnresolvedStepType : step.Type,
            InputsJson = inputs,
            PrincipalId = step.PrincipalId ?? ctx.PrincipalId,
            ParkId = message.ParkId,
            Reason = reason,
            Detail = detail is { Length: > MaxParkDetailLength } ? detail[..MaxParkDetailLength] : detail,
            FirstDelay = Configuration.ManifestPinningOptions.ParkMinDelay
        }).ConfigureAwait(false);
    }

    private const int MaxParkDetailLength = 512;

    /// <summary>
    /// A message that is not to claim its step continues the run from it if need be. Without the run's version, that has to wait until it is back.
    /// </summary>
    /// <param name="ctx">Execution context of the run.</param>
    /// <param name="message">The delivered message.</param>
    /// <param name="stamp">The version its inputs were built from.</param>
    /// <param name="hasGraph">Whether the run's version is there.</param>
    /// <param name="endedPark">The park the message was sent for, when that was over and another message has started the step.</param>
    /// <returns>What is left to do, or <see langword="null"/>.</returns>
    private async Task<Delivery?> FinishOnlyAsync(IExecutionContext ctx, Delivery message, string? stamp, bool hasGraph, Guid? endedPark)
    {
        if (hasGraph)
        {
            return message with { Admission = Admission.ContinueOnly };
        }

        if (message is { IsRecheck: true, IsRetry: false } && !await MayHaveExecutedAsync(ctx, message.Step.Key).ConfigureAwait(false))
        {
            return null;
        }

        // One that is late has nothing to finish before the step is over. Afterwards it may have gone on from the step while the version was there, and failed half way.
        if (endedPark is not null && !message.IsRetry && !await IsRecordedTerminalAsync(ctx.RunId, message.Step.Key).ConfigureAwait(false))
        {
            return null;
        }

        if (await _runtimeStore.GetRunStatusAsync(ctx.RunId).ConfigureAwait(false) == StepStatus.Running.ToString())
        {
            EngineLog.ContinuationWaitsForVersion(_logger, message.Step.Key, ctx.RunId);
            await HandBackAsync(ctx, message, stamp, MissingGraphDelay, endedPark).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>Has a message delivered again later, with the marks it came with, but as an ordinary one: without the id of its park.</summary>
    /// <remarks>
    /// Except for one whose park was over (<paramref name="endedPark"/>). It has to be told from an ordinary one next time as well, which would start a second chain of polls.
    /// </remarks>
    private async Task HandBackAsync(IExecutionContext ctx, Delivery message, string? stamp, TimeSpan delay, Guid? endedPark = null)
    {
        message.Step.Inputs = await MarkAgainAsync(ctx, message, stamp).ConfigureAwait(false);
        if (endedPark is { } id)
        {
            message.Step.Inputs[ReservedInputs.Park] = id.ToString();
        }

        await PutBackAsync(ctx, _flows.Find(message.Flow.Id) ?? message.Flow, message.Step, delay, runsTheStep: endedPark is null).ConfigureAwait(false);
    }

    /// <summary>The inputs of a message with the marks that were taken out of it.</summary>
    private async Task<IDictionary<string, object?>> MarkAgainAsync(IExecutionContext ctx, Delivery message, string? stamp)
    {
        var inputs = new Dictionary<string, object?>(message.Step.Inputs);
        if (message.IsRecheck && !await CouldHaveExecutedAsync(ctx, message.Step.Key).ConfigureAwait(false))
        {
            inputs[RecheckInput] = true;
        }

        if (message.IsRetry)
        {
            inputs[RetryInput] = true;
        }

        if (stamp is not null)
        {
            inputs[ReservedInputs.Manifest] = stamp;
        }

        return inputs;
    }

    /// <summary>
    /// <see cref="MayHaveExecutedAsync"/> for a message that goes on under a new id, by which nobody can tell any more that it is the one that executed the
    /// step. When the store does not answer either, it may be: such a message is looked at more closely, which costs a little and is never wrong.
    /// </summary>
    private async Task<bool> CouldHaveExecutedAsync(IExecutionContext ctx, string stepKey)
    {
        try
        {
            return await MayHaveExecutedAsync(ctx, stepKey).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The message must go back whatever is wrong with the store.
            return true;
        }
    }

    /// <summary>The claim of a delivered step.</summary>
    /// <param name="IsClaimed">Whether this delivery has it.</param>
    /// <param name="Lease">Its lease, when leases are on.</param>
    private readonly record struct StepClaim(bool IsClaimed, StepLease? Lease);

    /// <summary>Claims a step for this delivery; for one that was sent for a park, only while that park lasts.</summary>
    /// <remarks>O(1): one claim statement.</remarks>
    private async Task<StepClaim> ClaimAsync(Guid runId, string stepKey, Guid? parkId)
    {
        if (parkId is { } id)
        {
            var parked = await _pinStore!.TryClaimParkedStepAsync(runId, stepKey, id, _leaseKeeper?.OwnerId ?? string.Empty, _leaseKeeper?.Duration).ConfigureAwait(false);
            return new StepClaim(parked.Claimed, parked.Lease);
        }

        if (_leaseKeeper is { Duration: { } leaseDuration } keeper)
        {
            var lease = await _runtimeStore.TryAcquireStepLeaseAsync(runId, stepKey, keeper.OwnerId, leaseDuration).ConfigureAwait(false);
            return new StepClaim(lease is not null, lease);
        }

        return new StepClaim(await _runtimeStore.TryClaimStepAsync(runId, stepKey).ConfigureAwait(false), null);
    }

    /// <summary>
    /// Gives a step back that was claimed only to be ended, when it turns out that its run is not to end: the store and this process may read
    /// different clocks, and an operator's retry of another step moves the deadline.
    /// </summary>
    /// <remarks>
    /// Whoever claimed the step last has to see to it that somebody runs it: the worker before may have lost its lease to this delivery. The park still
    /// does so if there is one; otherwise the message comes back and starts from the beginning.
    /// </remarks>
    private async Task ReleaseUnendedAsync(IExecutionContext ctx, Delivery message, StepLease? lease)
    {
        await ReleaseClaimAsync(ctx.RunId, message.Step.Key, lease).ConfigureAwait(false);
        if (message.ParkId is null)
        {
            await HandBackAsync(ctx, message, (message.Flow as PinnedFlowDefinition)?.ManifestHash, UnreadablePinDelay * (1 + Random.Shared.NextDouble())).ConfigureAwait(false);
        }
    }

    /// <summary>The manifest of a run for a decision outside a step's delivery.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="registered">Its registered flow.</param>
    /// <returns>The flow to decide on, or why there is none. A store that cannot be read throws.</returns>
    private async ValueTask<RunManifest> ResolveManifestAsync(Guid runId, IFlowDefinition registered)
    {
        if (!HonoursPins)
        {
            return new RunManifest { Status = RunManifestStatus.Resolved, Flow = registered };
        }

        var pin = await _pinStore!.GetRunPinAsync(runId).ConfigureAwait(false);
        return pin.ManifestHash is null
            ? new RunManifest { Status = RunManifestStatus.Resolved, Flow = registered }
            : await _manifests!.GetAsync(_pinStore, registered, pin, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Makes the parked steps of a run that is to end due at once. Best-effort: they are tried again later in any case.</summary>
    /// <param name="runId">The run.</param>
    /// <remarks>One statement per terminating run and sweep; each park is only woken once.</remarks>
    private async Task WakeParksAsync(Guid runId)
    {
        if (_pinStore is null)
        {
            return;
        }

        try
        {
            await _pinStore.WakeParksAsync(runId).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EngineLog.WakeParksFailed(_logger, ex, runId);
        }
    }
}
