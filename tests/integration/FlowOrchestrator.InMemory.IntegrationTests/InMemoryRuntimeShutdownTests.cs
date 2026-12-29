using FlowOrchestrator.Core.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace FlowOrchestrator.InMemory.Tests;

/// <summary>
/// The cron dispatcher of the in-memory runtime is registered as several services. The container of .NET 10 disposes an object
/// once for each of them, and the second time threw: every clean stop of a host ended with an unhandled exception.
/// </summary>
/// <remarks>The container of .NET 11, which this project uses on both frameworks, disposes it once only. So the test makes the calls itself.</remarks>
public sealed class InMemoryRuntimeShutdownTests
{
    [Fact]
    public async Task Dispatcher_CanBeStoppedAndDisposed_InAnyOrderAndMoreThanOnce()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddFlowOrchestrator(options =>
        {
            options.UseInMemory();
            options.UseInMemoryRuntime();
        });
        using var host = builder.Build();
        await host.StartAsync();
        var dispatcher = host.Services.GetRequiredService<PeriodicTimerRecurringTriggerDispatcher>();

        // Act
        await host.StopAsync();
        var exception = await Record.ExceptionAsync(async () =>
        {
            await dispatcher.DisposeAsync();
            await dispatcher.DisposeAsync();
            dispatcher.Dispose();
            await dispatcher.StopAsync(CancellationToken.None);
        });

        // Assert
        Assert.Null(exception);
    }
}
