using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Hosting;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace FlowOrchestrator.Core.Tests.Hosting;

/// <summary>What a host that pins flows checks before it starts, and what it stores once it has.</summary>
public sealed class ManifestPinningHostedServiceTests
{
    private readonly CapturingLogger<ManifestPinningHostedService> _logger = new();

    private sealed class PinnedFlow : IFlowDefinition
    {
        public Guid Id { get; } = Guid.Parse("5f0e0000-0000-4000-8099-0000000000f1");
        public string Version => "7";
        public FlowManifest Manifest { get; set; } = new() { Steps = new StepCollection { ["a"] = new StepMetadata { Type = "Work" } } };
    }

    private sealed class WorkHandler : IStepHandler
    {
        public ValueTask<object?> ExecuteAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step) => ValueTask.FromResult<object?>(null);
    }

    [Fact]
    public async Task HostWithoutPinning_StoresNothing_AndOnlyNamesTheMissingHandlers()
    {
        // Arrange
        using var provider = Build(null, withHandler: false, withPinStore: false);

        // Act
        await StartAsync(provider);

        // Assert - no error: a host that only shows the dashboard has no handlers.
        Assert.Contains("No step handler is registered on this host", Assert.Single(_logger.Lines).ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task APinnedFlow_IsLogged_AndItsVersionIsStoredOnceTheHostHasStarted()
    {
        // Arrange
        using var provider = Build(static pin => pin.Pin<PinnedFlow>());
        var flow = provider.GetRequiredService<FlowRegistry>().Flows.Single();

        // Act
        await StartAsync(provider);

        // Assert
        var usage = Assert.Single(await provider.GetRequiredService<IFlowManifestPinStore>().GetVersionUsageAsync(flow.Id));
        Assert.Equal(("7", 0), (usage.FlowVersion, usage.ActiveRuns));
        var line = Assert.Single(_logger.Lines);
        Assert.Equal((1020, LogLevel.Information), (line.Id, line.Level));
        Assert.Contains(usage.ManifestHash[..12], line.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStoreThatCannotKeepVersions_StopsTheHost_AndTheMessageNamesTheInterface()
    {
        // Arrange
        using var provider = Build(static pin => pin.PinAll(), withPinStore: false);

        // Act
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(provider));

        // Assert
        Assert.Contains(nameof(IFlowManifestPinStore), ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANameOfAFlowThatIsNotRegistered_StopsTheHost(bool isPinned)
    {
        // Arrange
        using var provider = Build(pin => _ = isPinned ? pin.Pin<PinnedFlow>() : pin.PinAll().FollowLatest<PinnedFlow>(), withFlow: false);

        // Act
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(provider));

        // Assert
        Assert.Contains(nameof(PinnedFlow), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStepTypeWithoutAHandler_StopsTheHost_AlsoInsideALoop()
    {
        // Arrange
        using var provider = Build(static pin => pin.PinAll(), change: static flow => flow.Manifest.Steps["each"] = new LoopStepMetadata
        {
            Type = "ForEach",
            ForEach = new[] { 1 },
            Steps = new StepCollection { ["inner"] = new StepMetadata { Type = "Missing" } }
        });

        // Act
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(provider));

        // Assert
        Assert.Contains("Missing", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ForEach", ex.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(ManifestPinningOptions.RequireStepHandlers), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHostThatOnlyStartsRuns_IsWarnedAboutTheMissingHandler_AndStarts()
    {
        // Arrange
        using var provider = Build(static pin =>
        {
            pin.PinAll();
            pin.RequireStepHandlers = false;
        }, withHandler: false);

        // Act
        await StartAsync(provider);

        // Assert
        Assert.Equal([1025, 1020], _logger.Ids);
        Assert.Contains("Work", _logger.Lines[0].Message, StringComparison.Ordinal);
        Assert.Equal(LogLevel.Warning, _logger.Lines[0].Level);
    }

    [Fact]
    public async Task AStepThatCannotBeStored_StopsTheHost_AndTheMessageNamesTheStep()
    {
        // Arrange
        using var provider = Build(static pin => pin.PinAll(), change: static flow => flow.Manifest.Steps["a"].Inputs["callback"] = new Action(static () => { }));

        // Act
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(provider));

        // Assert
        Assert.Contains("callback", ex.Message, StringComparison.Ordinal);
        Assert.Contains("'a", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStoreThatIsDownAtStartup_DoesNotStopTheHost()
    {
        // Arrange
        var store = Substitute.For<IFlowManifestPinStore>();
        store.SaveVersionAsync(Arg.Any<FlowManifestVersion>(), Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException());
        using var provider = Build(static pin => pin.PinAll(), store: store);

        // Act
        await StartAsync(provider);

        // Assert
        Assert.Equal([1020, 1026], _logger.Ids);
    }

    private ServiceProvider Build(
        Action<ManifestPinningOptions>? pin, bool withFlow = true, bool withHandler = true, bool withPinStore = true, IFlowManifestPinStore? store = null, Action<PinnedFlow>? change = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ILogger<ManifestPinningHostedService>>(_logger);
        services.AddFlowOrchestrator(builder =>
        {
            builder.UseInMemory();
            builder.UseInMemoryRuntime();
            if (withFlow)
            {
                builder.AddFlow<PinnedFlow>();
            }

            if (pin is not null)
            {
                builder.UseManifestPinning(pin);
            }
        });
        if (withHandler)
        {
            services.AddStepHandler<WorkHandler>("Work");
        }

        if (!withPinStore || store is not null)
        {
            services.Remove(services.Single(d => d.ServiceType == typeof(IFlowManifestPinStore)));
        }

        if (store is not null)
        {
            services.AddSingleton(store);
        }

        var provider = services.BuildServiceProvider();
        foreach (var flow in provider.GetRequiredService<FlowRegistry>().Flows.OfType<PinnedFlow>())
        {
            change?.Invoke(flow);
        }

        return provider;
    }

    private static async Task StartAsync(ServiceProvider provider)
    {
        var service = provider.GetServices<IHostedService>().OfType<ManifestPinningHostedService>().Single();
        await service.StartingAsync(CancellationToken.None);
        await service.StartAsync(CancellationToken.None);
        await service.StartedAsync(CancellationToken.None);
    }
}
