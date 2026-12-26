using System.Reflection;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Hosting.Internal;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// Seeded interleavings in which operators retry failed steps at any moment, the queue is slow, any store or queue call fails now and
/// then (before or after it took effect), steps poll, and two versions may work side by side. Without a restart every run ends, with
/// the status its steps add up to, and no step is left skipped because of a failure that has been retried since.
/// </summary>
/// <remarks>
/// <para>
/// Seeds as in <see cref="EngineInterleavingTests"/>; the regression suite runs all of them. Before 2.1 about 2 % of the runs ended
/// wrong, also when no call failed.
/// </para>
/// <para>
/// Not checked: a step that was sent before the retry still runs, and a retried step may take one more slot of its loop. With two versions
/// only that the run ends. They disagree about which steps are left: one can complete the run while the other sends another step, and a
/// step that only one of them takes for a loop is recorded Skipped for a moment.
/// </para>
/// </remarks>
public sealed class RetryAndFaultFuzzTests
{
    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000cf");

    [Theory]
    [InlineData("top", 1, 0)]
    [InlineData("loop", 1, 0)]
    [InlineData("nested", 1, 0)]
    [InlineData("top", 1, 0.02)]
    [InlineData("top", 2, 0.05)]
    [InlineData("loop", 1, 0.02)]
    [InlineData("loop", 2, 0.05)]
    [InlineData("nested", 1, 0.02)]
    [InlineData("nested", 2, 0.05)]
    public async Task RetriesAndFailingCallsAtAnyMoment_EveryRunEndsAsItsStepsDid(string shape, int versions, double faultRate)
    {
        // Arrange
        const int seeds = 1500;
        var failures = new List<string>();

        // Act
        foreach (var seed in EngineInterleavingTests.Seeds(seeds))
        {
            var problems = await RunAsync(seed, shape, versions, faultRate);
            if (problems.Count > 0)
            {
                failures.Add($"seed {seed}: {string.Join(" | ", problems.Distinct())}");
            }
        }

        // Assert
        EngineInterleavingTests.Report(failures, seeds);
    }

    private static async Task<List<string>> RunAsync(int seed, string shape, int versionCount, double faultRate)
    {
        var sim = new InterleavingSim(seed, faultRate: faultRate > 0 ? faultRate : 1e-9) { OutputsAreRemote = faultRate > 0 && seed % 4 == 0, TraceSuffix = $".{shape}.{versionCount}.{faultRate:0.00}" };
        var random = sim.Random;
        var bad = new List<string>();
        var flows = Versions(random, shape, versionCount);
        var runId = Guid.Empty;
        sim.Outcome = (key, n) =>
        {
            if (versionCount == 1 && sim.Statuses(runId).TryGetValue(key, out var own) && own == StepStatus.Skipped)
            {
                bad.Add($"{key} runs although it is recorded Skipped");
            }

            var hash = ((seed * 7919) + Stable(key)) & 0xFFFFFF;
            return hash % 9 == 1 && n <= 2 ? StepStatus.Pending : hash % 5 < 2 && n <= 1 + (hash % 2) ? StepStatus.Failed : StepStatus.Succeeded;
        };

        await sim.StartReplicaAsync(0, flows[0], recover: false);
        runId = sim.Trigger(0);
        await InterleaveAsync(sim, flows, runId);
        for (var v = 0; v < versionCount - 1; v++)
        {
            sim.StopReplica(v);
        }

        for (var i = 0; i < 4; i++)
        {
            sim.RecoverWithoutRestart(versionCount - 1, 3);
        }

        if (sim.RunStatus(runId) == "Running")
        {
            bad.Add($"stuck: {Rows(sim, runId)}");
        }
        else if (versionCount == 1)
        {
            bad.AddRange(await WrongEndAsync(sim, flows[0], runId, shape));
        }

        // A retry that could not be sent throws to the operator; that is no violation.
        bad.AddRange(sim.Violations.Where(v => !v.Contains(nameof(SimulatedOutage), StringComparison.Ordinal)));
        return bad;
    }

    /// <summary>The versions of one flow, each with a random body.</summary>
    internal static List<IFlowDefinition> Versions(Random random, string shape, int count)
    {
        var limit = random.Next(1, 4);
        var items = random.Next(1, 5);
        var flows = new List<IFlowDefinition>();
        for (var v = 1; v <= count; v++)
        {
            var body = Body(random, ["a", "b", "c", "d", "e"], nested: shape == "nested");
            if (shape != "top")
            {
                var loop = Loop(limit, body);
                loop.ForEach = Enumerable.Range(0, items).Cast<object?>().ToList();
                body = new StepCollection { ["each"] = loop, ["z"] = Work("each") };
            }

            flows.Add(Flow(FlowId, $"{v}", body));
        }

        return flows;
    }

