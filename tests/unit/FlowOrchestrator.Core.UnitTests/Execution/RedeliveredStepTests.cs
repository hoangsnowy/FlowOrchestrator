using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// A step's message delivered again while the step is being executed, or after its run is over: neither may change anything.
/// The deliveries that have something to finish are covered by <see cref="EngineFaultSweepTests"/>.
/// </summary>
public sealed class RedeliveredStepTests
{
    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000fb");

    private readonly InterleavingSim _sim = new(seed: 0, yieldInStores: false);

    [Theory]
    [InlineData("""{"iterations":5}""")]
    [InlineData("""{"rows":5}""")]
    [InlineData(null)]
    public async Task StepStillExecuting_IsLeftAlone_WhateverItsLastAttemptReturned(string? previousOutput)
    {
        // Arrange - a retried step runs on another worker; its first attempt's output looks like that of a loop.
        await _sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["b"] = Work("a") }), recover: false);
        var runId = _sim.Trigger(0);
        await _sim.HoldOnAnotherWorkerAsync(runId, "a", previousOutput);

        // Act
        _sim.RunAlone(0, "a");

        // Assert
        Assert.Equal(StepStatus.Running, Assert.Single(_sim.Statuses(runId)).Value);
        Assert.Empty(_sim.QueuedKeys);
        Assert.Empty(_sim.Executions);
    }

    [Fact]
    public async Task RunIsOver_AndANewVersionHasAnotherStep_DoesNotStartIt()
    {
        // Arrange - v1 ran a and ended; v2 adds b after it.
        await _sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["a"] = Work() }), recover: false);
        var runId = _sim.Trigger(0);
        _sim.RunAlone(0, "a");
        Assert.Equal("Succeeded", _sim.RunStatus(runId));
        _sim.StopReplica(0);
        await _sim.StartReplicaAsync(1, Flow(FlowId, "2", new StepCollection { ["a"] = Work(), ["b"] = Work("a") }), recover: false);

        // Act
        _sim.Redeliver(runId, "a");
        _sim.RunAlone(1, "a");

        // Assert
        Assert.Empty(_sim.QueuedKeys);
        Assert.Equal("a", Assert.Single(_sim.Statuses(runId)).Key);
    }
}
