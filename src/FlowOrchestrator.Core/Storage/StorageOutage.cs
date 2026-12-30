using System.ComponentModel;
using System.Data.Common;
using System.Globalization;
using System.Net.Sockets;

namespace FlowOrchestrator.Core.Storage;

/// <summary>
/// Tells a passing failure of the storage from a lasting one: the database is unreachable, busy, failing over or refusing connections, and the same call can
/// succeed later. The engine then runs the step again instead of failing it, and the dashboard answers 503 (#304).
/// </summary>
/// <remarks>
/// <para>
/// Compiled into Core and the dashboard, which do not share internals. Neither references a database driver, so the verdict rests on <see cref="DbException"/>, which every
/// ADO.NET provider derives from. An exception is an outage when its chain holds a <see cref="DbException"/>
/// that reports <see cref="DbException.IsTransient"/> (Npgsql does, for network errors, timeouts, deadlocks and a server that shuts down), or that
/// was itself caused by a transport failure — a <see cref="TimeoutException"/>, <see cref="SocketException"/>,
/// <see cref="IOException"/> or <see cref="Win32Exception"/>. The second arm is what catches SQL Server:
/// <c>Microsoft.Data.SqlClient</c> does not override <see cref="DbException.IsTransient"/>, and wraps a command
/// timeout or a lost connection around a <see cref="Win32Exception"/>.
/// </para>
/// <para>
/// What SQL Server itself reports during a failover, or while it is short of something, has no such cause. It is told by its number, which SqlClient also puts into
/// <see cref="Exception.Data"/>. A pool without a free connection is an <see cref="InvalidOperationException"/> of the driver.
/// </para>
/// <para>
/// A constraint violation, a syntax error or a value the database refuses is none of these: the same call would fail again.
/// </para>
/// </remarks>
internal static class StorageOutage
{
    // Bounds the walk over a pathological (or cyclic, via a misbehaving provider) InnerException chain.
    private const int MaxDepth = 8;

    /// <summary>Key under which SqlClient stores the number of the first error in <see cref="Exception.Data"/>.</summary>
    private const string SqlErrorNumberKey = "HelpLink.EvtID";

    /// <summary>What PostgreSQL answers on the old primary after a failover. Npgsql does not call it transient.</summary>
    private const string ReadOnlyTransaction = "25006";

    /// <summary>What PostgreSQL answers when a database does not accept connections for the moment. Npgsql does not call it transient, and the stores run nothing else that ends with it.</summary>
    private const string NotAcceptingConnections = "55000";

    private const string SqlClientAssembly = "Microsoft.Data.SqlClient";

    private const string RetryLaterKey = "FlowOrchestrator.RetryLater";

    /// <summary>Marks an exception as one after which the same request can succeed later, so that the dashboard answers 503 and not 500.</summary>
    /// <param name="exception">The exception.</param>
    /// <returns>The same exception.</returns>
    internal static Exception RetryLater(Exception exception)
    {
        exception.Data[RetryLaterKey] = true;
        return exception;
    }

    /// <summary>Whether <see cref="RetryLater"/> has marked an exception.</summary>
    /// <param name="exception">The exception.</param>
    internal static bool IsRetryLater(Exception exception) => exception.Data[RetryLaterKey] is true;

    /// <summary>Returns whether <paramref name="exception"/> is a passing failure of the storage.</summary>
    /// <param name="exception">The exception a storage call ended with.</param>
    /// <returns><see langword="true"/> when a retry of the same call can be expected to succeed later.</returns>
    internal static bool IsTransient(Exception exception)
    {
        var current = exception;
        for (var depth = 0; current is not null && depth < MaxDepth; depth++, current = current.InnerException)
        {
            if (current is DbException db
                    ? db.IsTransient || db.SqlState is ReadOnlyTransaction or NotAcceptingConnections || HasTransportCause(db.InnerException) || IsPassingSqlServerError(db)
                    : current is InvalidOperationException { Source: SqlClientAssembly })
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

    private static bool IsPassingSqlServerError(DbException exception)
        => exception.Data[SqlErrorNumberKey] is string text
            && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            && number is
                // Short of memory, locks or workers; a deadlock or a lock timeout.
                701 or 1204 or 1205 or 1222 or 8628 or 8645 or 8651 or 10928 or 10929 or 10930 or 10936 or 17197
                // The connection was cut. Which one comes first depends on what the session was doing; 0 is from the driver: the connection is beyond repair, or the result was cut off.
                or 0 or 596 or 3980 or 4083
                // The server or the database is starting, stopping or moving to another replica.
                or 615 or 921 or 922 or 927 or 941 or 952 or 976 or 982 or 983 or 3906 or 3947 or 3948 or 4060 or 4221 or 6005 or 18401
                // A login that is refused. Mostly it is all that a client hears while the database is being taken offline or brought back; after a change of the password, the call succeeds
                // once the host has the new one.
                or 18456
                // Azure SQL: reconfiguration, throttling, a paused pool.
                or 40143 or 40197 or 40501 or 40540 or 40613 or 40642 or 40648 or 40675 or 42108 or 42109 or 49802 or 49918 or 49919 or 49920;
}
