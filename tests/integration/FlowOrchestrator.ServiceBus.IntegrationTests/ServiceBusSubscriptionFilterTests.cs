using Azure.Messaging.ServiceBus;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.ServiceBus;
using NSubstitute;

namespace FlowOrchestrator.ServiceBus.IntegrationTests;

/// <summary>
/// Broker-level proof for #192 that a step message only reaches its own flow's subscription, for both
/// filter kinds the topology can carry: the SQL filter the adapter creates and the correlation filter
/// the Aspire AppHost declares.
/// </summary>
/// <remarks>
/// A subscription without a matching rule receives every flow's steps, which multiplies the broker
/// operations per step by the number of flows. The engine's claim guard hides that from every
/// functional test, so only a check at the broker can catch it.
/// </remarks>
[Collection(ServiceBusEmulatorCollection.Name)]
[Trait("Category", "ServiceBusEmulator")]
public sealed class ServiceBusSubscriptionFilterTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private readonly ServiceBusEmulatorFixture _fixture;

    /// <summary>Binds the shared emulator.</summary>
    public ServiceBusSubscriptionFilterTests(ServiceBusEmulatorFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Step_message_reaches_only_its_own_flows_subscription()
    {
        // Arrange
        await using var client = new ServiceBusClient(_fixture.ConnectionString);
        await using var sender = client.CreateSender("flow-steps");
        var sqlFiltered = BuildStep(ServiceBusEmulatorFixture.TestFlowId);
        var correlationFiltered = BuildStep(ServiceBusEmulatorFixture.CronTestFlowId);
        // Each subscription's own message is sent on both sides of the foreign one, so once the last
        // own message has arrived a leaked foreign message would already have been received.
        var sqlFilteredLast = BuildStep(ServiceBusEmulatorFixture.TestFlowId);
        var correlationFilteredLast = BuildStep(ServiceBusEmulatorFixture.CronTestFlowId);

        // Act
        await sender.SendMessageAsync(sqlFiltered);
        await sender.SendMessageAsync(correlationFiltered);
        await sender.SendMessageAsync(sqlFilteredLast);
        await sender.SendMessageAsync(correlationFilteredLast);
        var onSql = await ReceiveThroughAsync(client, ServiceBusEmulatorFixture.TestFlowId, sqlFilteredLast.MessageId);
        var onCorrelation = await ReceiveThroughAsync(client, ServiceBusEmulatorFixture.CronTestFlowId, correlationFilteredLast.MessageId);

        // Assert
        Assert.Contains(sqlFiltered.MessageId, onSql);
        Assert.DoesNotContain(correlationFiltered.MessageId, onSql);
        Assert.Contains(correlationFiltered.MessageId, onCorrelation);
        Assert.DoesNotContain(sqlFiltered.MessageId, onCorrelation);
        Assert.DoesNotContain(sqlFilteredLast.MessageId, onCorrelation);
    }

    /// <summary>Builds the message the dispatcher would publish for one step of <paramref name="flowId"/>.</summary>
    private static ServiceBusMessage BuildStep(Guid flowId)
    {
        var ctx = new Core.Execution.ExecutionContext { RunId = Guid.NewGuid() };
        var flow = Substitute.For<IFlowDefinition>();
        flow.Id.Returns(flowId);
        return ServiceBusStepDispatcher.BuildMessage(ctx, flow, new StepInstance("step", "Test") { RunId = ctx.RunId }, null);
    }

    /// <summary>Receives and completes messages of a flow's subscription until <paramref name="lastId"/> arrives.</summary>
    private static async Task<List<string>> ReceiveThroughAsync(ServiceBusClient client, Guid flowId, string lastId)
    {
        await using var receiver = client.CreateReceiver("flow-steps", $"flow-{flowId}");
        using var cts = new CancellationTokenSource(Budget);
        var ids = new List<string>();
        while (!ids.Contains(lastId))
        {
            // Cancellation fails the test with the budget exhausted; messages other tests left behind are drained.
            var message = await receiver.ReceiveMessageAsync(Budget, cts.Token);
            Assert.NotNull(message);
            await receiver.CompleteMessageAsync(message, cts.Token);
            ids.Add(message.MessageId);
        }

        return ids;
    }
}
