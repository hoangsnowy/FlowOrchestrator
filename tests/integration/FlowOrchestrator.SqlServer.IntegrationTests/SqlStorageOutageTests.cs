using FlowOrchestrator.Core.Storage;
using Microsoft.Data.SqlClient;

namespace FlowOrchestrator.SqlServer.Tests;

/// <summary>
/// <see cref="StorageOutage"/> knows SqlClient's exceptions without a reference to it, by a key in their data and by the name of the assembly. These come from the driver
/// itself, so that an update of it which changes either is noticed.
/// </summary>
public sealed class SqlStorageOutageTests(SqlServerFixture fixture) : IClassFixture<SqlServerFixture>
{
    private async Task<Exception> FailAsync(string sql, int commandTimeout = 30)
    {
        await using var conn = new SqlConnection(fixture.ConnectionString);
        await conn.OpenAsync();
        await using var command = new SqlCommand(sql, conn) { CommandTimeout = commandTimeout };
        return await Assert.ThrowsAnyAsync<SqlException>(() => command.ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task ALockTimeout_WhichTheServerReportsByNumber_IsAnOutage()
    {
        // Arrange - another connection holds the table
        var table = $"Outage_{Guid.NewGuid():N}";
        await using var holder = new SqlConnection(fixture.ConnectionString);
        await holder.OpenAsync();
        await using (var hold = new SqlCommand($"CREATE TABLE {table} (Id INT); BEGIN TRANSACTION; INSERT INTO {table} WITH (TABLOCKX) VALUES (1);", holder))
        {
            await hold.ExecuteNonQueryAsync();
        }

        // Act
        var failure = await FailAsync($"SET LOCK_TIMEOUT 1; SELECT * FROM {table};");

        // Assert
        Assert.Equal(1222, Assert.IsType<SqlException>(failure).Number);
        Assert.True(StorageOutage.IsTransient(failure));
    }

    [Fact]
    public async Task ACommandTimeout_IsAnOutage()
    {
        // Arrange
        const string slow = "WAITFOR DELAY '00:01:00';";

        // Act
        var failure = await FailAsync(slow, commandTimeout: 1);

        // Assert
        Assert.True(StorageOutage.IsTransient(failure));
    }

    [Fact]
    public async Task AnExhaustedPool_IsAnOutage()
    {
        // Arrange
        var connectionString = new SqlConnectionStringBuilder(fixture.ConnectionString) { MaxPoolSize = 1, ConnectTimeout = 1, ApplicationName = nameof(AnExhaustedPool_IsAnOutage) }.ConnectionString;
        await using var only = new SqlConnection(connectionString);
        await only.OpenAsync();
        await using var second = new SqlConnection(connectionString);

        // Act
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => second.OpenAsync());

        // Assert
        Assert.True(StorageOutage.IsTransient(failure));
    }

    [Fact]
    public async Task AServerThatIsNotThere_IsAnOutage()
    {
        // Arrange
        await using var conn = new SqlConnection("Server=127.0.0.1,1;Database=x;User Id=x;Password=x;Connect Timeout=1;ConnectRetryCount=0;Encrypt=False");

        // Act
        var failure = await Assert.ThrowsAnyAsync<SqlException>(() => conn.OpenAsync());

        // Assert
        Assert.True(StorageOutage.IsTransient(failure));
    }

    [Theory]
    [InlineData("SELECT * FROM NoSuchTable;")]
    [InlineData("DECLARE @t TABLE (Id INT PRIMARY KEY); INSERT INTO @t VALUES (1), (1);")]
    [InlineData("SELECT CAST('x' AS INT);")]
    public async Task WhatWouldFailAgain_IsNoOutage(string sql)
    {
        // Arrange - in the statement

        // Act
        var failure = await FailAsync(sql);

        // Assert
        Assert.False(StorageOutage.IsTransient(failure));
    }
}
