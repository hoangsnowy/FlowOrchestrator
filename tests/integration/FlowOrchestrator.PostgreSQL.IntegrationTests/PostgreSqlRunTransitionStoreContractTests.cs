using Dapper;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.Testing.Shared;
using Npgsql;

namespace FlowOrchestrator.PostgreSQL.Tests;

/// <summary><see cref="RunTransitionStoreContract"/> against a real PostgreSQL.</summary>
public sealed class PostgreSqlRunTransitionStoreContractTests(PostgreSqlFixture fixture) : RunTransitionStoreContract, IClassFixture<PostgreSqlFixture>
{
    internal override FrontierStores CreateStores()
    {
        var store = new PostgreSqlFlowRunStore(fixture.ConnectionString);
        return new FrontierStores(store, store, store, new PostgreSqlOutputsRepository(fixture.ConnectionString)) { Signals = new PostgreSqlFlowSignalStore(fixture.ConnectionString) };
    }

    /// <summary>
    /// A worker is in the middle of taking b, with the statements of <see cref="PostgreSqlFlowRunStore.TryAcquireStepLeaseAsync"/>, when a
    /// repeated continuation wants to take b over. The claim it then finds is the worker's, not one that was left behind.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TakeOver_WhileAnotherWorkerIsTakingTheStep_IsRefused(bool expiredLease)
    {
        // Arrange
        var store = new PostgreSqlFlowRunStore(fixture.ConnectionString);
        var runId = Guid.NewGuid();
        await store.StartRunAsync(Guid.NewGuid(), "Transitions", runId, "manual", null, null);
        if (expiredLease)
        {
            Assert.NotNull(await store.TryAcquireStepLeaseAsync(runId, "b", "dead", TimeSpan.Zero));
        }

        await using var worker = new NpgsqlConnection(fixture.ConnectionString);
        await worker.OpenAsync(TestContext.Current.CancellationToken);
        await using var transaction = await worker.BeginTransactionAsync(TestContext.Current.CancellationToken);
        var process = await worker.ExecuteScalarAsync<int>("SELECT pg_backend_pid()", transaction: transaction);
        await worker.ExecuteAsync(
            """
            INSERT INTO flow_step_claims (run_id, step_key, claimed_at) VALUES (@runId, 'b', NOW()) ON CONFLICT DO NOTHING;
            INSERT INTO flow_step_leases (run_id, step_key, fence, owner, expires_at) VALUES (@runId, 'b', 1, 'worker', clock_timestamp() + interval '5 minutes')
            ON CONFLICT (run_id, step_key) DO UPDATE SET fence = flow_step_leases.fence + 1, owner = EXCLUDED.owner, expires_at = EXCLUDED.expires_at;
            """,
            new { runId }, transaction);

        // Act
        var skip = Task.Run(() => store.TryRecordSkippedStepAsync(new StepSkip(runId, "b", "Work", "unmet") { TakesOverAbandonedClaim = true }));
        await using (var observer = new NpgsqlConnection(fixture.ConnectionString))
        {
            while (await observer.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM pg_stat_activity WHERE @process = ANY(pg_blocking_pids(pid))", new { process }) == 0)
            {
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }
        }

        await transaction.CommitAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.False(await skip);
        Assert.Empty(await store.GetStepStatusesAsync(runId, ["b"]));
        Assert.Equal(1, await worker.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM flow_step_leases WHERE run_id = @runId AND expires_at > clock_timestamp()", new { runId }));
    }
}
