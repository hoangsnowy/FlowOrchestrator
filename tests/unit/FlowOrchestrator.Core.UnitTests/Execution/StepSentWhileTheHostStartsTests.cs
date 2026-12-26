using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// A host takes messages before its sync has stored its manifests, because its runtime was registered first. Until 2.3.0, a step that the deploy added could reach a
/// host of the version before in that time, which found its own manifest stored, took the step for a removed one and recorded it <c>Skipped</c>. The run then ended
/// <c>Succeeded</c> without it. Found on a real Service Bus namespace, where the start takes two seconds; the emulator hid it.
/// </summary>
public sealed class StepSentWhileTheHostStartsTests
{
    private const int SeedCount = 1_500;

    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-000000000061");

    private static IFlowDefinition Loops(string version, int items, int limit, StepCollection body)
    {
        var loop = Loop(limit, body, "s1");
        loop.ForEach = Enumerable.Range(0, items).Select(i => (object?)(long)i).ToList();
        return Flow(FlowId, version, new StepCollection { ["s1"] = Work(), ["each"] = loop, ["s4"] = Work("each") });
    }

    [Theory]
    [InlineData("entry")]
    [InlineData("append")]
    public async Task StepAddedToALoop_SentBeforeTheSync_IsNotSkippedByTheOldVersion(string variant)
    {
        // Arrange - the run is in the loop, and the new host works but has not synced yet
        var harness = new ManifestDeployHarness();
        await harness.StartReplicaAsync(0, Loops("1", 2, 1, new StepCollection { ["a"] = Work(), ["b"] = Work("a") }));
        var runId = await harness.TriggerAsync(0);
        await harness.RunKeyOnAsync(0, "s1");
        await harness.RunKeyOnAsync(0, "each");
        var completeStart = await harness.BeginStartAsync(1, Loops("2", 2, 1, new StepCollection { ["a"] = Work(), ["b"] = Work("a"), ["n"] = variant == "entry" ? Work() : Work("b") }));
        await harness.RunKeyOnAsync(1, "each.0.a");
        if (variant == "append")
        {
            await harness.RunKeyOnAsync(1, "each.0.b");
        }

        // Act - the old host gets the new step
        await harness.RunKeyOnAsync(0, "each.0.n");
        var afterOldHost = await harness.StepStatusesAsync(runId);
        await completeStart();
        await harness.DrainOnAsync(1);

        // Assert
        Assert.DoesNotContain("each.0.n", afterOldHost);
        var statuses = await harness.StepStatusesAsync(runId);
        Assert.Equal("Succeeded", statuses["each.0.n"]);
        Assert.Equal("Succeeded", statuses["each.1.n"]);
        Assert.Equal("Succeeded", await harness.RunStatusAsync(runId));
    }

