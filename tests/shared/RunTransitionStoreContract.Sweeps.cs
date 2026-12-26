using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.Testing.Shared;

/// <summary>The sweeps of a host take the steps of its own flows, and leave those of others for a host that can send them.</summary>
public abstract partial class RunTransitionStoreContract
{
    private static async Task<(Guid FlowId, Guid RunId)> StartRunOfAFlowAsync(FrontierStores stores)
    {
        var (flowId, runId) = (Guid.NewGuid(), Guid.NewGuid());
        await stores.Run.StartRunAsync(flowId, "Swept", runId, "manual", null, null);
        Assert.True(await stores.Run.TryRecordDispatchAsync(runId, "a", Guid.NewGuid(), default));
        return (flowId, runId);
    }

    [Fact]
    public async Task ASweepOfUnsentDispatches_TakesOnlyTheRunsOfItsFlows()
    {
        // Arrange
        var stores = CreateStores();
        var (flow, run) = await StartRunOfAFlowAsync(stores);
        var (otherFlow, otherRun) = await StartRunOfAFlowAsync(stores);

        // Act - the second sweep comes long before the first one's rows would be free again
        var first = await stores.Run.LeaseUnsentDispatchesAsync([flow, Guid.NewGuid()], TimeSpan.Zero, 100, default);
        var none = await stores.Run.LeaseUnsentDispatchesAsync([], TimeSpan.Zero, 100, default);
        var second = await stores.Run.LeaseUnsentDispatchesAsync([otherFlow], TimeSpan.Zero, 100, default);

        // Assert
        Assert.Equal([(run, flow, "a")], first.Select(row => (row.RunId, row.FlowId, row.StepKey)));
        Assert.NotEqual(Guid.Empty, first[0].DispatchToken);
        Assert.Empty(none);
        Assert.Equal([(otherRun, otherFlow, "a")], second.Select(row => (row.RunId, row.FlowId, row.StepKey)));
    }

    [Fact]
    public async Task ASweepOfExpiredLeases_TakesOnlyTheRunsOfItsFlows()
    {
        // Arrange
        var stores = CreateStores();
        var (flow, run) = await StartRunOfAFlowAsync(stores);
        var (otherFlow, otherRun) = await StartRunOfAFlowAsync(stores);
        Assert.NotNull(await stores.Runtime.TryAcquireStepLeaseAsync(run, "a", "dead", TimeSpan.Zero));
        Assert.NotNull(await stores.Runtime.TryAcquireStepLeaseAsync(otherRun, "a", "dead", TimeSpan.Zero));
        await WaitForTheClockAsync();

        // Act
        var first = await stores.Runtime.LeaseExpiredStepLeasesAsync([flow], TimeSpan.FromMinutes(1), 100);
        var none = await stores.Runtime.LeaseExpiredStepLeasesAsync([], TimeSpan.FromMinutes(1), 100);
        var second = await stores.Runtime.LeaseExpiredStepLeasesAsync([otherFlow], TimeSpan.FromMinutes(1), 100);

        // Assert
        Assert.Equal([(run, flow, "a")], first.Select(row => (row.RunId, row.FlowId, row.StepKey)));
        Assert.Empty(none);
        Assert.Equal([(otherRun, otherFlow, "a")], second.Select(row => (row.RunId, row.FlowId, row.StepKey)));
    }

    [Fact]
    public async Task ASweepForManyFlows_FindsTheRunsOfEach()
    {
        // Arrange - more flows than SQL Server takes parameters in one statement
        var stores = CreateStores();
        var (flow, run) = await StartRunOfAFlowAsync(stores);
        var flows = Enumerable.Range(0, 4_500).Select(_ => Guid.NewGuid()).Append(flow).ToArray();

        // Act
        var rows = await stores.Run.LeaseUnsentDispatchesAsync(flows, TimeSpan.Zero, 100, default);

        // Assert
        Assert.Equal([run], rows.Select(row => row.RunId));
    }

    [Fact]
    public async Task TheRunsThatAreToEnd_AreThoseRunningPastTheirDeadline_TimedOutOrCancelled()
    {
        // Arrange - the time comes with an offset, as the clock of a host in Hanoi gives it
        var stores = CreateStores();
        var now = new DateTimeOffset(2031, 5, 4, 18, 0, 0, TimeSpan.FromHours(7));
        var flowId = Guid.NewGuid();
        var past = await StartAsync(now.AddMilliseconds(-1));
        var exactlyNow = await StartAsync(now);
        await StartAsync(now.AddSeconds(1));
        await StartAsync(deadline: null);
        var cancelled = await StartAsync(deadline: null);
        Assert.True(await stores.Control.RequestCancelAsync(cancelled, "test"));
        var timedOut = await StartAsync(now.AddDays(1));
        Assert.True(await stores.Control.MarkTimedOutAsync(timedOut, "test"));
        var over = await StartAsync(now.AddDays(-1));
        await stores.Run.CompleteRunAsync(over, "Succeeded");
        var withoutControl = Guid.NewGuid();
        await stores.Run.StartRunAsync(flowId, "Due", withoutControl, "manual", null, null);

        // Act - other tests have runs in the same database
        var due = (await stores.Control.GetRunsDueToEndAsync(now, default))!.Where(run => run.FlowId == flowId).Select(run => run.RunId);

        // Assert
        Assert.Equal(new[] { past, exactlyNow, cancelled, timedOut }.Order(), due.Order());

        async Task<Guid> StartAsync(DateTimeOffset? deadline)
        {
            var runId = Guid.NewGuid();
            await stores.Run.StartRunAsync(flowId, "Due", runId, "manual", """{"order":1}""", null);
            await stores.Control.ConfigureRunAsync(runId, flowId, "manual", null, deadline?.ToUniversalTime());
            return runId;
        }
    }
}
