using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.ServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace FlowOrchestrator.ServiceBus.UnitTests;

/// <summary>
/// Verifies that <see cref="ServiceBusFlowProcessorHostedService"/> consults
/// <see cref="IFlowStore"/> at startup and creates processors only for enabled flows, but a subscription for every flow.
/// </summary>
/// <remarks>
/// A topic drops a message that no subscription takes. Without one, the steps of a flow that was enabled after the host had
/// started were lost.
/// </remarks>
public class ServiceBusFlowProcessorSkipDisabledTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartAsync_DisabledFlow_GetsASubscriptionButNoProcessor(bool autoCreateTopology)
    {
        // Arrange
        var (flowEnabled, flowDisabled, repo, store) = TwoFlowsOneDisabled();
        var topology = new TopologyManagerSpy();
        var client = Substitute.For<ServiceBusClient>();
        client.CreateProcessor(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ServiceBusProcessorOptions>()).Returns(_ => Substitute.For<ServiceBusProcessor>());

        await using var sut = new ServiceBusFlowProcessorHostedService(
            client: client,
            options: new ServiceBusRuntimeOptions
            {
                ConnectionString = FakeConnString,
                AutoCreateTopology = autoCreateTopology,
            },
            topology: topology,
            flows: repo,
            flowStore: store,
            scopeFactory: Substitute.For<IServiceScopeFactory>(),
            logger: NullLogger<ServiceBusFlowProcessorHostedService>.Instance);

        // Act
        await sut.StartAsync(CancellationToken.None);

        // Assert
        Assert.Equal(autoCreateTopology ? [flowEnabled.Id, flowDisabled.Id] : [], topology.EnsuredSubscriptions);
        client.Received(1).CreateProcessor(Arg.Any<string>(), topology.SubscriptionName(flowEnabled.Id), Arg.Any<ServiceBusProcessorOptions>());
        client.DidNotReceive().CreateProcessor(Arg.Any<string>(), topology.SubscriptionName(flowDisabled.Id), Arg.Any<ServiceBusProcessorOptions>());
    }

    private const string FakeConnString =
        "Endpoint=sb://example.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=AAAA";

    private static (IFlowDefinition enabled, IFlowDefinition disabled, FlowRegistry repo, IFlowStore store) TwoFlowsOneDisabled()
    {
        var enabled = Substitute.For<IFlowDefinition>();
        enabled.Id.Returns(Guid.Parse("11111111-1111-1111-1111-111111111111"));
        var disabled = Substitute.For<IFlowDefinition>();
        disabled.Id.Returns(Guid.Parse("22222222-2222-2222-2222-222222222222"));

        // Hand-rolled stubs avoid NSubstitute's ValueTask/Task interleaving quirk.
        var repo = new FlowRegistry([enabled, disabled]);
        var store = new StubFlowStore(
            new FlowDefinitionRecord { Id = enabled.Id, IsEnabled = true },
            new FlowDefinitionRecord { Id = disabled.Id, IsEnabled = false });

        return (enabled, disabled, repo, store);
    }

    private sealed class StubFlowStore : IFlowStore
    {
        private readonly IReadOnlyList<FlowDefinitionRecord> _records;
        public StubFlowStore(params FlowDefinitionRecord[] records) => _records = records;
        public Task<IReadOnlyList<FlowDefinitionRecord>> GetAllAsync() => Task.FromResult(_records);
        public Task<FlowDefinitionRecord?> GetByIdAsync(Guid id) =>
            Task.FromResult(_records.FirstOrDefault(r => r.Id == id));
        public Task<FlowDefinitionRecord> SaveAsync(FlowDefinitionRecord record) => Task.FromResult(record);
        public Task DeleteAsync(Guid id) => Task.CompletedTask;
        public Task<FlowDefinitionRecord> SetEnabledAsync(Guid id, bool enabled) =>
            Task.FromResult(_records.First(r => r.Id == id));
    }

    /// <summary>
    /// Captures which subscription IDs the hosted service requested. Inheriting from
    /// <see cref="ServiceBusTopologyManager"/> gives us a real reference type while
    /// overriding the methods that touch the admin client.
    /// </summary>
    private sealed class TopologyManagerSpy : ServiceBusTopologyManager
    {
        public List<Guid> EnsuredSubscriptions { get; } = new();

        public TopologyManagerSpy()
            : base(new ServiceBusAdministrationClient(FakeConnString),
                   new ServiceBusRuntimeOptions { ConnectionString = FakeConnString },
                   NullLogger<ServiceBusTopologyManager>.Instance)
        { }

        public override Task EnsureTopicAsync(CancellationToken ct = default) => Task.CompletedTask;
        public override Task EnsureCronQueueAsync(CancellationToken ct = default) => Task.CompletedTask;

        public override Task EnsureSubscriptionAsync(Guid flowId, CancellationToken ct = default)
        {
            EnsuredSubscriptions.Add(flowId);
            return Task.CompletedTask;
        }
    }
}
