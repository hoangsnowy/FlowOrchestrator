using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Hosting;
using FlowOrchestrator.Core.Hosting.Internal;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace FlowOrchestrator.Core.Tests.Hosting;

/// <summary>
/// The lease service while its host stops: it is asked to stop before the runtime, whose steps are still running, so it ends
/// the sweep there and renews the leases until every hosted service has stopped.
/// </summary>
public sealed class FlowStepLeaseShutdownTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly IFlowRunRuntimeStore _store = Substitute.For<IFlowRunRuntimeStore>();
    private readonly StepLeaseKeeper _keeper = new(new FlowRunControlOptions { StepLeaseDuration = TimeSpan.FromMilliseconds(300) });

    private FlowStepLeaseHostedService CreateService() => new(
        new ServiceCollection()
            .AddSingleton(_store)
            .AddSingleton(new FlowRegistry([Substitute.For<IFlowDefinition>()]))
            .AddSingleton(Substitute.For<IStepDispatcher>())
            .AddSingleton(Substitute.For<IOutputsRepository>())
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>(),
        _keeper,
        NullLogger<FlowStepLeaseHostedService>.Instance);

    [Fact]
    public async Task StopAsync_StepStillRunning_ItsLeaseIsRenewedUntilTheHostHasStopped()
    {
        // Arrange - a step holds a lease; the renewal after the stop request is the one that matters.
        var stopping = false;
        var renewedWhileStopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _store.LeaseExpiredStepLeasesAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<TimeSpan>(), Arg.Any<int>()).Returns([]);
        _store.RenewStepLeasesAsync(Arg.Any<IReadOnlyList<StepLease>>(), Arg.Any<TimeSpan>()).Returns(call =>
        {
            if (Volatile.Read(ref stopping))
            {
                renewedWhileStopping.TrySetResult();
            }

            return call.Arg<IReadOnlyList<StepLease>>();
        });
        using var sut = CreateService();
        using var step = _keeper.Track(new StepLease(Guid.NewGuid(), "slow", 1));
        await sut.StartAsync(CancellationToken.None);

        // Act
        await sut.StopAsync(CancellationToken.None);
        Volatile.Write(ref stopping, true);
        await renewedWhileStopping.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        await ((IHostedLifecycleService)sut).StoppedAsync(CancellationToken.None);

        // Assert
        Assert.True(sut.ExecuteTask!.IsCompletedSuccessfully);
        Assert.False(step.IsLost);
    }

    [Fact]
    public async Task ExpiredLease_OfAStepADeployRemoved_IsRedelivered()
    {
        // Arrange - its worker died; the version running now does not have the step any more.
        var flow = Substitute.For<IFlowDefinition>();
        flow.Id.Returns(Guid.NewGuid());
        flow.Manifest.Returns(new FlowManifest { Steps = new StepCollection { ["a"] = new StepMetadata { Type = "Work" } } });
        var runId = Guid.NewGuid();
        var expired = new ExpiredStepLease(runId, flow.Id, "gone");
        _store.LeaseExpiredStepLeasesAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<TimeSpan>(), Arg.Any<int>()).Returns([expired]);
        var dispatcher = Substitute.For<IStepDispatcher>();
        var sut = new ExpiredStepLeaseRecoverer(_store, new FlowRegistry([flow]), dispatcher, Substitute.For<IOutputsRepository>(), NullLogger.Instance);

        // Act
        var count = await sut.RecoverAsync(TimeSpan.FromMinutes(1), CancellationToken.None);

        // Assert
        Assert.Equal(1, count);
        await dispatcher.Received(1).EnqueueStepAsync(
            Arg.Is<IExecutionContext>(c => c.RunId == runId), flow, Arg.Is<IStepInstance>(s => s.Key == "gone"), CancellationToken.None);
    }

    [Fact]
    public async Task Dispose_WithoutAStop_EndsBothLoops()
    {
        // Arrange - a host whose start failed is disposed without being stopped.
        _store.LeaseExpiredStepLeasesAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<TimeSpan>(), Arg.Any<int>()).Returns([]);
        using var sut = CreateService();
        await sut.StartAsync(CancellationToken.None);

        // Act
        sut.Dispose();
        await sut.ExecuteTask!.WaitAsync(Timeout, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(sut.ExecuteTask!.IsCompletedSuccessfully);
    }
}
