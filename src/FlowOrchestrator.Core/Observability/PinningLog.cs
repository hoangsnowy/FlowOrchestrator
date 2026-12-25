using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Core.Observability;

/// <summary>Log messages about pinned runs that do not come from the engine.</summary>
internal static partial class PinningLog
{
    [LoggerMessage(EventId = 1020, Level = LogLevel.Information, Message = "New runs of flow {FlowName} ({FlowId}) are pinned to version {FlowVersion}, manifest {ManifestHash}.")]
    public static partial void FlowPinned(ILogger logger, string flowName, Guid flowId, string flowVersion, string manifestHash);

    [LoggerMessage(EventId = 3043, Level = LogLevel.Error, Message = "Step {StepKey} of run {RunId} has not been able to run in this deployment for {ParkedFor} ({Reason}: {Detail}). Deploy what is missing, or unpin or cancel the run.")]
    public static partial void RunBlocked(ILogger logger, string stepKey, Guid runId, TimeSpan parkedFor, RunBlockedReason reason, string? detail);

    [LoggerMessage(EventId = 3049, Level = LogLevel.Warning, Message = "Step {StepKey} of run {RunId} could not run in this deployment for {ParkTimeout}. The run is ended as timed out.")]
    public static partial void ParkTimedOut(ILogger logger, string stepKey, Guid runId, TimeSpan parkTimeout);

    [LoggerMessage(EventId = 5070, Level = LogLevel.Debug, Message = "Sent parked step {StepKey} of run {RunId} again after {ParkedFor}.")]
    public static partial void ParkedStepSent(ILogger logger, string stepKey, Guid runId, TimeSpan parkedFor);

    [LoggerMessage(EventId = 5071, Level = LogLevel.Warning, Message = "Parked step {StepKey} of run {RunId} could not be sent. It is tried again later.")]
    public static partial void ParkedStepNotSent(ILogger logger, Exception ex, string stepKey, Guid runId);

    [LoggerMessage(EventId = 5072, Level = LogLevel.Warning, Message = "The sweep of parked steps failed. It runs again in a few seconds.")]
    public static partial void ParkSweepFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 5073, Level = LogLevel.Warning, Message = "Run {RunId} could not be ended although one of its steps has been parked for too long. It is tried again later.")]
    public static partial void ParkTimeoutFailed(ILogger logger, Exception ex, Guid runId);

    [LoggerMessage(EventId = 5074, Level = LogLevel.Warning, Message = "Run {RunId} is pinned to a manifest version that is not available ({Detail}). Its queued steps are sent again, and nothing else is recovered.")]
    public static partial void RecoveryWithoutManifest(ILogger logger, Guid runId, string? detail);

    [LoggerMessage(EventId = 1021, Level = LogLevel.Warning, Message = "This host pins runs, but these hosts do not honour pins and execute steps of pinned runs from their own manifest: {Hosts}. Turn UseManifestPinning() on there, and only then pin flows.")]
    public static partial void OtherHostsIgnorePins(ILogger logger, string hosts);

    [LoggerMessage(EventId = 1022, Level = LogLevel.Error, Message = "This host does not honour pinned runs, and {RunCount} pinned runs of its flows are in flight. It executes their steps from its own manifest. Turn UseManifestPinning() on, or unpin the runs from a host that has it.")]
    public static partial void HostIgnoresPins(ILogger logger, int runCount);

    [LoggerMessage(EventId = 1023, Level = LogLevel.Warning, Message = "Flow {FlowName} ({FlowId}) has runs in flight on {ManifestCount} different manifests that all call themselves version {FlowVersion}. Raise Version when the steps change, and do not let them depend on settings that differ between hosts.")]
    public static partial void VersionsWithOneName(ILogger logger, string flowName, Guid flowId, int manifestCount, string flowVersion);

    [LoggerMessage(EventId = 1024, Level = LogLevel.Warning, Message = "{RunCount} pinned runs are in flight whose flow this host does not register. If its class was removed, nobody finishes them; if another application shares the database, all is well.")]
    public static partial void PinnedRunsOfUnknownFlows(ILogger logger, int runCount);

    [LoggerMessage(EventId = 3044, Level = LogLevel.Information, Message = "Run {RunId} was released from manifest version {ManifestHash} by {RequestedBy}. It follows the latest manifest from now on.")]
    public static partial void RunUnpinned(ILogger logger, Guid runId, string manifestHash, string requestedBy);

    [LoggerMessage(EventId = 5075, Level = LogLevel.Warning, Message = "Could not check the hosts and versions of pinned runs. Trying again later.")]
    public static partial void WatchFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 1025, Level = LogLevel.Warning, Message = "Flow {FlowName} ({FlowId}) is pinned, and this host has no step handler for: {StepTypes}. Another host has to run these steps.")]
    public static partial void HandlersMissing(ILogger logger, string flowName, Guid flowId, string stepTypes);

    [LoggerMessage(EventId = 1026, Level = LogLevel.Warning, Message = "The current manifest version of flow {FlowName} ({FlowId}) could not be stored at startup. The first run that is started stores it.")]
    public static partial void VersionNotSavedYet(ILogger logger, Exception ex, string flowName, Guid flowId);
}
