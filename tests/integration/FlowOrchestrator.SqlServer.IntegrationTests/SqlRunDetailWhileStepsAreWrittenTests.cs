namespace FlowOrchestrator.SqlServer.Tests;

/// <summary>The dashboard reads the detail of a run every few seconds while its steps are written.</summary>
public sealed class SqlRunDetailWhileStepsAreWrittenTests(SqlServerFixture fixture) : IClassFixture<SqlServerFixture>
{
    [Fact]
    public async Task RunDetail_ReadWhileItsStepsAreWritten_IsNeverADeadlockVictim()
    {
        // Arrange - SQL Server may choose the reader as the victim, and the page got a 503.
        var store = new SqlFlowRunStore(fixture.ConnectionString);
        var runId = Guid.NewGuid();
        await store.StartRunAsync(Guid.NewGuid(), "Flow", runId, "manual", null, null);
        var output = $"{{\"text\":\"{new string('x', 20_000)}\"}}";

        // Act - an exception of any task ends the test.
        var writers = Enumerable.Range(0, 8).Select(w => Task.Run(async () =>
        {
            for (var i = 0; i < 40; i++)
            {
                var step = $"step-{w}-{i % 10}";
                await store.RecordStepStartAsync(runId, step, "Work", output, "job");
                await store.RecordStepCompleteAsync(runId, step, "Succeeded", output, null);
            }
        })).ToArray();
        var allWritten = Task.WhenAll(writers);
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            var reads = 0;
            do
            {
                await store.GetRunDetailAsync(runId);
                reads++;
            }
            while (!allWritten.IsCompleted);
            return reads;
        })).ToArray();
        await allWritten;
        var counts = await Task.WhenAll(readers);

        // Assert
        Assert.All(counts, reads => Assert.True(reads > 0));
        Assert.Equal(80, (await store.GetRunDetailAsync(runId))!.Steps!.Count);
    }
}
