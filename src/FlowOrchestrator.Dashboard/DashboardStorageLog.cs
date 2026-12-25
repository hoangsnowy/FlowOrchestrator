using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Dashboard;

/// <summary>
/// Source-generated <see cref="LoggerMessage"/> methods for dashboard API storage outages. EventIds 4200–4299 are
/// reserved for dashboard API storage events.
/// </summary>
internal static partial class DashboardStorageLog
{
    /// <summary>Logs a request answered 503 because its storage call failed transiently.</summary>
    /// <param name="logger">The logger.</param>
    /// <param name="method">HTTP method of the request.</param>
    /// <param name="path">Request path.</param>
    /// <param name="exception">The storage exception; logged so the outage cause stays diagnosable.</param>
    [LoggerMessage(EventId = 4200, Level = LogLevel.Warning, Message = "Flow dashboard answered {Method} {Path} with 503: the flow storage is temporarily unavailable, or the first request with the same key has not started its run yet.")]
    public static partial void StorageUnavailable(ILogger logger, string method, string path, Exception exception);
}