    /// <summary>Runs until nothing is queued, while the other versions are deployed, steps are retried, and time passes.</summary>
    internal static async Task InterleaveAsync(InterleavingSim sim, List<IFlowDefinition> flows, Guid runId, bool stalls = false)
    {
        var random = sim.Random;
        var held = new List<(IStepInstance Step, string MessageId)>();
        var queue = Field<List<(IStepInstance Step, string MessageId)>>(sim, "_queue");
        var deployed = 1;
        var retries = 0;
        for (var i = 0; i < 20_000; i++)
        {
            if (deployed < flows.Count && random.Next(60) == 0)
            {
                await sim.StartReplicaAsync(deployed, flows[deployed], recover: false);
                deployed++;
            }

            if (retries < 12 && random.Next(4) == 0 && RetrySomeStep(sim, flows, random.Next(deployed), runId, queue, held))
            {
                retries++;
            }

            if (random.Next(120) == 0)
            {
                // A minute passes. Workers that are alive renew their leases; then a host sweeps.
                await LetTimePassAsync(sim, flows[random.Next(deployed)], stalls && random.Next(3) == 0);
            }

            var stepped = (held.Count == 0 || random.Next(150) != 0) && sim.Step(workers: 3);
            if (!stepped)
            {
                if (held.Count == 0)
                {
                    break;
                }

                queue.AddRange(held);
                held.Clear();
            }
        }

        for (; deployed < flows.Count; deployed++)
        {
            await sim.StartReplicaAsync(deployed, flows[deployed], recover: false);
        }

        queue.AddRange(held);
    }

    /// <summary>
    /// Retries a failed step, mostly one whose dependents are still queued: the retry then meets what followed from the failure. Often the
    /// queue is slow as well, and those dependents arrive after the retry.
    /// </summary>
    private static bool RetrySomeStep(
        InterleavingSim sim,
        List<IFlowDefinition> flows,
        int replica,
        Guid runId,
        List<(IStepInstance Step, string MessageId)> queue,
        List<(IStepInstance Step, string MessageId)> held)
    {
        var random = sim.Random;
        var steps = flows[sim.Pinning.Enabled ? 0 : replica].Manifest.Steps;
        var queued = sim.QueuedKeys;
        var failed = sim.Statuses(runId)
            .Where(p => p.Value == StepStatus.Failed && steps.FindStep(p.Key) is not null && (random.Next(12) == 0 || queued.Any(q => IsAfter(steps, q, p.Key))))
            .Select(p => p.Key).Order(StringComparer.Ordinal).ToList();
        if (failed.Count == 0)
        {
            return false;
        }

        var key = failed[random.Next(failed.Count)];
        sim.Retry(replica, runId, key);
        if (random.Next(5) > 0)
        {
            held.AddRange(queue.Where(m => IsAfter(steps, m.Step.Key, key)));
            queue.RemoveAll(m => IsAfter(steps, m.Step.Key, key));
        }

        return true;
    }

    internal static string Rows(InterleavingSim sim, Guid runId)
        => string.Join(" ", sim.Statuses(runId).OrderBy(row => row.Key, StringComparer.Ordinal).Select(row => $"{row.Key}={row.Value}"));

    /// <summary>How the end of a run contradicts its own rows.</summary>
    internal static async Task<List<string>> WrongEndAsync(InterleavingSim sim, IFlowDefinition flow, Guid runId, string shape)
    {
        var bad = new List<string>();
        var rows = sim.Statuses(runId);
        if (rows.Values.Any(s => s is StepStatus.Running or StepStatus.Pending))
        {
            bad.Add($"{sim.RunStatus(runId)} while a step is open: {Rows(sim, runId)}");
            return bad;
        }

        var expected = RunTerminationClassifier.ComputeTerminalStatus(flow, rows);
        if (expected != sim.RunStatus(runId))
        {
            bad.Add($"{sim.RunStatus(runId)} instead of {expected}: {Rows(sim, runId)}");
        }

        bad.AddRange(flow.Manifest.Steps.Keys.Where(key => !rows.ContainsKey(key)).Select(key => $"over without {key}"));
        if (shape == "top")
        {
            foreach (var key in rows.Where(r => r.Value == StepStatus.Skipped).Select(r => r.Key))
            {
                var row = await sim.Store.GetStepAsync(runId, key);
                if (row!.ErrorMessage == StepSkipReasons.PrerequisitesUnmet
                    && flow.Manifest.Steps[key].RunAfter.All(a => rows.TryGetValue(a.Key, out var status) && a.Value.AcceptsStatus(status)))
                {
                    bad.Add($"{key} is Skipped although it is due: {Rows(sim, runId)}");
                }
            }
        }

        return bad;
    }

