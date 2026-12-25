using System.Threading.Channels;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using CoreExecutionContext = FlowOrchestrator.Core.Execution.ExecutionContext;

namespace FlowOrchestrator.InMemory.Tests;

/// <summary>A message whose handling throws, because the store of the runs is away for a moment, is delivered again, as Hangfire and Service Bus do.</summary>
public sealed class InMemoryRunnerRedeliveryTests : IAsyncDisposable
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    private readonly Channel<InMemoryStepEnvelope> _channel = Channel.CreateUnbounded<InMemoryStepEnvelope>();
    private readonly Channel<(string Key, string? JobId, bool HasMark)> _delivered = Channel.CreateUnbounded<(string, string?, bool)>();
    private readonly TaskCompletionSource _givenUp = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ServiceProvider _services;
    private readonly InMemoryStepRunnerHostedService _runner;
    private Func<string, int, bool> _fails = static (_, _) => false;
    private int _deliveries;
    private Exception _failure = new TimeoutException("The database did not answer.");

    /// <summary>Starts a runner whose engine takes its mark out of the inputs, as the real one does, and then fails as told.</summary>
    public InMemoryRunnerRedeliveryTests()
    {
        var engine = Substitute.For<IFlowOrchestrator>();
        engine.RunStepAsync(Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var step = call.Arg<IStepInstance>();
            _delivered.Writer.TryWrite((step.Key, call.Arg<IExecutionContext>().JobId, step.Inputs.Remove("__recheck")));
            return _fails(step.Key, ++_deliveries) ? throw _failure : new ValueTask<object?>((object?)null);
        });
        _services = new ServiceCollection().AddSingleton(engine).BuildServiceProvider();
        _runner = new InMemoryStepRunnerHostedService(_channel.Reader, _services.GetRequiredService<IServiceScopeFactory>(), new Logger(_givenUp), _channel.Writer)
        {
            RedeliveryDelay = static _ => TimeSpan.Zero
        };
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await _runner.StopAsync(CancellationToken.None);
        _runner.Dispose();
        await _services.DisposeAsync();
    }

    private async Task<string?> SendAsync(string key)
        => await new InMemoryStepDispatcher(_channel.Writer).EnqueueStepAsync(
            new CoreExecutionContext { RunId = Guid.NewGuid() },
            Substitute.For<IFlowDefinition>(),
            new StepInstance(key, "Work") { Inputs = new Dictionary<string, object?> { ["__recheck"] = true } },
            CancellationToken.None);

    private async Task<(string Key, string? JobId, bool HasMark)> NextAsync()
        => await _delivered.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Budget, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMessageThatCouldNotBeHandled_IsDeliveredAgain_WithItsIdAndItsMark(bool looksLikeACancellation)
    {
        // Arrange - some clients report a timeout as a cancellation
        _failure = looksLikeACancellation ? new TaskCanceledException("The client timed out.") : _failure;
        _fails = static (_, deliveries) => deliveries < 3;
        await _runner.StartAsync(CancellationToken.None);

        // Act
        var id = await SendAsync("a");
        var delivered = new[] { await NextAsync(), await NextAsync(), await NextAsync() };
        await SendAsync("b");
        var next = await NextAsync();

        // Assert - and once it could be handled, it does not come again
        Assert.All(delivered, message => Assert.Equal(("a", id, true), message));
        Assert.Equal("b", next.Key);
        Assert.NotNull(next.JobId);
    }

    [Fact]
    public async Task AMessageThatNeverCanBeHandled_IsGivenUp_AndTheOthersAreNotHeldUp()
    {
        // Arrange
        _fails = static (key, _) => key == "a";
        await _runner.StartAsync(CancellationToken.None);

        // Act
        await SendAsync("a");
        await _givenUp.Task.WaitAsync(Budget, TestContext.Current.CancellationToken);
        await SendAsync("b");
        var keys = new List<string>();
        for (var i = 0; i <= InMemoryStepRunnerHostedService.MaxDeliveries; i++)
        {
            keys.Add((await NextAsync()).Key);
        }

        // Assert
        Assert.Equal([.. Enumerable.Repeat("a", InMemoryStepRunnerHostedService.MaxDeliveries), "b"], keys);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(5, 16)]
    [InlineData(6, 30)]
    [InlineData(40, 30)]
    public void TheWaitBetweenDeliveries_Grows_UpToHalfAMinute(int deliveries, int expectedSeconds)
    {
        // Arrange
        using var runner = new InMemoryStepRunnerHostedService(_channel.Reader, _services.GetRequiredService<IServiceScopeFactory>(), new Logger(_givenUp));

        // Act
        var delay = runner.RedeliveryDelay(deliveries);

        // Assert
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), delay);
    }

    /// <summary>Tells when a message was given up.</summary>
    private sealed class Logger(TaskCompletionSource givenUp) : ILogger<InMemoryStepRunnerHostedService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id == 3130)
            {
                givenUp.TrySetResult();
            }
        }
    }
}
