using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Core.Observability;

/// <summary>Log messages about pinned runs that do not come from the engine.</summary>
internal static partial class PinningLog
{
    [LoggerMessage(EventId = 1020, Level = LogLevel.Information, Message = "New runs of flow {FlowName} ({FlowId}) are pinned to version {FlowVersion}, manifest {ManifestHash}.")]
    public static partial void FlowPinned(ILogger logger, string flowName, Guid flowId, string flowVersion, string manifestHash);

    [LoggerMessage(EventId = 1025, Level = LogLevel.Warning, Message = "Flow {FlowName} ({FlowId}) is pinned, and this host has no step handler for: {StepTypes}. Another host has to run these steps.")]
    public static partial void HandlersMissing(ILogger logger, string flowName, Guid flowId, string stepTypes);

    [LoggerMessage(EventId = 1026, Level = LogLevel.Warning, Message = "The current manifest version of flow {FlowName} ({FlowId}) could not be stored at startup. The first run that is started stores it.")]
    public static partial void VersionNotSavedYet(ILogger logger, Exception ex, string flowName, Guid flowId);
}
