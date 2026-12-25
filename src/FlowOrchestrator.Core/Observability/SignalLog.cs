using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Core.Observability;

/// <summary>
/// Source-generated <see cref="LoggerMessage"/> methods for the signal-delivery path
/// (<c>FlowSignalDispatcher</c>). Mirrors the <see cref="EngineLog"/> pattern: allocation-free,
/// AOT-friendly delegates with stable <see cref="EventId"/> values.
/// </summary>
/// <remarks>
/// The events describe failures that are deliberately swallowed: the signal is durably persisted before the
/// step is woken, and the caller is told the delivery succeeded. Swallowing them silently would be wrong,
/// because the step then wakes a minute or two later than it should, and with the sweep of unsent
/// dispatches turned off only at its safety-net invocation, which is 24 hours away when the step declares no
/// <c>timeoutSeconds</c>. Event IDs: 4001 and 4002, and 4400–4499 for those added since 2.2, because the webhook pipeline has 4000–4099.
/// </remarks>
internal static partial class SignalLog
{
    /// <summary>Logs a delivered signal whose step this host could not wake.</summary>
    /// <param name="logger">Logger, or <see langword="null"/> when none was injected.</param>
    /// <param name="ex">The failure of the store or of the runtime.</param>
    /// <param name="runId">Run owning the parked step.</param>
    /// <param name="stepKey">Step that is left to the sweep.</param>
    public static void ResumeDispatchFailed(ILogger? logger, Exception ex, Guid runId, string stepKey)
    {
        if (logger is not null)
        {
            ResumeDispatchFailedCore(logger, ex, runId, stepKey);
        }
    }

    /// <summary>Logs a delivered signal that is not recorded as something to be sent: when the step cannot be woken now, nobody will.</summary>
    /// <param name="logger">Logger, or <see langword="null"/> when none was injected.</param>
    /// <param name="ex">The store's failure.</param>
    /// <param name="runId">Run owning the parked step.</param>
    /// <param name="stepKey">Step whose signal has come.</param>
    public static void DispatchNotRecorded(ILogger? logger, Exception ex, Guid runId, string stepKey)
    {
        if (logger is not null)
        {
            DispatchNotRecordedCore(logger, ex, runId, stepKey);
        }
    }

    /// <summary>Logs a step that was woken, but may be sent once more, because that could not be noted.</summary>
    /// <param name="logger">Logger, or <see langword="null"/> when none was injected.</param>
    /// <param name="ex">The store's failure.</param>
    /// <param name="runId">Run owning the parked step.</param>
    /// <param name="stepKey">Step that was woken.</param>
    public static void DispatchNotNoted(ILogger? logger, Exception ex, Guid runId, string stepKey)
    {
        if (logger is not null)
        {
            DispatchNotNotedCore(logger, ex, runId, stepKey);
        }
    }

    /// <summary>Logs a wait that is missing from the metrics.</summary>
    /// <param name="logger">Logger, or <see langword="null"/> when none was injected.</param>
    /// <param name="ex">The store's failure.</param>
    /// <param name="runId">Run owning the step.</param>
    /// <param name="stepKey">Step that has waited.</param>
    public static void WaitNotMeasured(ILogger? logger, Exception ex, Guid runId, string stepKey)
    {
        if (logger is not null)
        {
            WaitNotMeasuredCore(logger, ex, runId, stepKey);
        }
    }

    /// <summary>Logs a claim-state read that failed, forcing the slower delayed resume path.</summary>
    /// <param name="logger">Logger, or <see langword="null"/> when none was injected.</param>
    /// <param name="ex">The claim-store failure.</param>
    /// <param name="runId">Run owning the parked step.</param>
    /// <param name="stepKey">Step whose claim state could not be read.</param>
    public static void ClaimStateUnreadable(ILogger? logger, Exception ex, Guid runId, string stepKey)
    {
        if (logger is not null)
        {
            ClaimStateUnreadableCore(logger, ex, runId, stepKey);
        }
    }

    [LoggerMessage(
        EventId = 4001,
        Level = LogLevel.Warning,
        Message = "Signal delivered for run {RunId} step {StepKey}, but the step could not be woken. The sweep of unsent dispatches sends it when it still waits after UnsentDispatchTimeout; with that turned off, it wakes at its safety-net invocation.")]
    private static partial void ResumeDispatchFailedCore(ILogger logger, Exception ex, Guid runId, string stepKey);

    [LoggerMessage(
        EventId = 4401,
        Level = LogLevel.Warning,
        Message = "Signal delivered for run {RunId} step {StepKey}, but its dispatch could not be recorded. If the step cannot be woken now either, it sleeps until its safety-net invocation.")]
    private static partial void DispatchNotRecordedCore(ILogger logger, Exception ex, Guid runId, string stepKey);

    [LoggerMessage(
        EventId = 4402,
        Level = LogLevel.Warning,
        Message = "Signal delivered for run {RunId} step {StepKey}, and the step was sent, but that could not be noted. It may be sent once more, which the execution claim absorbs.")]
    private static partial void DispatchNotNotedCore(ILogger logger, Exception ex, Guid runId, string stepKey);

    [LoggerMessage(
        EventId = 4403,
        Level = LogLevel.Debug,
        Message = "Signal delivered for run {RunId} step {StepKey}, but how long the step has waited could not be read.")]
    private static partial void WaitNotMeasuredCore(ILogger logger, Exception ex, Guid runId, string stepKey);

    [LoggerMessage(
        EventId = 4002,
        Level = LogLevel.Warning,
        Message = "Could not read claim state for run {RunId} step {StepKey}; falling back to the delayed resume path, which reinstates scheduled-set latency on polling runtimes.")]
    private static partial void ClaimStateUnreadableCore(ILogger logger, Exception ex, Guid runId, string stepKey);
}
