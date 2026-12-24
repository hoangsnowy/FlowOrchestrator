using System.Text.Json;
using Azure.Messaging.ServiceBus;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.ServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace FlowOrchestrator.ServiceBus.UnitTests;

/// <summary>
/// A host that stops while Service Bus steps run: every flow stops taking new steps at once, and a step that finishes
/// during the stop is completed on the queue.
/// </summary>
/// <remarks>
/// Up to 2.0.2 the processors stopped one after another, each waiting for its own steps, while the others went on taking new
/// ones. With 12 flows and steps of up to 6 s, a stop took 13 s and started 136 more steps. The message of a step that
/// finished during the stop stayed on the subscription, because it was completed with the processor's own token, which the
/// stop had just cancelled.
/// </remarks>
public sealed class ServiceBusGracefulStopTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly ServiceBusClient _client = Substitute.For<ServiceBusClient>();
    private readonly Dictionary<string, FakeProcessor> _processors = new(StringComparer.Ordinal);
    private readonly RecordingRunner _runner = new();
    private readonly RecordingLogger _logger = new();

    /// <summary>Hands out one fake processor per subscription.</summary>
    public ServiceBusGracefulStopTests()
        => _client.CreateProcessor(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ServiceBusProcessorOptions>())
            .Returns(call => _processors[call.ArgAt<string>(1)] = new FakeProcessor());

    [Fact]
    public async Task StopAsync_AsksEveryFlowToStop_BeforeWaitingForAnyOfThem()
    {
        // Arrange - no processor finishes stopping until all three were asked to.
        var sut = await StartAsync(flows: 3);
        using var asked = new CountdownEvent(3);
        var allAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var processor in _processors.Values)
        {
            processor.OnStop = _ =>
            {
                if (asked.Signal())
                {
                    allAsked.TrySetResult();
                }

                return allAsked.Task;
            };
        }

        // Act
        await sut.StopAsync(CancellationToken.None).WaitAsync(Timeout, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(0, asked.CurrentCount);
    }

    [Fact]
    public async Task StopAsync_OneFlowFails_TheOthersStillStop_AndTheFailureIsLogged()
    {
        // Arrange
        var sut = await StartAsync(flows: 3);
        var stopped = 0;
        var processors = _processors.Values.ToList();
        processors[0].OnStop = _ => throw new ServiceBusException("broker gone", ServiceBusFailureReason.ServiceCommunicationProblem);
        processors[1].OnStop = processors[2].OnStop = _ =>
        {
            Interlocked.Increment(ref stopped);
            return Task.CompletedTask;
        };

        // Act
        await sut.StopAsync(CancellationToken.None).WaitAsync(Timeout, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, stopped);
        Assert.Single(_logger.Entries, e => e.Level == LogLevel.Warning && e.Exception is ServiceBusException);
    }

    [Fact]
    public async Task StopAsync_HostRunsOutOfTime_ReturnsAndWarnsAboutTheFlowThatIsStillBusy()
    {
        // Arrange - one flow has a step that outlasts the host's shutdown timeout.
        var sut = await StartAsync(flows: 2);
        using var shutdown = new CancellationTokenSource();
        var busy = _processors.Values.First();
        busy.OnStop = _ => new TaskCompletionSource().Task;  // the SDK's wait for a running step ignores the token

        // Act
        var stop = sut.StopAsync(shutdown.Token);
        await shutdown.CancelAsync();
        await stop.WaitAsync(Timeout, TestContext.Current.CancellationToken);

        // Assert
        var warning = Assert.Single(_logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains(FlowId(0).ToString(), warning.Message);
    }

    [Fact]
    public async Task StepThatFinishesDuringTheStop_IsCompletedOnTheQueue_WithALiveToken()
    {
        // Arrange - the processor's token is cancelled as soon as the stop begins.
        await StartAsync(flows: 1);
        var receiver = Substitute.For<ServiceBusReceiver>();
        using var processorToken = new CancellationTokenSource();
        _runner.OnRunStep = async token =>
        {
            await processorToken.CancelAsync();
            Assert.False(token.IsCancellationRequested);
        };

        // Act
        await _processors.Values.Single().DeliverAsync(StepMessage(FlowId(0)), receiver, processorToken.Token);

        // Assert
        await receiver.Received(1).CompleteMessageAsync(Arg.Any<ServiceBusReceivedMessage>(), Arg.Is<CancellationToken>(t => !t.IsCancellationRequested));
        await receiver.DidNotReceive().AbandonMessageAsync(Arg.Any<ServiceBusReceivedMessage>(), Arg.Any<IDictionary<string, object>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task StepThatFailsDuringTheStop_IsHandedBack_WithALiveToken()
    {
        // Arrange
        await StartAsync(flows: 1);
        var receiver = Substitute.For<ServiceBusReceiver>();
        using var processorToken = new CancellationTokenSource();
        _runner.OnRunStep = async _ =>
        {
            await processorToken.CancelAsync();
            throw new InvalidOperationException("storage gone");
        };

        // Act
        await _processors.Values.Single().DeliverAsync(StepMessage(FlowId(0)), receiver, processorToken.Token);

        // Assert
        await receiver.Received(1).AbandonMessageAsync(
            Arg.Any<ServiceBusReceivedMessage>(), Arg.Any<IDictionary<string, object>>(), Arg.Is<CancellationToken>(t => !t.IsCancellationRequested));
    }

    [Fact]
    public async Task DisposeAsync_DisposesEveryProcessor_WithoutWaitingForOneAfterAnother()
    {
        // Arrange
        var sut = await StartAsync(flows: 3);
        using var asked = new CountdownEvent(3);
        var allAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var processor in _processors.Values)
        {
            processor.OnClose = () =>
            {
                if (asked.Signal())
                {
                    allAsked.TrySetResult();
                }

                return allAsked.Task;
            };
        }

        // Act
        await sut.DisposeAsync().AsTask().WaitAsync(Timeout, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(0, asked.CurrentCount);
    }

    private static Guid FlowId(int index) => new($"44444444-4444-4444-4444-{index:000000000000}");

    private static ServiceBusReceivedMessage StepMessage(Guid flowId)
        => ServiceBusModelFactory.ServiceBusReceivedMessage(
            BinaryData.FromBytes(JsonSerializer.SerializeToUtf8Bytes(new StepEnvelope { FlowId = flowId, RunId = Guid.NewGuid(), StepKey = "a", StepType = "Work" })),
            messageId: "m1");

    private async Task<ServiceBusFlowProcessorHostedService> StartAsync(int flows)
    {
        var definitions = Enumerable.Range(0, flows).Select(i =>
        {
            var flow = Substitute.For<IFlowDefinition>();
            flow.Id.Returns(FlowId(i));
            return flow;
        }).ToList();
        var store = Substitute.For<IFlowStore>();
        store.GetAllAsync().Returns([]);
        var options = new ServiceBusRuntimeOptions { AutoCreateTopology = false };
        var sut = new ServiceBusFlowProcessorHostedService(
            _client,
            options,
            new ServiceBusTopologyManager(Substitute.For<Azure.Messaging.ServiceBus.Administration.ServiceBusAdministrationClient>(), options, Microsoft.Extensions.Logging.Abstractions.NullLogger<ServiceBusTopologyManager>.Instance),
            new FlowRegistry(definitions),
            store,
            new ServiceCollection().AddSingleton<IServiceBusFlowRunner>(_runner).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            _logger);
        await sut.StartAsync(CancellationToken.None);
        Assert.Equal(flows, _processors.Count);
        return sut;
    }

    /// <summary>A processor that never connects; the test decides how stopping and closing go.</summary>
    private sealed class FakeProcessor : ServiceBusProcessor
    {
        public Func<CancellationToken, Task> OnStop { get; set; } = static _ => Task.CompletedTask;

        public Func<Task> OnClose { get; set; } = static () => Task.CompletedTask;

        public override Task StartProcessingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public override Task StopProcessingAsync(CancellationToken cancellationToken = default) => OnStop(cancellationToken);

        public override Task CloseAsync(CancellationToken cancellationToken = default) => OnClose();

        public Task DeliverAsync(ServiceBusReceivedMessage message, ServiceBusReceiver receiver, CancellationToken processorToken)
            => OnProcessMessageAsync(new ProcessMessageEventArgs(message, receiver, processorToken));
    }

    private sealed class RecordingRunner : IServiceBusFlowRunner
    {
        public Func<CancellationToken, Task> OnRunStep { get; set; } = static _ => Task.CompletedTask;

        public ValueTask RunStepAsync(StepEnvelope envelope, ServiceBusReceivedMessage message, CancellationToken ct) => new(OnRunStep(ct));

        public ValueTask TriggerByScheduleAsync(Guid flowId, string triggerKey, string messageId, CancellationToken ct) => ValueTask.CompletedTask;
    }

    private sealed class RecordingLogger : ILogger<ServiceBusFlowProcessorHostedService>
    {
        public System.Collections.Concurrent.ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Enqueue((logLevel, formatter(state, exception), exception));
    }
}