    /// <summary>A private part of the simulation that only this test reaches into.</summary>
    internal static T Field<T>(InterleavingSim sim, string name)
        => (T)typeof(InterleavingSim).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(sim)!;

    /// <summary>A minute and a half goes by, and a host sweeps.</summary>
    /// <param name="sim">The simulation.</param>
    /// <param name="flow">The version of the host that sweeps.</param>
    /// <param name="stalls">Whether every worker stands still meanwhile: it does not renew its leases, and goes on when they are over.</param>
    internal static async Task LetTimePassAsync(InterleavingSim sim, IFlowDefinition flow, bool stalls = false)
    {
        var clock = Field<ManualClock>(sim, "_clock");
        for (var i = 0; i < 2; i++)
        {
            clock.Now += TimeSpan.FromSeconds(45);
            if (!stalls && Field<StepLeaseKeeper?>(sim, "_keeper") is { } keeper)
            {
                await keeper.RenewAsync(sim.Store);
            }
        }

        var registry = new FlowRegistry([flow]);
        var dispatcher = Field<IStepDispatcher>(sim, "_dispatcher");
        var outputs = Field<IOutputsRepository>(sim, "_outputs");
        sim.Start(async () => sim.Resent += await new UnsentDispatchRecoverer(sim.Store, registry, dispatcher, outputs, NullLogger.Instance).RecoverAsync(TimeSpan.FromMinutes(1), CancellationToken.None));
        sim.Start(() => new ExpiredStepLeaseRecoverer(sim.Store, registry, dispatcher, outputs, NullLogger.Instance).RecoverAsync(TimeSpan.FromMinutes(1), CancellationToken.None));
        sim.SweepParks(flow);
    }

    private static bool IsAfter(StepCollection steps, string key, string dependency)
        => key.LastIndexOf('.') == dependency.LastIndexOf('.')
            && steps.FindStep(key) is { } step && step.RunAfter.ContainsKey(dependency[(dependency.LastIndexOf('.') + 1)..])
            && key[..(key.LastIndexOf('.') + 1)] == dependency[..(dependency.LastIndexOf('.') + 1)];

    internal static int Stable(string text) => text.Aggregate(17, (hash, c) => ((hash * 31) + c) & 0xFFFFFF);

    private static StepCollection Body(Random random, string[] names, bool nested)
    {
        var body = new StepCollection();
        for (var i = 0; i < names.Length; i++)
        {
            if (i > 1 && random.Next(4) == 0)
            {
                continue;
            }

            var before = body.Keys.ToArray();
            var after = before.Where(_ => random.Next(2) == 0).ToArray();
            StepMetadata step;
            if (nested && random.Next(4) == 0)
            {
                var loop = Loop(random.Next(1, 3), Body(random, ["x", "y"], nested: false), after);
                loop.ForEach = Enumerable.Range(0, random.Next(1, 4)).Cast<object?>().ToList();
                step = loop;
            }
            else
            {
                step = Work(after);
            }

            foreach (var key in after)
            {
                step.RunAfter[key] = random.Next(6) switch
                {
                    0 or 1 => new RunAfterCondition { Statuses = [StepStatus.Failed] },
                    2 => new RunAfterCondition { Statuses = [StepStatus.Succeeded, StepStatus.Failed, StepStatus.Skipped] },
                    3 => new RunAfterCondition { Statuses = [StepStatus.Succeeded, StepStatus.Failed], When = $"@steps('{key}').status == 'Failed'" },
                    4 => new RunAfterCondition { Statuses = [StepStatus.Skipped, StepStatus.Failed] },
                    _ => new RunAfterCondition { Statuses = [StepStatus.Succeeded] }
                };
            }

            body[names[i]] = step;
        }

        return body;
    }
}
