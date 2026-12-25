using System.Data.Common;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;
using CoreExecutionContext = FlowOrchestrator.Core.Execution.ExecutionContext;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// The store fails just before a handler runs, or just after. Before 2.3 the step was recorded <c>Failed</c> and what follows it was skipped, although its handler had
/// done nothing wrong. <see cref="EngineFaultSweepTests"/> fails each call once; these are the limits.
/// </summary>
public sealed class StepWhileTheStoreFailsTests
{
    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000e2");

    /// <summary>What a database says about a value that it does not take: it would say so again.</summary>
    private sealed class RefusedValue(string call) : DbException($"{call}: invalid text.");

    /// <summary>The store is away: the call fails each time, and so does the small read that asks whether it is there.</summary>
    private static Func<string, bool, bool> Away(string during) => (call, after) => !after && (call == during || call == nameof(IOutputsRepository.GetStepOutputAsync));

    /// <param name="hasLeases">Whether steps run under leases, and a message whose handling failed is delivered again.</param>
    private static async Task<(InterleavingSim Sim, Guid RunId)> StartAsync(bool hasLeases = true)
    {
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: hasLeases ? 1e-9 : 0) { OutputsAreRemote = true };
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["b"] = Work("a") }), recover: false);
        var runId = Guid.NewGuid();
        await sim.TriggerDirectlyAsync(0, runId);
        return (sim, runId);
    }

    [Fact]
    public async Task AnOutputThatIsSavedAtTheSecondTry_EndsTheStepAtOnce_AndItsHandlerRunsOnce()
    {
        // Arrange
        var (sim, runId) = await StartAsync();
        var writes = 0;
        sim.ShouldFail = (call, after) => call == nameof(IOutputsRepository.SaveStepOutputAsync) && !after && writes++ == 0;

        // Act - no sweep
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Equal(["a", "b"], sim.Executions.Select(e => e.Key));
    }

    [Fact]
    public async Task AnOutputThatCannotBeSaved_WhileTheStoreIsAway_LeavesTheStepRunning_UntilItRunsAgain()
    {
        // Arrange
        var (sim, runId) = await StartAsync();
        sim.ShouldFail = Away(nameof(IOutputsRepository.SaveStepOutputAsync));

        // Act
        sim.Drain(workers: 1);
        var during = sim.Statuses(runId);
        sim.ShouldFail = null;
        sim.RecoverWithoutRestart(0, workers: 1);

        // Assert
        Assert.Equal(StepStatus.Running, Assert.Single(during).Value);
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Equal(["a", "a", "b"], sim.Executions.Select(e => e.Key));
    }

    [Fact]
    public async Task AnOutputThatCannotBeSaved_WhileTheStoreIsAway_FailsTheStep_WhenThereAreNoLeases()
    {
        // Arrange - nobody would look for the step again.
        var (sim, runId) = await StartAsync(hasLeases: false);
        sim.ShouldFail = Away(nameof(IOutputsRepository.SaveStepOutputAsync));

        // Act
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal("Failed", sim.RunStatus(runId));
        Assert.Equal(StepStatus.Failed, sim.Statuses(runId)["a"]);
    }

    [Theory]
    [InlineData(nameof(IOutputsRepository.SaveStepInputAsync))]
    [InlineData(nameof(IOutputsRepository.SaveStepOutputAsync))]
    public async Task AValueThatTheStoreRefuses_FailsTheStep_InsteadOfRunningItForEver(string refused)
    {
        // Arrange
        var (sim, runId) = await StartAsync();
        sim.FailureOf = static call => new RefusedValue(call);
        sim.ShouldFail = (call, after) => call == refused && !after;

        // Act
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal("Failed", sim.RunStatus(runId));
        Assert.Contains("invalid text", (await sim.Store.GetStepAsync(runId, "a"))!.ErrorMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(nameof(IOutputsRepository.SaveStepInputAsync), 0)]
    [InlineData(nameof(IOutputsRepository.SaveStepOutputAsync), 1)]
    public async Task ASaveThatAlwaysTimesOut_WhileTheStoreIsThere_FailsTheStep_InsteadOfRunningItForEver(string slow, int executions)
    {
        // Arrange - a value so large that the command timeout is over each time; that looks like an outage.
        var (sim, runId) = await StartAsync();
        sim.ShouldFail = (call, after) => call == slow && !after;

        // Act
        sim.Drain(workers: 1);
        sim.RecoverWithoutRestart(0, workers: 1);

        // Assert
        Assert.Equal("Failed", sim.RunStatus(runId));
        Assert.Equal(executions, sim.Executions.Count);
    }

    [Fact]
    public async Task AStepThatCouldNotRun_IsNotTakenForAnOperatorsRetry_AndTheRunKeepsItsDeadline()
    {
        // Arrange - the message is gone, and the sweep sends the step; the deadline of the run passes meanwhile.
        var (sim, runId) = await StartAsync(hasLeases: false);
        sim.ShouldFail = Away(nameof(IOutputsRepository.SaveStepInputAsync));
        sim.Drain(workers: 1);
        sim.Violations.Clear();
        sim.ShouldFail = null;
        var during = sim.Statuses(runId);
        await sim.Store.ExtendDeadlineAsync(runId, DateTimeOffset.UtcNow.AddMinutes(-1));

        // Act
        sim.RecoverWithoutRestart(0, workers: 1);

        // Assert - a retry would have given it a new one.
        Assert.Equal(StepStatus.Pending, Assert.Single(during).Value);
        Assert.Equal("TimedOut", sim.RunStatus(runId));
        Assert.Empty(sim.Executions);
    }

    [Fact]
    public async Task ASaveThatSucceedsOnceTheStoreAnswers_EndsTheStep()
    {
        // Arrange - connections are cut again and again: four saves fail, the small read succeeds, and so does the fifth save
        var (sim, runId) = await StartAsync();
        var saves = 0;
        sim.ShouldFail = (call, after) => call == nameof(IOutputsRepository.SaveStepOutputAsync) && !after && ++saves <= 4;

        // Act
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Equal(["a", "b"], sim.Executions.Select(e => e.Key));
    }

    [Fact]
    public async Task ASignalWaitThatCannotBeReadAgainAndAgain_KeepsItsWait_WhenTheSweepSendsIt()
    {
        // Arrange - its first look registered the wait; from its third lease on, a message counts as one that finishes earlier work, and the store is still away then
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9) { SignalsAreRemote = true, SignalTimeoutSeconds = 3600 };
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["s"] = new StepMetadata { Type = WaitForSignalHandler.StepTypeName } }), recover: false);
        var runId = Guid.NewGuid();
        await sim.TriggerDirectlyAsync(0, runId);
        sim.Drain(workers: 1, budget: 2);
        var before = await sim.Signals.GetWaiterAsync(runId, "s");
        sim.ShouldFail = static (call, after) => call == nameof(IFlowSignalStore.GetWaiterAsync) && !after;
        sim.Drain(workers: 1, budget: 12);
        var status = sim.Statuses(runId)["s"];
        sim.Violations.Clear();
        sim.ShouldFail = null;

        // Act - the runtime has given its message up
        sim.DropMessages();
        await sim.SweepUnsentAsync(0);
        sim.Drain(workers: 1, budget: 2);

        // Assert
        Assert.NotNull(before);
        Assert.Equal(StepStatus.Pending, status);
        Assert.Equal(before!.ExpiresAt, (await sim.Signals.GetWaiterAsync(runId, "s"))!.ExpiresAt);
    }

    [Fact]
    public async Task ALoopWhoseOutputWasSavedWithoutAnAnswer_IsNotTakenForOneThatADeployHasChanged()
    {
        // Arrange - a changed loop reads all of its iterations at the end of each
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9) { OutputsAreRemote = true };
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["each"] = Loop(1, new StepCollection { ["x"] = Work() }) }), recover: false);
        var runId = Guid.NewGuid();
        await sim.TriggerDirectlyAsync(0, runId);
        var saves = 0;
        sim.ShouldFail = (call, after) => call == nameof(IOutputsRepository.SaveStepOutputAsync) && after && saves++ == 0;

        // Act
        sim.Drain(workers: 1, budget: 1);
        var output = System.Text.Json.JsonSerializer.Serialize(await sim.Outputs.GetStepOutputAsync(runId, "each"));
        sim.Drain(workers: 1);

        // Assert
        Assert.DoesNotContain("mixed", output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Succeeded", sim.RunStatus(runId));
    }

    [Fact]
    public async Task ACheckThatCannotSaveItsAnswer_ComesBackWithItsOwnMessage()
    {
        // Arrange - the poll state is in the message; a sweep would make a new one from the manifest.
        var sim = new InterleavingSim(seed: 1, yieldInStores: false, faultRate: 1e-9) { OutputsAreRemote = true, Outcome = static (_, check) => check < 9 ? StepStatus.Pending : StepStatus.Succeeded };
        await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["a"] = Work() }), recover: false);
        var runId = Guid.NewGuid();
        await sim.TriggerDirectlyAsync(0, runId);
        sim.ShouldFail = Away(nameof(IOutputsRepository.SaveStepOutputAsync));

        // Act
        sim.Drain(workers: 1, budget: 3);
        var (status, queued) = (sim.Statuses(runId)["a"], sim.QueuedKeys.ToList());
        sim.Violations.Clear();
        sim.ShouldFail = null;
        sim.Drain(workers: 1);

        // Assert
        Assert.Equal(StepStatus.Pending, status);
        Assert.Equal(["a"], queued);
        Assert.Equal("Succeeded", sim.RunStatus(runId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnInputThatCannotBeSaved_LeavesTheStepToTheNextMessage_OrToTheSweep(bool hasLeases)
    {
        // Arrange
        var (sim, runId) = await StartAsync(hasLeases);
        sim.ShouldFail = Away(nameof(IOutputsRepository.SaveStepInputAsync));

        // Act - without leases the simulated queue drops the message, as a runtime does that has given up.
        sim.Drain(workers: 1, budget: 50);
        var executedDuring = sim.Executions.Count;
        sim.ShouldFail = null;
        sim.Violations.Clear();
        sim.RecoverWithoutRestart(0, workers: 1);

        // Assert
        Assert.Equal(0, executedDuring);
        Assert.Equal("Succeeded", sim.RunStatus(runId));
        Assert.Equal(["a", "b"], sim.Executions.Select(e => e.Key));
    }

    private static async Task<Exception?> ExecuteAsync(IStepHandlerMetadata handler, IServiceProvider services)
    {
        var flow = Flow(FlowId, "1", new StepCollection { ["s"] = new StepMetadata { Type = handler.Type, Inputs = { ["signalName"] = "go" } } });
        var executor = new DefaultStepExecutor([handler], services, new InMemoryOutputsRepository(), new InMemoryFlowRunStore());
        var step = new StepInstance("s", handler.Type) { RunId = Guid.NewGuid() };
        return await Record.ExceptionAsync(async () => await executor.ExecuteAsync(new CoreExecutionContext { RunId = step.RunId }, flow, step));
    }

    [Fact]
    public async Task AWaitForSignal_ThatCannotReadItsWaiter_HasNotRun()
    {
        // Arrange
        var signals = Substitute.For<IFlowSignalStore>();
        signals.GetWaiterAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(new SimulatedOutage("GetWaiterAsync"));
        var services = new ServiceCollection().AddSingleton(signals).AddTransient<WaitForSignalHandler>().BuildServiceProvider();

        // Act
        var failure = await ExecuteAsync(new StepHandlerMetadata<WaitForSignalHandler>(WaitForSignalHandler.StepTypeName), services);

        // Assert
        Assert.IsType<SimulatedOutage>(Assert.IsType<StepNotRunException>(failure).Cause);
    }

    [Fact]
    public async Task AHandlerOfTheUser_WhoseOwnDatabaseIsAway_HasRun_AndFails()
    {
        // Arrange - it may have charged a card before.
        var handler = Substitute.For<IStepHandlerMetadata>();
        handler.Type.Returns("Mine");
        handler.ExecuteAsync(default!, default!, default!, default!).ReturnsForAnyArgs(_ => ValueTask.FromException<IStepResult>(new SimulatedOutage("my database")));

        // Act
        var failure = await ExecuteAsync(handler, new ServiceCollection().BuildServiceProvider());

        // Assert
        Assert.IsType<SimulatedOutage>(failure);
    }
}
