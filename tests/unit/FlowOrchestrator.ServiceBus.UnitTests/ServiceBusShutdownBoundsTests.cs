using System.Reflection;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Hosting;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace FlowOrchestrator.ServiceBus.UnitTests;

/// <summary>
/// A host that stops while a step outlasts <see cref="HostOptions.ShutdownTimeout"/>: the stop ends when the timeout does,
/// and until then the step keeps its lease.
/// </summary>
/// <remarks>
/// The processor here stops with the SDK's own code. That matters: <see cref="ServiceBusProcessor.StopProcessingAsync"/> looks
/// at its token only before it begins to wait; once it waits for the handlers that are running, cancelling the token has no
/// effect. A fake that honours the token hides that.
/// </remarks>
public sealed class ServiceBusShutdownBoundsTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task HostStop_StepOutlastsTheShutdownTimeout_StopReturns()
    {
        // Arrange
        var step = new BlockingStep();
        var processor = new SdkStoppingProcessor();
        using var host = BuildHost(processor, step, shutdownTimeout: TimeSpan.FromMilliseconds(200));
        await host.StartAsync(TestContext.Current.CancellationToken);
        await DeliverStepAsync(host, processor, step);

        // Act
        var stop = host.StopAsync(CancellationToken.None);
        var inTime = await Task.WhenAny(stop, Task.Delay(Timeout, TestContext.Current.CancellationToken)) == stop;

        // Assert
        step.Release.TrySetResult();
        await Record.ExceptionAsync(() => stop);
        Assert.True(inTime, "The host was still waiting for the step long after its shutdown timeout.");
    }

    [Fact]
    public async Task HostDispose_StepOutlastsTheShutdownTimeout_DisposeReturns()
    {
        // Arrange - stopping is skipped, so only the disposal waits for the step.
        var step = new BlockingStep();
        var processor = new SdkStoppingProcessor();
        var host = BuildHost(processor, step, shutdownTimeout: TimeSpan.FromMilliseconds(200));
        await host.StartAsync(TestContext.Current.CancellationToken);
        await DeliverStepAsync(host, processor, step);

        // Act
        var dispose = ((IAsyncDisposable)host).DisposeAsync().AsTask();
        var inTime = await Task.WhenAny(dispose, Task.Delay(Timeout, TestContext.Current.CancellationToken)) == dispose;

        // Assert
        step.Release.TrySetResult();
        await Record.ExceptionAsync(() => dispose);
        Assert.True(inTime, "Disposing the host waits for the step without a limit.");
    }

    [Fact]
    public async Task StopAsync_ShutdownTimeoutAlreadyUsedUp_StillTakesNoNewStep()
    {
        // Arrange - another hosted service used the whole timeout, so the token is cancelled before this one is asked to stop.
        var processor = new SdkStoppingProcessor();
        using var host = BuildHost(processor, new BlockingStep(), shutdownTimeout: TimeSpan.FromMinutes(5));
        await host.StartAsync(TestContext.Current.CancellationToken);
        var sut = host.Services.GetServices<IHostedService>().OfType<ServiceBusFlowProcessorHostedService>().Single();

        // Act
        await sut.StopAsync(new CancellationToken(canceled: true));

        // Assert
        Assert.True(processor.StopRequested.Task.IsCompleted, "The processor was never asked to stop and goes on starting steps.");
    }

    [Fact]
    public async Task HostStop_WhileAStepIsStillRunning_ItsLeaseIsStillRenewed()
    {
        // Arrange
        var step = new BlockingStep();
        var processor = new SdkStoppingProcessor();
        using var host = BuildHost(processor, step, shutdownTimeout: TimeSpan.FromMinutes(5));
        await host.StartAsync(TestContext.Current.CancellationToken);
        await DeliverStepAsync(host, processor, step);
        var renewal = host.Services.GetServices<IHostedService>().OfType<FlowStepLeaseHostedService>().Single();

        // Act - the host is now waiting for the step.
        var stop = host.StopAsync(CancellationToken.None);
        await processor.StopRequested.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        var renewalEnded = renewal.ExecuteTask!.IsCompleted;

        // Assert
        step.Release.TrySetResult();
        await stop;
        Assert.False(renewalEnded, "The lease renewal stopped before the step did: another replica takes the step over and runs it a second time.");
    }

    private static IHost BuildHost(SdkStoppingProcessor processor, BlockingStep step, TimeSpan shutdownTimeout)
    {
        var client = Substitute.For<ServiceBusClient>();
        client.CreateProcessor(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ServiceBusProcessorOptions>()).Returns(processor);
        client.CreateProcessor(Arg.Any<string>(), Arg.Any<ServiceBusProcessorOptions>()).Returns(_ => new SdkStoppingProcessor());
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = shutdownTimeout);
        builder.Services.AddSingleton(client);
        builder.Services.AddSingleton(step);
        builder.Services.AddLogging();
        builder.Services.AddFlowOrchestrator(options =>
        {
            options.UseInMemory();
            options.UseAzureServiceBusRuntime(sb =>
            {
                sb.ConnectionString = "Endpoint=sb://unit-test.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=a2V5";
                sb.AutoCreateTopology = false;
            });
            options.AddFlow<OneStepFlow>();
        });
        builder.Services.AddStepHandler<BlockingStepHandler>("Block");
        return builder.Build();
    }

    /// <summary>Starts a run in the store and hands its only step to the processor; returns once the handler runs.</summary>
    private static async Task DeliverStepAsync(IHost host, SdkStoppingProcessor processor, BlockingStep step)
    {
        var runId = Guid.NewGuid();
        await host.Services.GetRequiredService<IFlowRunStore>().StartRunAsync(OneStepFlow.FlowId, nameof(OneStepFlow), runId, "manual", null, null);
        var envelope = new StepEnvelope { FlowId = OneStepFlow.FlowId, RunId = runId, StepKey = "a", StepType = "Block", ScheduledTime = DateTimeOffset.UtcNow };
        processor.Deliver(ServiceBusModelFactory.ServiceBusReceivedMessage(BinaryData.FromBytes(JsonSerializer.SerializeToUtf8Bytes(envelope)), messageId: "m1"));
        await step.Running.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Runs the SDK's <see cref="ServiceBusProcessor.StopProcessingAsync"/> and <see cref="ServiceBusProcessor.CloseAsync"/>
    /// unchanged over a receive loop that never connects and ends with the handler it is running.
    /// </summary>
    private sealed class SdkStoppingProcessor : ServiceBusProcessor
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        private readonly CancellationTokenSource _running = new();
        private Task _handler = Task.CompletedTask;

        public TaskCompletionSource StopRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task StartProcessingAsync(CancellationToken cancellationToken = default)
        {
            _running.Token.Register(() => StopRequested.TrySetResult());
            typeof(ServiceBusProcessor).GetProperty("RunningTaskTokenSource", Private)!.SetValue(this, _running);
            typeof(ServiceBusProcessor).GetProperty("ActiveReceiveTask", Private)!.SetValue(this, ReceiveLoopAsync());
            return Task.CompletedTask;
        }

        public void Deliver(ServiceBusReceivedMessage message)
            => _handler = OnProcessMessageAsync(new ProcessMessageEventArgs(message, Substitute.For<ServiceBusReceiver>(), _running.Token));

        /// <summary>As in the SDK: a stop ends the loop, which then awaits the handlers it started.</summary>
        private async Task ReceiveLoopAsync()
        {
            await StopRequested.Task;
            await _handler;
        }
    }

    /// <summary>Signals between the test and the running step.</summary>
    public sealed class BlockingStep
    {
        public TaskCompletionSource Running { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>A step that ends when the test says so.</summary>
    public sealed class BlockingStepHandler(BlockingStep step) : IStepHandler
    {
        public async ValueTask<object?> ExecuteAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance instance)
        {
            step.Running.TrySetResult();
            await step.Release.Task;
            return null;
        }
    }

    /// <summary>A flow with one blocking step.</summary>
    public sealed class OneStepFlow : IFlowDefinition
    {
        public static readonly Guid FlowId = Guid.Parse("5f0e0000-0000-4000-8002-000000000006");

        public Guid Id => FlowId;

        public string Version => "1.0";

        public FlowManifest Manifest { get; set; } = new()
        {
            Triggers = { ["manual"] = new TriggerMetadata { Type = TriggerType.Manual } },
            Steps = new StepCollection { ["a"] = new StepMetadata { Type = "Block" } },
        };
    }
}
