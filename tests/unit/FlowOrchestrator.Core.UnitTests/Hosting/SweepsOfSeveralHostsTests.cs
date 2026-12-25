using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Hosting.Internal;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.Core.Tests.Execution;
using FlowOrchestrator.InMemory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Hosting;

/// <summary>Hosts with different flows share a database, for example one that only serves the dashboard. A sweep only takes what its host can send.</summary>
public sealed class SweepsOfSeveralHostsTests
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000f5");

    private readonly ManualClock _clock = new();
    private readonly InMemoryFlowRunStore _store;
    private readonly IStepDispatcher _dispatcher = Substitute.For<IStepDispatcher>();

    public SweepsOfSeveralHostsTests()
    {
        _store = new InMemoryFlowRunStore { Clock = _clock };
        _dispatcher.EnqueueStepAsync(default!, default!, default!, default).ReturnsForAnyArgs(new ValueTask<string?>("job"));
    }

    private Task<int> SweepAsync(bool isExpiredLease, params IFlowDefinition[] flows)
    {
        var registry = new FlowRegistry(flows);
        var outputs = new InMemoryOutputsRepository();
        return isExpiredLease
            ? new ExpiredStepLeaseRecoverer(_store, registry, _dispatcher, outputs, NullLogger.Instance).RecoverAsync(Minute, CancellationToken.None)
            : new UnsentDispatchRecoverer(_store, registry, _dispatcher, outputs, NullLogger.Instance).RecoverAsync(Minute, CancellationToken.None);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AHostThatDoesNotKnowTheFlow_DoesNotKeepTheStepFromOneThatDoes(bool isExpiredLease, bool hasOtherFlows)
    {
        // Arrange - a step that was never sent, or whose worker has died, and a host that sweeps first and cannot send it
        var flow = Flow(FlowId, "1", new StepCollection { ["a"] = Work() });
        var runId = Guid.NewGuid();
        await _store.StartRunAsync(FlowId, "Swept", runId, "manual", null, null);
        Assert.True(await _store.TryRecordDispatchAsync(runId, "a"));
        if (isExpiredLease)
        {
            Assert.NotNull(await _store.TryAcquireStepLeaseAsync(runId, "a", "dead worker", Minute));
        }

        _clock.Now += Minute + TimeSpan.FromSeconds(1);

        // Act
        var stranger = await SweepAsync(isExpiredLease, hasOtherFlows ? [Flow(Guid.NewGuid(), "1", new StepCollection { ["a"] = Work() })] : []);
        var own = await SweepAsync(isExpiredLease, flow);

        // Assert
        Assert.Equal((0, 1), (stranger, own));
        await _dispatcher.Received(1).EnqueueStepAsync(Arg.Any<IExecutionContext>(), flow, Arg.Is<IStepInstance>(step => step!.Key == "a"), Arg.Any<CancellationToken>());
    }
}
