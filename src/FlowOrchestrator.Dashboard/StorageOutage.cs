using System.ComponentModel;
using System.Data.Common;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Dashboard;

/// <summary>
/// Classifies an exception escaping a dashboard endpoint as a transient storage outage (#304): the backing
/// database is unreachable, timing out or refusing connections, and the same request can succeed later.
/// </summary>
/// <remarks>
/// <para>
/// The dashboard references no database driver, so the verdict rests on <see cref="DbException"/>, which every
/// ADO.NET provider derives from. An exception is an outage when its chain holds a <see cref="DbException"/>
/// that either reports <see cref="DbException.IsTransient"/> (Npgsql does, for network errors and timeouts) or
/// was itself caused by a transport failure — a <see cref="TimeoutException"/>, <see cref="SocketException"/>,
/// <see cref="IOException"/> or <see cref="Win32Exception"/>. The second arm is what catches SQL Server:
/// <c>Microsoft.Data.SqlClient</c> 8 does not override <see cref="DbException.IsTransient"/>, and wraps a command
/// timeout or a lost connection around a <see cref="Win32Exception"/>.
/// </para>
/// <para>
/// A constraint violation, a syntax error or a deadlock victim carries none of those causes, stays a fault, and
/// keeps surfacing as an unhandled exception: those are bugs, not outages. A connection-pool timeout surfaces
/// from SqlClient as <see cref="InvalidOperationException"/> without a <see cref="DbException"/> and is likewise
/// left alone.
/// </para>
/// </remarks>
internal static class StorageOutage
{
    // Bounds the walk over a pathological (or cyclic, via a misbehaving provider) InnerException chain.
    private const int MaxDepth = 8;

    /// <summary>Returns whether <paramref name="exception"/> is a transient storage outage.</summary>
    /// <param name="exception">The exception that escaped an endpoint.</param>
    /// <returns><see langword="true"/> when a retry of the same request can be expected to succeed later.</returns>
    internal static bool IsTransient(Exception exception)
    {
        var current = exception;
        for (var depth = 0; current is not null && depth < MaxDepth; depth++, current = current.InnerException)
        {
            if (current is DbException db && (db.IsTransient || HasTransportCause(db.InnerException)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasTransportCause(Exception? exception)
    {
        var current = exception;
        for (var depth = 0; current is not null && depth < MaxDepth; depth++, current = current.InnerException)
        {
            if (current is TimeoutException or SocketException or IOException or Win32Exception)
            {
                return true;
            }
        }

        return false;
    }
}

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
    [LoggerMessage(EventId = 4200, Level = LogLevel.Warning, Message = "Flow dashboard answered {Method} {Path} with 503: the flow storage is temporarily unavailable.")]
    public static partial void StorageUnavailable(ILogger logger, string method, string path, Exception exception);
}
