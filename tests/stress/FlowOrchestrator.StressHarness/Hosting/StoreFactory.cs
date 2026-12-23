using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.PostgreSQL;
using FlowOrchestrator.SqlServer;
using FlowOrchestrator.StressHarness.Cli;

namespace FlowOrchestrator.StressHarness.Hosting;

/// <summary>
/// The coordinator's own read handle on a scenario database — the library's store classes, used
/// outside any host, so invariants are checked against exactly what the replicas persisted.
/// </summary>
internal static class StoreFactory
{
    /// <summary>Creates a run store (which is also the runtime store) for <paramref name="backend"/>.</summary>
    /// <param name="backend">SQL Server or PostgreSQL.</param>
    /// <param name="connectionString">The scenario's database.</param>
    /// <returns>Run store and runtime store (the same instance).</returns>
    public static (IFlowRunStore Runs, IFlowRunRuntimeStore Runtime) Create(Backend backend, string connectionString)
    {
        switch (backend)
        {
            case Backend.SqlServer:
                var sql = new SqlFlowRunStore(connectionString);
                return (sql, sql);
            case Backend.PostgreSql:
                var pg = new PostgreSqlFlowRunStore(connectionString);
                return (pg, pg);
            default:
                throw new ArgumentException("The multi-process scenarios need a shared database backend.", nameof(backend));
        }
    }

    /// <summary>
    /// Reads a waiter's <c>ExpiresAt</c> straight from the waiter table (the signal store classes are not
    /// public on every branch). <see langword="null"/> while the step has not parked yet.
    /// </summary>
    /// <param name="backend">SQL Server or PostgreSQL.</param>
    /// <param name="connectionString">The scenario's database.</param>
    /// <param name="runId">Run.</param>
    /// <param name="stepKey">The WaitForSignal step key.</param>
    /// <returns>The expiry, or <see langword="null"/>.</returns>
    public static async Task<DateTimeOffset?> GetWaiterExpiryAsync(Backend backend, string connectionString, Guid runId, string stepKey)
    {
        if (backend == Backend.PostgreSql)
        {
            await using var pg = new Npgsql.NpgsqlConnection(connectionString);
            // Npgsql materialises timestamptz as a UTC DateTime, which Dapper will not cast to DateTimeOffset.
            var utc = await Dapper.SqlMapper.ExecuteScalarAsync<DateTime?>(pg,
                "SELECT expires_at FROM flow_signal_waiters WHERE run_id = @runId AND step_key = @stepKey", new { runId, stepKey }).ConfigureAwait(false);
            return utc is { } u ? new DateTimeOffset(DateTime.SpecifyKind(u, DateTimeKind.Utc)) : null;
        }

        await using var sql = new Microsoft.Data.SqlClient.SqlConnection(connectionString);
        return await Dapper.SqlMapper.ExecuteScalarAsync<DateTimeOffset?>(sql,
            "SELECT ExpiresAt FROM FlowSignalWaiters WHERE RunId = @runId AND StepKey = @stepKey", new { runId, stepKey }).ConfigureAwait(false);
    }
}
