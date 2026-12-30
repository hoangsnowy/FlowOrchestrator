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
    public async Task Dispatcher_OfAStoppedHost_CanBeDisposedAndStoppedAgain()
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

    /// <summary>A dispatcher that is disposed while the host runs does not fail the stop of the host.</summary>
    /// <param name="start">Whether the host has been started before the dispatcher is disposed.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dispatcher_DisposedBeforeTheHostStops_DoesNotFailTheStop(bool start)
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddFlowOrchestrator(options =>
        {
            options.UseInMemory();
            options.UseInMemoryRuntime();
        });
        using var host = builder.Build();
        if (start)
            await host.StartAsync();
        var dispatcher = host.Services.GetRequiredService<PeriodicTimerRecurringTriggerDispatcher>();

        // Act
        var exception = await Record.ExceptionAsync(async () =>
        {
            await dispatcher.DisposeAsync();
            await host.StopAsync();
        });

        // Assert
        Assert.Null(exception);
    }
}
