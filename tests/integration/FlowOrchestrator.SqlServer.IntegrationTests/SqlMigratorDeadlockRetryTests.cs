using Dapper;
using Microsoft.Data.SqlClient;

namespace FlowOrchestrator.SqlServer.Tests;

/// <summary>
/// <see cref="FlowOrchestratorSqlMigrator.RunWithDeadlockRetryAsync"/>: a host that starts while another host
/// builds an index online can be chosen as a deadlock victim (error 1205); the migration pass is idempotent, so it
/// is re-run instead of failing the start. The deadlock used here is a real one, provoked on SQL Server, so the
/// predicate is tested against the exception the driver actually throws.
/// </summary>
public sealed class SqlMigratorDeadlockRetryTests(SqlServerFixture fixture) : IClassFixture<SqlServerFixture>
{
    /// <summary>
    /// Provokes a real deadlock between two transactions that update two tables in opposite order. The session
    /// with DEADLOCK_PRIORITY LOW is the victim, so its exception (number 1205) is the one returned.
    /// </summary>
    private async Task<SqlException> ProvokeDeadlockAsync()
    {
        var a = $"DeadlockA_{Guid.NewGuid():N}";
        var b = $"DeadlockB_{Guid.NewGuid():N}";
        await using (var setup = new SqlConnection(fixture.ConnectionString))
        {
            await setup.ExecuteAsync($"CREATE TABLE [{a}] (Id INT PRIMARY KEY, V INT); INSERT [{a}] VALUES (1, 0); CREATE TABLE [{b}] (Id INT PRIMARY KEY, V INT); INSERT [{b}] VALUES (1, 0);");
        }

        await using var first = new SqlConnection(fixture.ConnectionString);
        await using var second = new SqlConnection(fixture.ConnectionString);
        await first.OpenAsync();
        await second.OpenAsync();
        await using var firstTx = await first.BeginTransactionAsync();
        await using var secondTx = await second.BeginTransactionAsync();
        await first.ExecuteAsync($"UPDATE [{a}] SET V = 1", transaction: firstTx);
        await second.ExecuteAsync($"SET DEADLOCK_PRIORITY LOW; UPDATE [{b}] SET V = 1", transaction: secondTx);

        // Cross updates: whichever order they reach the server in, the two sessions now wait on each other.
        var firstCross = first.ExecuteAsync($"UPDATE [{b}] SET V = 2", transaction: firstTx, commandTimeout: 60);
        var victim = await Assert.ThrowsAsync<SqlException>(
            () => second.ExecuteAsync($"UPDATE [{a}] SET V = 2", transaction: secondTx, commandTimeout: 60));
        await firstCross;
        await firstTx.RollbackAsync();
        return victim;
    }

    [Fact]
    public async Task A_deadlock_victim_is_retried_and_the_pass_succeeds()
    {
        // Arrange
        var deadlock = await ProvokeDeadlockAsync();
        var calls = 0;
        var retried = new List<int>();

        // Act
        await FlowOrchestratorSqlMigrator.RunWithDeadlockRetryAsync(
            _ => ++calls == 1 ? Task.FromException(deadlock) : Task.CompletedTask,
            retried.Add,
            attempts: 5,
            backoff: TimeSpan.Zero,
            CancellationToken.None);

        // Assert
        Assert.Equal(1205, deadlock.Number);
        Assert.Equal(2, calls);
        Assert.Equal([1], retried);
    }

    [Fact]
    public async Task Any_other_sql_error_is_not_retried()
    {
        // Arrange — a divide-by-zero is a fault, not a deadlock.
        SqlException fault;
        await using (var conn = new SqlConnection(fixture.ConnectionString))
        {
            fault = await Assert.ThrowsAsync<SqlException>(() => conn.ExecuteScalarAsync<int>("SELECT 1 / 0"));
        }

        var calls = 0;

        // Act
        var error = await Record.ExceptionAsync(() => FlowOrchestratorSqlMigrator.RunWithDeadlockRetryAsync(
            _ => { calls++; return Task.FromException(fault); },
            _ => { },
            attempts: 5,
            backoff: TimeSpan.Zero,
            CancellationToken.None));

        // Assert
        Assert.Same(fault, error);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task A_deadlock_on_every_attempt_propagates_after_the_attempt_limit()
    {
        // Arrange
        var deadlock = await ProvokeDeadlockAsync();
        var calls = 0;
        var retried = new List<int>();

        // Act
        var error = await Record.ExceptionAsync(() => FlowOrchestratorSqlMigrator.RunWithDeadlockRetryAsync(
            _ => { calls++; return Task.FromException(deadlock); },
            retried.Add,
            attempts: 3,
            backoff: TimeSpan.Zero,
            CancellationToken.None));

        // Assert
        Assert.Same(deadlock, error);
        Assert.Equal(3, calls);
        Assert.Equal([1, 2], retried);
    }
}
