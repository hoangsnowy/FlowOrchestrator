using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.ServiceBus;
using NSubstitute;

namespace FlowOrchestrator.ServiceBus.UnitTests;

/// <summary>
/// Verifies the shim between Service Bus messages and the runtime-neutral engine. The shim's
/// only responsibilities are: rehydrate the flow from the repository (or throw), inject the
/// SB MessageId into the execution context as JobId, and forward to the engine.
/// </summary>
public class ServiceBusFlowOrchestratorTests
{
    [Fact]
    public async Task RunStepAsync_FlowNotFound_Throws()
    {
        // Arrange
        var engine = Substitute.For<IFlowOrchestrator>();
        var repo = new FlowRegistry(Array.Empty<IFlowDefinition>());
        var sut = new ServiceBusFlowOrchestrator(engine, repo);
        var envelope = new StepEnvelope { FlowId = Guid.NewGuid(), StepKey = "s" };

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await sut.RunStepAsync(envelope, message: null!, ct: default));
    }

    [Theory]
    [InlineData("Idempotency-Key")]
    [InlineData("X-Delivery")]
    public async Task TriggerByScheduleAsync_StartsTheRunUnderTheTicksIdempotencyKey(string headerName)
    {
        // Arrange
        var engine = Substitute.For<IFlowOrchestrator>();
        ITriggerContext? started = null;
        await engine.TriggerAsync(Arg.Do<ITriggerContext>(c => started = c), Arg.Any<CancellationToken>());
        var flow = CronFlow();
        var sut = new ServiceBusFlowOrchestrator(engine, new FlowRegistry([flow]), new FlowRunControlOptions { IdempotencyHeaderName = headerName });
        var tickId = new string('k', 150) + "2026-11-24T12:16:00.0000000Z";

        // Act
        await sut.TriggerByScheduleAsync(flow.Id, "schedule", tickId, ct: default);

        // Assert - the stores keep 128 characters of the job id.
        Assert.NotNull(started);
        Assert.Equal(tickId, started.Trigger.Headers![headerName]);
        Assert.Equal("Cron", started.Trigger.Type);
        Assert.Equal(128, started.JobId!.Length);
        Assert.EndsWith("12:16:00.0000000Z", started.JobId);
        await engine.DidNotReceiveWithAnyArgs().TriggerByScheduleAsync(default, default!, default, default);
    }

    [Theory]
    [InlineData("", "schedule")]
    [InlineData("Idempotency-Key", "removed")]
    public async Task TriggerByScheduleAsync_NoKeyToUse_OrTriggerGone_LeavesItToTheEngine(string headerName, string triggerKey)
    {
        // Arrange
        var engine = Substitute.For<IFlowOrchestrator>();
        var flow = CronFlow();
        var sut = new ServiceBusFlowOrchestrator(engine, new FlowRegistry([flow]), new FlowRunControlOptions { IdempotencyHeaderName = headerName });

        // Act
        await sut.TriggerByScheduleAsync(flow.Id, triggerKey, "tick-1", ct: default);

        // Assert
        await engine.Received(1).TriggerByScheduleAsync(flow.Id, triggerKey, "tick-1", Arg.Any<CancellationToken>());
        await engine.DidNotReceiveWithAnyArgs().TriggerAsync(default!, default);
    }

    private static IFlowDefinition CronFlow()
    {
        var flow = Substitute.For<IFlowDefinition>();
        flow.Id.Returns(Guid.NewGuid());
        flow.Manifest.Returns(new FlowManifest { Triggers = { ["schedule"] = new TriggerMetadata { Type = TriggerType.Cron } } });
        return flow;
    }

    [Fact]
    public async Task TriggerByScheduleAsync_ForwardsArgsToEngine()
    {
        // Arrange
        var engine = Substitute.For<IFlowOrchestrator>();
        var repo = FlowRegistry.Empty;
        var sut = new ServiceBusFlowOrchestrator(engine, repo);
        var flowId = Guid.NewGuid();

        // Act
        await sut.TriggerByScheduleAsync(flowId, "schedule", "msg-123", ct: default);

        // Assert
        await engine.Received(1).TriggerByScheduleAsync(flowId, "schedule", "msg-123", Arg.Any<CancellationToken>());
    }
}
