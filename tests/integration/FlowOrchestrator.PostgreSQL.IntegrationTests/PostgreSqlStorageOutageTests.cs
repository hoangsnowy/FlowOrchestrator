using FlowOrchestrator.Core.Storage;
using Npgsql;

namespace FlowOrchestrator.PostgreSQL.Tests;

/// <summary>What <see cref="StorageOutage"/> makes of the exceptions of Npgsql, taken from the driver itself.</summary>
public sealed class PostgreSqlStorageOutageTests(PostgreSqlFixture fixture) : IClassFixture<PostgreSqlFixture>
{
    private async Task<Exception> FailAsync(string sql, int commandTimeout = 30)
    {
        await using var conn = new NpgsqlConnection(fixture.ConnectionString);
        await conn.OpenAsync();
        await using var command = new NpgsqlCommand(sql, conn) { CommandTimeout = commandTimeout };
        return await Assert.ThrowsAnyAsync<NpgsqlException>(() => command.ExecuteNonQueryAsync());
    }

    [Theory]
    [InlineData("SELECT pg_terminate_backend(pg_backend_pid());")]
    [InlineData("DO $$ BEGIN RAISE EXCEPTION USING ERRCODE = '57P03'; END $$;")]
    [InlineData("DO $$ BEGIN RAISE EXCEPTION USING ERRCODE = '40P01'; END $$;")]
    [InlineData("BEGIN READ ONLY; CREATE TABLE never (id int);")]
    public async Task AConnectionThatIsEnded_AServerThatStarts_ADeadlock_AndAnOldPrimary_AreOutages(string sql)
    {
        // Arrange - in the statement

        // Act
        var failure = await FailAsync(sql);

        // Assert
        Assert.True(StorageOutage.IsTransient(failure));
    }

    [Fact]
    public async Task ACommandTimeout_IsAnOutage()
    {
        // Arrange
        const string slow = "SELECT pg_sleep(60);";

        // Act
        var failure = await FailAsync(slow, commandTimeout: 1);

        // Assert
        Assert.True(StorageOutage.IsTransient(failure));
    }

    [Fact]
    public async Task AnExhaustedPool_IsAnOutage()
    {
        // Arrange
        var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { MaxPoolSize = 1, Timeout = 1, ApplicationName = nameof(AnExhaustedPool_IsAnOutage) }.ConnectionString;
        await using var only = new NpgsqlConnection(connectionString);
        await only.OpenAsync();
        await using var second = new NpgsqlConnection(connectionString);

        // Act
        var failure = await Assert.ThrowsAnyAsync<NpgsqlException>(() => second.OpenAsync());

        // Assert
        Assert.True(StorageOutage.IsTransient(failure));
    }

    [Fact]
    public async Task AServerThatIsNotThere_IsAnOutage()
    {
        // Arrange
        await using var conn = new NpgsqlConnection("Host=127.0.0.1;Port=1;Database=x;Username=x;Password=x;Timeout=1");

        // Act
        var failure = await Assert.ThrowsAnyAsync<NpgsqlException>(() => conn.OpenAsync());

        // Assert
        Assert.True(StorageOutage.IsTransient(failure));
    }

    [Theory]
    [InlineData("SELECT * FROM no_such_table;")]
    [InlineData("SELECT '{\"a\":\"\\u0000\"}'::jsonb;")]
    [InlineData("SELECT 'x'::int;")]
    public async Task WhatWouldFailAgain_IsNoOutage(string sql)
    {
        // Arrange - in the statement

        // Act
        var failure = await FailAsync(sql);

        // Assert
        Assert.False(StorageOutage.IsTransient(failure));
    }
}
