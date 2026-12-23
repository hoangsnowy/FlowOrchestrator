using System.Threading.Channels;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using CoreExecutionContext = FlowOrchestrator.Core.Execution.ExecutionContext;

namespace FlowOrchestrator.InMemory.Tests;

/// <summary>The engine tells by the message id whether a late message is the one that executed a step.</summary>
public sealed class InMemoryRunnerJobIdTests
{
    [Fact]
    public async Task Step_IsHandedToTheEngine_WithTheIdTheDispatcherReturned()
    {
        // Arrange
        var channel = Channel.CreateUnbounded<InMemoryStepEnvelope>();
        var seen = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = Substitute.For<IFlowOrchestrator>();
        engine.RunStepAsync(Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                seen.TrySetResult(call.Arg<IExecutionContext>().JobId);
                return new ValueTask<object?>((object?)null);
            });
        await using var services = new ServiceCollection().AddSingleton(engine).BuildServiceProvider();
        using var runner = new InMemoryStepRunnerHostedService(channel.Reader, services.GetRequiredService<IServiceScopeFactory>(), NullLogger<InMemoryStepRunnerHostedService>.Instance);
        await runner.StartAsync(CancellationToken.None);
        var dispatcher = new InMemoryStepDispatcher(channel.Writer);
        var runId = Guid.NewGuid();

        // Act
        var id = await dispatcher.EnqueueStepAsync(new CoreExecutionContext { RunId = runId }, Substitute.For<IFlowDefinition>(), new StepInstance("a", "Work") { RunId = runId }, CancellationToken.None);
        var jobId = await seen.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await runner.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(id, jobId);
    }
}