    [Fact]
    public async Task StepAddedToTheFlow_SentByATriggerBeforeTheSync_IsNotSkippedByTheOldVersion()
    {
        // Arrange
        var harness = new ManifestDeployHarness();
        await harness.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["s1"] = Work() }));
        _ = await harness.BeginStartAsync(1, Flow(FlowId, "2", new StepCollection { ["s1"] = Work(), ["e0"] = Work() }));
        var runId = await harness.TriggerAsync(1);

        // Act
        await harness.RunKeyOnAsync(0, "e0");

        // Assert - it went back to the queue
        Assert.DoesNotContain("e0", await harness.StepStatusesAsync(runId));
        Assert.Contains("e0", harness.QueuedKeys);
    }

    [Fact]
    public async Task NewVersionFailsAfterItSentAStep_TheRunEnds_OnceAHostOfTheOldVersionHasStartedAgain()
    {
        // Arrange - a surge deploy that is rolled back: the old host has run all the time, and the new one is gone before its sync
        var v1 = Flow(FlowId, "1", new StepCollection { ["s1"] = Work() });
        var harness = new ManifestDeployHarness();
        await harness.StartReplicaAsync(0, v1);
        _ = await harness.BeginStartAsync(1, Flow(FlowId, "2", new StepCollection { ["s1"] = Work(), ["e0"] = Work() }));
        var runId = await harness.TriggerAsync(1);
        await harness.RunKeyOnAsync(0, "s1");
        await harness.RunKeyOnAsync(0, "e0");
        var beforeRestart = (Run: await harness.RunStatusAsync(runId), Queue: harness.QueuedKeys);

        // Act
        await harness.StartReplicaAsync(0, v1);
        await harness.DrainOnAsync(0);

        // Assert
        Assert.Equal("Running", beforeRestart.Run);
        Assert.Equal(["e0"], beforeRestart.Queue);
        Assert.Equal("Skipped", (await harness.StepStatusesAsync(runId))["e0"]);
        Assert.Equal("Succeeded", await harness.RunStatusAsync(runId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddedStep_IsNotSentBeforeTheWriteOfTheManifestIsDone(bool byRecovery)
    {
        // Arrange - a run in flight, and a new host whose write takes its time
        var harness = new ManifestDeployHarness();
        await harness.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["s1"] = Work(), ["wait"] = Gate("s1") }));
        await harness.TriggerAsync(0);
        await harness.RunKeyOnAsync(0, "s1");
        var saved = new TaskCompletionSource<FlowDefinitionRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ManifestStore = Substitute.For<IFlowStore>();
        harness.ManifestStore.SaveAsync(Arg.Any<FlowDefinitionRecord>()).Returns(_ =>
        {
            saving.TrySetResult();
            return saved.Task;
        });
        _ = await harness.BeginStartAsync(1, Flow(FlowId, "2", new StepCollection { ["s1"] = Work(), ["wait"] = Gate("s1"), ["n"] = Work("s1") }));

        harness.Signal();

        // Act
        var work = byRecovery ? harness.RecoverBeforeSyncAsync(1) : harness.RunKeyOnAsync(1, "wait");
        await saving.Task.WaitAsync(TimeSpan.FromSeconds(60));
        var queuedBefore = harness.QueuedKeys;
        saved.SetResult(new FlowDefinitionRecord());
        await work;

        // Assert
        Assert.DoesNotContain("n", queuedBefore);
        Assert.Contains("n", harness.QueuedKeys);
    }

    /// <param name="recovers">Whether startup recovery runs at the same time, too, as with <c>HostOptions.ServicesStartConcurrently</c>.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewVersion_WorksWhileItSyncs_NoStepIsEverSkipped(bool recovers)
    {
        // Arrange
        var failures = new List<string>();
        for (var seed = 0; seed < SeedCount; seed++)
        {
            var sim = new InterleavingSim(seed) { WorksBeforeItsSync = true };
            var random = sim.Random;
            var (workers, items, limit) = (random.Next(1, 5), random.Next(1, 6), random.Next(1, 4));
            var after = random.Next(3) switch { 0 => Work(), 1 => Work("a"), _ => Work("b") };

            // Act
            await sim.StartReplicaAsync(0, Loops("1", items, limit, new StepCollection { ["a"] = Work(), ["b"] = Work("a") }), recover: false);
            var runId = sim.Trigger(0);
            var steps = random.Next(0, 200);
            for (var i = 0; i < steps && sim.Step(workers); i++)
            {
            }

            await sim.StartReplicaAsync(1, Loops("2", items, limit, new StepCollection { ["a"] = Work(), ["b"] = Work("a"), ["n"] = after }), recover: recovers);
            steps = random.Next(0, 300);
            for (var i = 0; i < steps && sim.Step(workers); i++)
            {
            }

            sim.StopReplica(0);
            sim.Drain(workers);

            // Assert
            var skipped = sim.Statuses(runId).Where(s => s.Value == StepStatus.Skipped).Select(s => s.Key).ToList();
            if (skipped.Count > 0 || sim.RunStatus(runId) != "Succeeded" || sim.Violations.Count > 0)
            {
                failures.Add($"seed {seed}: workers {workers}, items {items}, limit {limit}: {sim.RunStatus(runId)}, skipped [{string.Join(",", skipped)}] {string.Join(";", sim.Violations)}");
            }
        }

        Assert.True(failures.Count == 0, $"{failures.Count} of {SeedCount}: {string.Join(Environment.NewLine, failures.Take(5))}");
    }

    [Fact]
    public async Task Host_WhoseServiceTriggersAFlowAndWaits_Starts_AndHasStoredTheManifestBeforeTheFirstStepIsSent()
    {
        // Arrange - the service is registered where a runtime registers its own: before the sync
        var flow = Flow(FlowId, "2", new StepCollection { ["s1"] = Work() });
        var store = new InMemoryFlowStore();
        var storedWhenSent = new List<string?>();
        var dispatcher = Substitute.For<IStepDispatcher>();
        dispatcher.EnqueueStepAsync(Arg.Any<IExecutionContext>(), Arg.Any<IFlowDefinition>(), Arg.Any<IStepInstance>(), Arg.Any<CancellationToken>())
            .Returns(async ValueTask<string?> (_) =>
            {
                storedWhenSent.Add((await store.GetByIdAsync(FlowId))?.ManifestJson);
                return "job";
            });
        using var host = new HostBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureServices(services => services.AddFlowOrchestrator(options =>
            {
                options.UseInMemory();
                options.UseInMemoryRuntime();
                options.Services.AddSingleton<IFlowStore>(store);
                options.Services.AddSingleton(dispatcher);
                options.Services.AddSingleton(flow);
                options.Services.AddHostedService(sp => new TriggersAtStart(sp, flow));
            }))
            .Build();

        // Act
        await host.StartAsync().WaitAsync(TimeSpan.FromSeconds(60));
        await host.StopAsync();

        // Assert
        Assert.Equal(RegisteredManifest.Serialize(flow), Assert.Single(storedWhenSent));
    }

    private sealed class TriggersAtStart(IServiceProvider services, IFlowDefinition flow) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await using var scope = services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IFlowOrchestrator>().TriggerAsync(
                new TriggerContext { RunId = Guid.NewGuid(), Flow = flow, Trigger = new Trigger("manual", "Manual", new { order = 1 }) }, cancellationToken);
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
