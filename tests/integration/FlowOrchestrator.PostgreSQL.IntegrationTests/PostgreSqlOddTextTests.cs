using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using NSubstitute;

namespace FlowOrchestrator.PostgreSQL.Tests;

/// <summary>
/// Texts that PostgreSQL does not take: a NUL, which messages of native libraries can end with, and half an emoji, which is left when somebody cuts a message.
/// The failure of a step with such an error was not recorded, and the run stayed open.
/// </summary>
public sealed class PostgreSqlOddTextTests(PostgreSqlFixture fixture) : IClassFixture<PostgreSqlFixture>
{
    private readonly PostgreSqlFlowRunStore _runs = new(fixture.ConnectionString);

    // Built here and not in the attribute: xunit replaces half a surrogate pair in the data of a theory.
    private static string Odd(string kind) => kind == "NUL" ? "native error\0" : "native error \ud83d";

    [Theory]
    [InlineData("NUL")]
    [InlineData("half an emoji")]
    public async Task Error_reason_and_event_are_stored_whatever_their_text_is(string kind)
    {
        // Arrange
        var text = Odd(kind);
        var runId = Guid.NewGuid();
        var context = Substitute.For<IExecutionContext>();
        context.RunId.Returns(runId);
        var outputs = new PostgreSqlOutputsRepository(fixture.ConnectionString);
        await _runs.StartRunAsync(Guid.NewGuid(), "Odd", runId, "manual", null, null);
        await _runs.RecordStepStartAsync(runId, "a", "Work", null, null);
        await _runs.ConfigureRunAsync(runId, Guid.NewGuid(), "manual", null, null);

        // Act
        await _runs.RecordStepCompleteAsync(runId, "a", "Failed", null, text);
        var isCancelled = await _runs.RequestCancelAsync(runId, text);
        await outputs.RecordEventAsync(context, Substitute.For<IFlowDefinition>(), Substitute.For<IStepInstance>(), new FlowEvent { Type = "step.failed", Message = text, StepKey = "a" });

        // Assert
        var step = Assert.Single((await _runs.GetRunDetailAsync(runId))!.Steps!);
        Assert.Equal("Failed", step.Status);
        Assert.StartsWith("native error", step.ErrorMessage, StringComparison.Ordinal);
        Assert.EndsWith("\uFFFD", step.ErrorMessage, StringComparison.Ordinal);
        Assert.True(isCancelled);
        Assert.EndsWith("\uFFFD", (await _runs.GetRunControlAsync(runId))!.CancelReason, StringComparison.Ordinal);
        Assert.EndsWith("\uFFFD", Assert.Single(await outputs.GetRunEventsAsync(runId)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Search_for_a_text_with_a_NUL_finds_the_error_that_was_stored_without_one()
    {
        // Arrange - "?search=%00" from the address bar was a 500.
        var (runId, flowId) = (Guid.NewGuid(), Guid.NewGuid());
        await _runs.StartRunAsync(flowId, "Nul", runId, "manual", null, null);
        await _runs.RecordStepStartAsync(runId, "a", "Work", null, null);
        await _runs.RecordStepCompleteAsync(runId, "a", "Failed", null, "native\0text");
        var rejections = new PostgreSqlWebhookRejectionStore(fixture.ConnectionString);

        // Act
        var deep = await _runs.SearchRunsAsync(new RunSearchQuery { FlowId = flowId, Text = "native\0text", IncludeStepPayloads = true });
        var byStatus = await _runs.SearchRunsAsync(new RunSearchQuery { FlowId = flowId, Status = "\0" });
        var page = await _runs.GetRunsPageAsync(flowId, "\0", 0, 10, "\0");
        var webhooks = await rejections.QueryAsync(new WebhookRejectionQuery { FlowId = flowId, Search = "\0", Reason = "\0" });
        var recent = await rejections.QueryRecentAsync(flowId, "\0", true, 0, 10);

        // Assert
        Assert.Equal([runId], deep.Runs.Select(r => r.Id));
        Assert.Empty(byStatus.Runs);
        Assert.Empty(page.Runs);
        Assert.Empty(webhooks.Items);
        Assert.Empty(recent);
    }
}
