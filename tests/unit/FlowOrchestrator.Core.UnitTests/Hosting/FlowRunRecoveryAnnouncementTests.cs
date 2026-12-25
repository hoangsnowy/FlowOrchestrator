using System.Diagnostics.Metrics;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Hosting;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Hosting;

/// <summary>What startup recovery ends is announced like what the engine ends: a listener that waits for the end of a run would otherwise wait for ever.</summary>
public sealed class FlowRunRecoveryAnnouncementTests
{
    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000f3");

    private readonly InMemoryFlowRunStore _store = new();
    private readonly List<string> _heard = [];
    private readonly IFlowEventNotifier _listener = Substitute.For<IFlowEventNotifier>();

    public FlowRunRecoveryAnnouncementTests()
        => _listener.PublishAsync(Arg.Any<FlowLifecycleEvent>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            _heard.Add(call.ArgAt<FlowLifecycleEvent>(0) switch
            {
                RunCompletedEvent run => $"run {run.Status}",
                StepCompletedEvent step => $"{step.StepKey} {step.Status}",
                var other => other.Type
            });
            return ValueTask.CompletedTask;
        });

    private async Task<Guid> StartRunAsync(params (string Key, string Status)[] steps)
    {
        var runId = Guid.NewGuid();
        await _store.StartRunAsync(FlowId, "Announced", runId, "manual", null, null);
        foreach (var (key, status) in steps)
        {
            Assert.True(await _store.TryRecordDispatchAsync(runId, key));
            Assert.True(await _store.TryClaimStepAsync(runId, key));
            await _store.RecordStepStartAsync(runId, key, "Work", null, null);
            if (status != "Running")
            {
                await _store.RecordStepCompleteAsync(runId, key, status, null, null);
            }
        }

        return runId;
    }

    private static async Task<IOutputsRepository> OutputOfALoopAsync(Guid runId, string key)
    {
        var outputs = new InMemoryOutputsRepository();
        await outputs.SaveStepOutputAsync(
            new FlowOrchestrator.Core.Execution.ExecutionContext { RunId = runId }, Substitute.For<IFlowDefinition>(), new StepInstance(key, "ForEach"), new StepResult { Key = key, Result = new { iterations = 1 } });
        return outputs;
    }

    private Task RecoverAsync(StepCollection steps, IOutputsRepository? outputs = null, FlowOrchestratorTelemetry? telemetry = null)
        => new FlowRunRecoveryHostedService(
            _store, [_store], new FlowRegistry([Flow(FlowId, "1", steps)]), new FlowGraphPlanner(), Substitute.For<IStepDispatcher>(), outputs ?? new InMemoryOutputsRepository(),
            NullLogger<FlowRunRecoveryHostedService>.Instance, eventNotifier: _listener, telemetry: telemetry, observability: new FlowObservabilityOptions()).StartAsync(CancellationToken.None);

    [Fact]
    public async Task ARunThatRecoveryCompletes_IsAnnouncedAndCountedOnce()
    {
        // Arrange - the process died after the last step and before it could complete the run
        await StartRunAsync(("a", "Succeeded"), ("b", "Failed"));
        using var telemetry = new FlowOrchestratorTelemetry();
        var counted = new List<string?>();
        using var meters = new MeterListener();
        meters.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument, telemetry.RunCompletedCounter))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meters.SetMeasurementEventCallback<long>((_, _, tags, _) => counted.Add(tags[0].Value as string));
        meters.Start();
        var steps = new StepCollection { ["a"] = Work(), ["b"] = Work("a") };

        // Act
        await RecoverAsync(steps, telemetry: telemetry);
        await RecoverAsync(steps, telemetry: telemetry);

        // Assert
        Assert.Equal(["run Failed"], _heard);
        Assert.Equal(["Failed"], counted);
    }

    [Fact]
    public async Task ALoopThatRecoverySettles_IsAnnouncedBeforeItsRun()
    {
        // Arrange - the last step of the loop is over, and the loop itself still Running
        var loop = Loop(1, new StepCollection { ["x"] = Work() });
        loop.ForEach = new List<object?> { 1L };
        var steps = new StepCollection { ["each"] = loop };
        var runId = await StartRunAsync(("each", "Running"), ("each.0.x", "Succeeded"));

        // Act
        await RecoverAsync(steps, await OutputOfALoopAsync(runId, "each"));

        // Assert
        Assert.Equal(["each Succeeded", "run Succeeded"], _heard);
    }

    [Fact]
    public async Task ALoopThatADeployRemoved_IsAnnouncedAsSkipped()
    {
        // Arrange
        var runId = await StartRunAsync(("each", "Running"), ("each.0.x", "Succeeded"));

        // Act
        await RecoverAsync(new StepCollection { ["z"] = Work() }, await OutputOfALoopAsync(runId, "each"));

        // Assert
        Assert.Equal(["each Skipped"], _heard);
    }

    [Fact]
    public async Task AListenerThatFails_DoesNotKeepRecoveryFromTheOtherRuns()
    {
        // Arrange
        Guid[] runs = [await StartRunAsync(("a", "Succeeded")), await StartRunAsync(("a", "Succeeded"))];
        _listener.PublishAsync(Arg.Any<FlowLifecycleEvent>(), Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromException(new InvalidOperationException("bus is down")));

        // Act
        await RecoverAsync(new StepCollection { ["a"] = Work() });

        // Assert
        foreach (var runId in runs)
        {
            Assert.Equal("Succeeded", await _store.GetRunStatusAsync(runId));
        }
    }
}
