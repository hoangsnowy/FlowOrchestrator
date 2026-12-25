using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Storage;
using static FlowOrchestrator.Core.Tests.Execution.RetryAndFaultFuzzTests;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// Seeded interleavings of pinned runs: new versions are deployed while the run is in flight, some replicas have no handler for some steps, operators
/// retry failed steps, calls fail, and workers stall past their leases. The run must end as its own version says.
/// </summary>
/// <remarks>Seeds as in <see cref="EngineInterleavingTests"/>; the regression suite runs all of them.</remarks>
public sealed class PinnedRunFuzzTests
{
    [Theory]
    [InlineData("top", 2, 0)]
    [InlineData("loop", 2, 0)]
    [InlineData("nested", 3, 0)]
    [InlineData("top", 3, 0.03)]
    [InlineData("loop", 2, 0.03)]
    [InlineData("nested", 2, 0.03)]
    public async Task VersionsDeployedDuringTheRun_ItExecutesExactlyItsOwn(string shape, int versions, double faultRate)
    {
        // Arrange
        const int seeds = 1500;
        var failures = new List<string>();

        // Act
        foreach (var seed in EngineInterleavingTests.Seeds(seeds))
        {
            var sim = CreateSim(seed, faultRate, $".pinned.{shape}.{versions}.{faultRate:0.00}");
            var flows = Versions(sim.Random, shape, versions);
            for (var v = 0; v < versions; v++)
            {
                ForEachStep(flows[v].Manifest.Steps, step => step.Inputs["v"] = v + 1);
            }

            Check(failures, seed, await RunAsync(sim, flows, shape, stalls: false));
        }

        // Assert
        EngineInterleavingTests.Report(failures, seeds);
    }

    [Theory]
    [InlineData("top", 0, false)]
    [InlineData("loop", 0, false)]
    [InlineData("nested", 0, false)]
    [InlineData("top", 0, true)]
    [InlineData("loop", 0, true)]
    [InlineData("top", 0.03, false)]
    [InlineData("loop", 0.03, false)]
    [InlineData("nested", 0.03, true)]
    [InlineData("top", 0.03, true)]
    public async Task AReplicaWithoutSomeHandlers_ItsStepsAreParkedAndGoOn(string shape, double faultRate, bool stalls)
    {
        // Arrange
        const int seeds = 1500;
        var failures = new List<string>();
        var parked = 0;

        // Act
        foreach (var seed in EngineInterleavingTests.Seeds(seeds))
        {
            var sim = CreateSim(seed, faultRate, $".parks.{shape}.{faultRate:0.00}.{stalls}");
            var random = sim.Random;
            var version = Versions(random, shape, 1)[0];
            ForEachStep(version.Manifest.Steps, step =>
            {
                step.Inputs["v"] = 1;
                step.Type = step.Type == "Work" && random.Next(2) == 0 ? "Extra" : step.Type;
            });

            // The same version on every replica. Either the one that starts the run or the next one has no handler for some steps; the last has all.
            List<IFlowDefinition> flows = [version, .. Enumerable.Range(0, 2).Select(_ => ManifestDeployHarness.Flow(version.Id, version.Version, version.Manifest.Steps))];
            sim.MissingTypes[random.Next(2)] = ["Extra"];
            Check(failures, seed, await RunAsync(sim, flows, shape, stalls));
            parked += sim.Calls.ContainsKey(nameof(IFlowManifestPinStore.ParkStepAsync)) ? 1 : 0;
        }

        // Assert
        EngineInterleavingTests.Report(failures, seeds);
        Assert.True(parked > 0, "No step was parked, so the test proved nothing.");
    }

    private static InterleavingSim CreateSim(int seed, double faultRate, string traceSuffix)
    {
        var pinning = new ManifestPinningOptions { Enabled = true }.PinAll();
        return new InterleavingSim(seed, faultRate: faultRate > 0 ? faultRate : 1e-9) { TraceSuffix = traceSuffix, Pinning = pinning, OutputsAreRemote = true };
    }

    private static void Check(List<string> failures, int seed, List<string> problems)
    {
        if (problems.Count > 0)
        {
            failures.Add($"seed {seed}: {string.Join(" | ", problems.Distinct().Take(4))}");
        }
    }

    private static async Task<List<string>> RunAsync(InterleavingSim sim, List<IFlowDefinition> flows, string shape, bool stalls)
    {
        var bad = new List<string>();
        var seed = sim.Random.Next();
        sim.Outcome = (key, n) =>
        {
            var hash = ((seed * 7919) + Stable(key)) & 0xFFFFFF;
            return hash % 9 == 1 && n <= 2 ? StepStatus.Pending : hash % 5 < 2 && n <= 1 + (hash % 2) ? StepStatus.Failed : StepStatus.Succeeded;
        };
        if (!stalls && sim.IsFaultless)
        {
            // Two scheduled checks of one step at a time are two chains of polls, each of which goes on for ever.
            sim.Observe = s => bad.AddRange(s.WaitingSteps.GroupBy(key => key).Where(g => g.Count() > 1 && s.Resent == 0).Select(g => $"{g.Key} is polled twice"));
        }

        await sim.StartReplicaAsync(0, flows[0], recover: false);
        var runId = sim.Trigger(0);

        await InterleaveAsync(sim, flows, runId, stalls);
        for (var v = 0; v < flows.Count - 1; v++)
        {
            sim.StopReplica(v);
        }

        for (var i = 0; i < 4; i++)
        {
            sim.RecoverWithoutRestart(flows.Count - 1, 3);
        }

        if (sim.RunStatus(runId) == "Running")
        {
            bad.Add($"stuck: {Rows(sim, runId)}; queued [{string.Join(", ", sim.QueuedKeys)}]; parked {(await sim.Store.GetBlockedRunsAsync(true, 9)).TotalCount}");
        }
        else
        {
            bad.AddRange(await WrongEndAsync(sim, flows[0], runId, shape));
        }

        bad.AddRange(sim.Executions.Where(e => flows[0].Manifest.Steps.FindStep(e.Key) is null).Select(e => $"{e.Key} ran, which is not in the run's version"));
        bad.AddRange(sim.InputVersions.Where(i => i.Version is not 1L).Select(i => $"{i.Key} ran with the inputs of version {i.Version ?? "?"}"));
        bad.AddRange(sim.Violations.Where(v => !v.Contains(nameof(TimeoutException), StringComparison.Ordinal) && !(stalls && v.Contains("executes twice", StringComparison.Ordinal))));
        return bad;
    }

    private static void ForEachStep(StepCollection steps, Action<StepMetadata> action)
    {
        foreach (var step in steps.Values)
        {
            action(step);
            if (step is LoopStepMetadata loop)
            {
                ForEachStep(loop.Steps, action);
            }
        }
    }
}
