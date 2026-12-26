using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace FlowOrchestrator.ServiceBus.UnitTests;

/// <summary>
/// How many steps of one flow a host runs at the same time on Service Bus. A step mostly waits for the broker and the
/// store, so a low number leaves the host idle while messages wait.
/// </summary>
public class ServiceBusFlowProcessorConcurrencyTests
{
    [Fact]
    public async Task StartAsync_ByDefault_HandlesThirtyTwoStepsOfAFlowAtOnce()
    {
        // Arrange
        var options = new ServiceBusRuntimeOptions { AutoCreateTopology = false };

        // Act
        var processor = await StartOneFlowAsync(options);

        // Assert
        Assert.Equal(32, processor.MaxConcurrentCalls);
    }

    [Fact]
    public async Task StartAsync_WithAConfiguredNumber_UsesIt()
    {
        // Arrange - what a host sets that wants the behaviour of 2.3 back.
        var options = new ServiceBusRuntimeOptions { AutoCreateTopology = false, MaxConcurrentCallsPerSubscription = 8 };

        // Act
        var processor = await StartOneFlowAsync(options);

        // Assert
        Assert.Equal(8, processor.MaxConcurrentCalls);
    }

    [Fact]
    public async Task StartAsync_DoesNotPrefetch_SoThatAnotherHostCanTakeWhatThisOneCannotStart()
    {
        // Arrange - a prefetched message is locked by a host that has no free slot for it.
        var options = new ServiceBusRuntimeOptions { AutoCreateTopology = false };

        // Act
        var processor = await StartOneFlowAsync(options);

        // Assert
        Assert.Equal(0, processor.PrefetchCount);
    }

    /// <summary>Starts the hosted service with one enabled flow and returns the options its processor was created with.</summary>
    private static async Task<ServiceBusProcessorOptions> StartOneFlowAsync(ServiceBusRuntimeOptions options)
    {
        var id = Guid.Parse("44444444-4444-4444-4444-444444444444");
        var flow = Substitute.For<IFlowDefinition>();
        flow.Id.Returns(id);
        var store = Substitute.For<IFlowStore>();
        store.GetAllAsync().Returns([new FlowDefinitionRecord { Id = id, IsEnabled = true }]);
        ServiceBusProcessorOptions? created = null;
        var client = Substitute.For<ServiceBusClient>();
        client.CreateProcessor(Arg.Any<string>(), Arg.Any<string>(), Arg.Do<ServiceBusProcessorOptions>(o => created = o))
            .Returns(_ => Substitute.For<ServiceBusProcessor>());
        var topology = new ServiceBusTopologyManager(
            Substitute.For<ServiceBusAdministrationClient>(), options, NullLogger<ServiceBusTopologyManager>.Instance);

        var sut = new ServiceBusFlowProcessorHostedService(
            client, options, topology, new FlowRegistry([flow]), store,
            Substitute.For<IServiceScopeFactory>(), NullLogger<ServiceBusFlowProcessorHostedService>.Instance);
        await sut.StartAsync(CancellationToken.None);

        return created ?? throw new InvalidOperationException("No processor was created for the flow.");
    }
}
