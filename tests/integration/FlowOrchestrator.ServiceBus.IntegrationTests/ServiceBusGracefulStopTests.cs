using System.Text.Json;
using Azure.Messaging.ServiceBus;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using FlowOrchestrator.ServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace FlowOrchestrator.ServiceBus.IntegrationTests;

/// <summary>
/// Stops a host while a step runs, against a live emulator: the step finishes, and its message is gone from the subscription.
/// </summary>
/// <remarks>
/// The SDK cancels the token of the message being processed as soon as the processor is asked to stop. Up to 2.0.2 the
/// step's message was completed with that token, so it stayed on the subscription and was delivered again after the restart.
/// </remarks>
[Collection(ServiceBusEmulatorCollection.Name)]
[Trait("Category", "ServiceBusEmulator")]
public sealed class ServiceBusGracefulStopTests(ServiceBusEmulatorFixture fixture)
{
    [Fact]
    public async Task StepThatFinishesWhileTheHostStops_LeavesNoMessageBehind()
    {
        // Arrange
        var gate = new Gate();
        using var host = Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddFlowOrchestrator(options =>
                {
                    options.UseInMemory();
                    options.UseAzureServiceBusRuntime(sb =>
                    {
                        sb.ConnectionString = fixture.ConnectionString;
                        sb.AutoCreateTopology = false;
                    });
                    options.AddFlow<TestFlow>();
                });
                services.AddSingleton(gate);
                services.AddStepHandler<GatedHandler>("TestStep");
            })
            .Build();
        await host.StartAsync(TestContext.Current.CancellationToken);
        var runId = Guid.NewGuid();
        gate.RunId = runId;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IFlowOrchestrator>().TriggerAsync(new TriggerContext
            {
                RunId = runId,
                Flow = new TestFlow(),
                Trigger = new Trigger("manual", "Manual", null)
            }, TestContext.Current.CancellationToken);
        }

        await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        var store = host.Services.GetRequiredService<IFlowRunStore>();

        // Act - the step goes on for a while after the stop was requested, so the processor is already waiting for it.
        var stop = host.StopAsync(TimeSpan.FromSeconds(60));
        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.False(stop.IsCompleted);
        gate.Release.TrySetResult();
        await stop;

        // Assert
        Assert.Equal("Succeeded", (await store.GetRunDetailAsync(runId))?.Status);
        Assert.DoesNotContain(runId, await RunIdsOnTheSubscriptionAsync());
    }

    /// <summary>The runs that still have a message on the test flow's subscription, locked ones included.</summary>
    private async Task<List<Guid>> RunIdsOnTheSubscriptionAsync()
    {
        await using var client = new ServiceBusClient(fixture.ConnectionString);
        await using var receiver = client.CreateReceiver("flow-steps", $"flow-{ServiceBusEmulatorFixture.TestFlowId}");
        var messages = await receiver.PeekMessagesAsync(100, cancellationToken: TestContext.Current.CancellationToken);
        return [.. messages.Select(m => JsonSerializer.Deserialize<StepEnvelope>(m.Body.ToArray())!.RunId)];
    }

    private sealed class Gate
    {
        public Guid RunId { get; set; }

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Holds the step of the test's own run; a message another test left behind passes straight through.</summary>
    private sealed class GatedHandler(Gate gate) : IStepHandler
    {
        public async ValueTask<object?> ExecuteAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step)
        {
            if (context.RunId == gate.RunId)
            {
                gate.Started.TrySetResult();
                await gate.Release.Task;
            }

            return null;
        }
    }
}
