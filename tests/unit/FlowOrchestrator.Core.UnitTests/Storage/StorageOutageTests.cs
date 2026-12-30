using System.ComponentModel;
using System.Data.Common;
using System.Net.Sockets;
using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.Core.Tests.Storage;

/// <summary>
/// <see cref="StorageOutage.IsTransient"/> (#304): which exceptions are a storage outage, which the dashboard answers with 503 and after which the engine runs a step again,
/// and which stay faults.
/// </summary>
public sealed class StorageOutageTests
{
    /// <summary>A provider exception whose transient flag is set the way Npgsql sets it.</summary>
    private sealed class FakeDbException(string message, bool isTransient = false, Exception? inner = null, string? state = null)
        : DbException(message, inner)
    {
        public override bool IsTransient { get; } = isTransient;

        public override string? SqlState { get; } = state;
    }

    [Fact]
    public void A_provider_exception_reporting_IsTransient_is_an_outage()
    {
        // Arrange — Npgsql's shape: NpgsqlException.IsTransient for a network error or timeout.
        var exception = new FakeDbException("Exception while reading from stream", isTransient: true);

        // Act
        var transient = StorageOutage.IsTransient(exception);

        // Assert
        Assert.True(transient);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("socket")]
    [InlineData("io")]
    [InlineData("win32")]
    public void A_provider_exception_caused_by_a_transport_failure_is_an_outage(string cause)
    {
        // Arrange — SqlClient's shape: IsTransient stays false, the transport failure is the inner exception
        // (a command timeout or a lost connection wraps a Win32Exception).
        Exception inner = cause switch
        {
            "timeout" => new TimeoutException(),
            "socket" => new SocketException((int)SocketError.ConnectionRefused),
            "io" => new IOException("Unable to read data from the transport connection."),
            _ => new Win32Exception(258, "The wait operation timed out."),
        };
        var exception = new FakeDbException("Execution Timeout Expired.", inner: inner);

        // Act
        var transient = StorageOutage.IsTransient(exception);

        // Assert
        Assert.True(transient);
    }

    [Fact]
    public void A_wrapped_transient_provider_exception_is_an_outage()
    {
        // Arrange — a store or the engine rethrowing the driver exception as an inner exception.
        var exception = new InvalidOperationException("Store call failed.", new FakeDbException("down", isTransient: true));

        // Act
        var transient = StorageOutage.IsTransient(exception);

        // Assert
        Assert.True(transient);
    }

    [Theory]
    [InlineData("55000", true)]
    [InlineData("25006", true)]
    [InlineData("23505", false)]
    [InlineData("42P01", false)]
    public void What_Npgsql_does_not_call_transient_is_told_by_its_SQLSTATE(string state, bool expected)
    {
        // Arrange - 55000: the database does not accept connections for the moment. 25006: it is read-only after a failover.
        var exception = new FakeDbException("Reported by the server.", state: state);

        // Act
        var transient = StorageOutage.IsTransient(exception);

        // Assert
        Assert.Equal(expected, transient);
    }

    [Fact]
    public void A_non_transient_provider_exception_stays_a_fault()
    {
        // Arrange — a constraint violation or a syntax error: no transient flag, no transport cause.
        var exception = new FakeDbException("Violation of PRIMARY KEY constraint.");

        // Act
        var transient = StorageOutage.IsTransient(exception);

        // Assert
        Assert.False(transient);
    }

    [Fact]
    public void A_transport_failure_outside_any_provider_exception_stays_a_fault()
    {
        // Arrange — a timeout that did not come from the storage (an outbound HTTP call, say).
        var exception = new TimeoutException("The operation has timed out.");

        // Act
        var transient = StorageOutage.IsTransient(exception);

        // Assert
        Assert.False(transient);
    }

    [Fact]
    public void A_transport_failure_wrapping_a_provider_exception_counts_only_through_the_provider()
    {
        // Arrange — the transport failure sits ABOVE a non-transient provider exception, not below it.
        var exception = new IOException("outer", new FakeDbException("Violation of UNIQUE KEY constraint."));

        // Act
        var transient = StorageOutage.IsTransient(exception);

        // Assert
        Assert.False(transient);
    }

    [Theory]
    [InlineData("40613", true)]
    [InlineData("1205", true)]
    [InlineData("921", true)]
    [InlineData("3906", true)]
    // The connection was cut while a statement ran: which of these comes first depends on the moment.
    [InlineData("596", true)]
    [InlineData("3980", true)]
    [InlineData("4083", true)]
    [InlineData("0", true)]
    // All that a login hears while its database is being taken offline or brought back.
    [InlineData("18456", true)]
    [InlineData("927", true)]
    [InlineData("941", true)]
    [InlineData("952", true)]
    [InlineData("49802", true)]
    [InlineData("10936", true)]
    [InlineData("2627", false)]
    [InlineData("547", false)]
    [InlineData("208", false)]
    [InlineData("229", false)]
    [InlineData("8152", false)]
    [InlineData("not a number", false)]
    [InlineData(null, false)]
    public void What_SQL_Server_reports_itself_is_told_by_its_number(string? number, bool expected)
    {
        // Arrange - SqlClient stores the number of the first error under this key.
        var exception = new FakeDbException("Reported by the server.");
        if (number is not null)
        {
            exception.Data["HelpLink.EvtID"] = number;
        }

        // Act
        var transient = StorageOutage.IsTransient(exception);

        // Assert
        Assert.Equal(expected, transient);
    }

    [Theory]
    [InlineData("Microsoft.Data.SqlClient", true)]
    [InlineData("MyApp", false)]
    [InlineData(null, false)]
    public void An_exhausted_pool_is_an_outage_only_when_the_driver_reports_it(string? source, bool expected)
    {
        // Arrange
        var exception = new InvalidOperationException("Timeout expired prior to obtaining a connection from the pool.") { Source = source };

        // Act
        var transient = StorageOutage.IsTransient(exception);

        // Assert
        Assert.Equal(expected, transient);
    }
}
