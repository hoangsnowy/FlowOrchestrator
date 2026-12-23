using System.Net;
using System.Text;
using Azure.Core.Pipeline;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace FlowOrchestrator.ServiceBus.UnitTests;

/// <summary>
/// <see cref="ServiceBusRuntimeOptions.AutoCreateTopology"/> (the default) against a namespace that already has the topic,
/// the queue and the subscriptions, which is every start but the first. Drives the SDK's real administration client over a
/// fake HTTP transport that answers 409, as Azure does.
/// </summary>
public sealed class ServiceBusTopologyConflictTests
{
    private const string ConnectionString = "Endpoint=sb://unit-test.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=a2V5";

    [Fact]
    public async Task EnsureTopicAsync_TopicAlreadyExists_IsANoOp()
    {
        // Arrange
        var sut = CreateManager();

        // Act
        var failure = await Record.ExceptionAsync(() => sut.EnsureTopicAsync(TestContext.Current.CancellationToken));

        // Assert
        Assert.Null(failure);
    }

    [Fact]
    public async Task EnsureCronQueueAsync_QueueAlreadyExists_IsANoOp()
    {
        // Arrange
        var sut = CreateManager();

        // Act
        var failure = await Record.ExceptionAsync(() => sut.EnsureCronQueueAsync(TestContext.Current.CancellationToken));

        // Assert
        Assert.Null(failure);
    }

    [Fact]
    public async Task EnsureSubscriptionAsync_SubscriptionAlreadyExists_IsANoOp()
    {
        // Arrange
        var sut = CreateManager();

        // Act
        var failure = await Record.ExceptionAsync(() => sut.EnsureSubscriptionAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));

        // Assert
        Assert.Null(failure);
    }

    [Fact]
    public async Task HostStartsASecondTime_WithDefaultOptions_StartsItsProcessors()
    {
        // Arrange - the first start created the topology.
        var client = Substitute.For<ServiceBusClient>();
        var processor = Substitute.For<ServiceBusProcessor>();
        client.CreateProcessor(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ServiceBusProcessorOptions>()).Returns(processor);
        var flow = Substitute.For<IFlowDefinition>();
        flow.Id.Returns(Guid.NewGuid());
        var store = Substitute.For<IFlowStore>();
        store.GetAllAsync().Returns([]);
        var sut = new ServiceBusFlowProcessorHostedService(
            client,
            new ServiceBusRuntimeOptions(),
            CreateManager(),
            new FlowRegistry([flow]),
            store,
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ServiceBusFlowProcessorHostedService>.Instance);

        // Act
        var failure = await Record.ExceptionAsync(() => sut.StartAsync(TestContext.Current.CancellationToken));

        // Assert
        Assert.Null(failure);
        await processor.Received(1).StartProcessingAsync(Arg.Any<CancellationToken>());
    }

    private static ServiceBusTopologyManager CreateManager()
    {
        var admin = new ServiceBusAdministrationClient(
            ConnectionString,
            new ServiceBusAdministrationClientOptions { Transport = new HttpClientTransport(new EntityExistsHandler()) });
        return new ServiceBusTopologyManager(admin, new ServiceBusRuntimeOptions(), NullLogger<ServiceBusTopologyManager>.Instance);
    }

    /// <summary>Answers every create with the response Azure gives for an entity that exists. Nothing leaves the process.</summary>
    private sealed class EntityExistsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(Conflict());

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) => Conflict();

        private static HttpResponseMessage Conflict() => new(HttpStatusCode.Conflict)
        {
            Content = new StringContent(
                "<Error><Code>409</Code><Detail>SubCode=40900. Conflict. The entity already exists.</Detail></Error>", Encoding.UTF8, "application/xml"),
        };
    }
}
