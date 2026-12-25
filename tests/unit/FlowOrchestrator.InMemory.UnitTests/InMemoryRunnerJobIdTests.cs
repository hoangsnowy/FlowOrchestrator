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

    /// <summary>
    /// The engine ends a late message early when it knows that another one executed the step, because that one is delivered again
    /// if it failed. One that was given up is not, so a late message has to do the work.
    /// </summary>
    [Fact]
    public async Task AfterAMessageWasGivenUp_LaterOnesCarryNoId()
    {
        // Arrange - the store does not answer while the first message is handled, and this runner cannot deliver it again.
        var seen = Channel.CreateUnbounded<string?>();
        var calls = 0;
        await using var host = await StartAsync(context =>
        {
            seen.Writer.TryWrite(context.JobId);
            return ++calls == 1 ? throw new TimeoutException("The database did not answer.") : null;
        });

        // Act
        await host.SendAsync(new CoreExecutionContext { RunId = Guid.NewGuid() });
        var first = await seen.Reader.ReadAsync(TestContext.Current.CancellationToken);
        await host.SendAsync(new CoreExecutionContext { RunId = Guid.NewGuid() });
        var second = await seen.Reader.ReadAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(first);
        Assert.Null(second);
    }

    [Fact]
    public async Task EntryStep_StillSeesTheTriggerThatFired()
    {
        // Arrange
        var seen = new TaskCompletionSource<IExecutionContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await StartAsync(context =>
        {
            seen.TrySetResult(context);
            return null;
        });
        var sent = new TriggerContext
        {
            RunId = Guid.NewGuid(),
            PrincipalId = "someone",
            TriggerData = "payload",
            TriggerHeaders = new Dictionary<string, string> { ["X-Id"] = "7" },
            Flow = Substitute.For<IFlowDefinition>(),
            Trigger = new Trigger("nightly", "Cron", null),
            SourceRunId = Guid.NewGuid()
        };

        // Act
        var id = await host.SendAsync(sent);
        var received = await seen.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        // Assert
        var trigger = Assert.IsAssignableFrom<ITriggerContext>(received);
        Assert.Equal(
            (sent.RunId, sent.PrincipalId, sent.TriggerData, sent.TriggerHeaders, sent.Flow, sent.Trigger, sent.SourceRunId, id),
            (trigger.RunId, trigger.PrincipalId, trigger.TriggerData, trigger.TriggerHeaders, trigger.Flow, trigger.Trigger, trigger.SourceRunId, trigger.JobId));
        Assert.Null(sent.JobId);
    }

    private static async Task<Host> StartAsync(Func<IExecutionContext, object?> run)
    {
        var channel = Channel.CreateUnbounded<InMemoryStepEnvelope>();
        var engine = Substitute.For<IFlowOrchestrator>();
        engine.RunStepAsync(Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), Arg.Any<CancellationToken>())
            .Returns(call => new ValueTask<object?>(run(call.Arg<IExecutionContext>())));
        var services = new ServiceCollection().AddSingleton(engine).BuildServiceProvider();
        var runner = new InMemoryStepRunnerHostedService(channel.Reader, services.GetRequiredService<IServiceScopeFactory>(), NullLogger<InMemoryStepRunnerHostedService>.Instance);
        await runner.StartAsync(CancellationToken.None);
        return new Host(runner, services, new InMemoryStepDispatcher(channel.Writer));
    }

    /// <summary>A running step runner, one step at a time.</summary>
    private sealed class Host(InMemoryStepRunnerHostedService runner, ServiceProvider services, InMemoryStepDispatcher dispatcher) : IAsyncDisposable
    {
        public async Task<string?> SendAsync(IExecutionContext context)
            => await dispatcher.EnqueueStepAsync(context, Substitute.For<IFlowDefinition>(), new StepInstance("a", "Work") { RunId = context.RunId }, CancellationToken.None);

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            await runner.StopAsync(CancellationToken.None);
            runner.Dispose();
            await services.DisposeAsync();
        }
    }
}
