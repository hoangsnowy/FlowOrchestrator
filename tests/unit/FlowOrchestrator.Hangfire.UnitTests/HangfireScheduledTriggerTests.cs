using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using Hangfire;
using Hangfire.Common;
using Hangfire.Server;
using Hangfire.Storage;
using NSubstitute;

namespace FlowOrchestrator.Hangfire.Tests;

/// <summary>
/// A cron job that Hangfire performs more than once, because starting its run failed half way or its worker died, starts one
/// run: every attempt carries the same idempotency key.
/// </summary>
public sealed class HangfireScheduledTriggerTests
{
    private readonly IFlowOrchestrator _engine = Substitute.For<IFlowOrchestrator>();
    private readonly List<ITriggerContext> _started = [];
    private readonly IFlowDefinition _flow = Substitute.For<IFlowDefinition>();
    private readonly FlowRegistry _flows;

    /// <summary>A flow with one cron trigger, and an engine that records what it is asked to start.</summary>
    public HangfireScheduledTriggerTests()
    {
        _flow.Id.Returns(Guid.NewGuid());
        _flow.Manifest.Returns(new FlowManifest
        {
            Triggers = { ["nightly"] = new TriggerMetadata { Type = TriggerType.Cron }, ["manual"] = new TriggerMetadata { Type = TriggerType.Manual } },
        });
        _flows = new FlowRegistry([_flow]);
        _engine.TriggerAsync(Arg.Any<ITriggerContext>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            _started.Add(call.Arg<ITriggerContext>());
            return new ValueTask<object?>((object?)null);
        });
    }

    [Fact]
    public async Task SameJobPerformedTwice_CarriesTheSameKey_AnotherJobItsOwn()
    {
        // Arrange - job ids start again at 1 when the storage is recreated, so the creation time is part of the key.
        var sut = new HangfireFlowOrchestrator(_engine, _flows);
        var created = new DateTime(2026, 12, 24, 1, 0, 0, DateTimeKind.Utc);

        // Act
        await sut.TriggerByScheduleAsync(_flow.Id, "nightly", Context("7", created));
        await sut.TriggerByScheduleAsync(_flow.Id, "nightly", Context("7", created));
        await sut.TriggerByScheduleAsync(_flow.Id, "nightly", Context("7", created.AddDays(30)));
        await sut.TriggerByScheduleAsync(_flow.Id, "nightly", Context("8", created));

        // Assert
        var keys = _started.ConvertAll(c => c.Trigger.Headers!["Idempotency-Key"]);
        Assert.Equal(keys[0], keys[1]);
        Assert.Equal(3, keys.Distinct().Count());
        Assert.All(_started, c => Assert.Equal("Cron", c.Trigger.Type));
        Assert.Equal(["7", "7", "7", "8"], _started.Select(c => c.JobId));
        // No id of its own: the engine makes a new one for each, and closes a run that fails before its first step only when it has.
        Assert.All(_started, c => Assert.Equal(Guid.Empty, c.RunId));
    }

    [Theory]
    [InlineData("nightly", "")]
    [InlineData("manual", "Idempotency-Key")]
    [InlineData("removed", "Idempotency-Key")]
    public async Task NoKeyToUse_OrNoCronTrigger_IsLeftToTheEngine(string triggerKey, string headerName)
    {
        // Arrange
        var sut = new HangfireFlowOrchestrator(_engine, _flows, runControl: new FlowRunControlOptions { IdempotencyHeaderName = headerName });

        // Act
        await sut.TriggerByScheduleAsync(_flow.Id, triggerKey, Context("7", DateTime.UtcNow));

        // Assert
        Assert.Empty(_started);
        await _engine.Received(1).TriggerByScheduleAsync(_flow.Id, triggerKey, "7", Arg.Any<CancellationToken>());
    }

    private static PerformContext Context(string jobId, DateTime createdAt) => new(
        null,
        Substitute.For<IStorageConnection>(),
        new BackgroundJob(jobId, Job.FromExpression(() => Console.WriteLine()), createdAt),
        Substitute.For<IJobCancellationToken>());
}
