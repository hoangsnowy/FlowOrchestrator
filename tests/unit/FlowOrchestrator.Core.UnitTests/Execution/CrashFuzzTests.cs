using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using static FlowOrchestrator.Core.Tests.Execution.RetryAndFaultFuzzTests;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// Random runs in which everything can happen: processes are killed at any store call, messages are delivered again long after they were handled, workers stall for longer than their lease,
/// calls fail, an operator retries, cancels and unpins, a manifest version disappears for a while, and a host ignores pins. Once things have calmed down, the run must have ended as it
/// would have without all that.
/// </summary>
/// <remarks>Reproduce a seed as described on <see cref="EngineInterleavingTests"/>.</remarks>
public sealed class CrashFuzzTests
{
    private const int Seeds = 1000;

    /// <summary>What can happen in a run besides interleaving and an operator who retries failed steps.</summary>
    [Flags]
    public enum Trouble
    {
        /// <summary>Nothing else.</summary>
        None = 0,

        /// <summary>Two of a hundred calls fail, half of them after they took effect.</summary>
        Faults = 1,

        /// <summary>Workers are held up for longer than their lease lasts.</summary>
        Stalls = 2,

        /// <summary>Old messages are delivered again.</summary>
        Duplicates = 4,

        /// <summary>All processes are killed, up to three times.</summary>
        Kills = 8,

        /// <summary>The run is unpinned at some point.</summary>
        Unpin = 16,

        /// <summary>The run is cancelled at some point.</summary>
        Cancel = 32,

        /// <summary>The run's manifest version cannot be read for a while.</summary>
        VersionGone = 64,

        /// <summary>One of the hosts ignores pins.</summary>
        IgnoresPins = 128,

        /// <summary>Later hosts have other manifests.</summary>
        Deploys = 256,

        /// <summary>Steps run without leases.</summary>
        NoLeases = 512,

        /// <summary>One process with its queue in memory, on a durable store.</summary>
        InProcess = 1024,

        /// <summary>The flow is not pinned.</summary>
        NotPinned = 2048,

        /// <summary>Some steps wait for a signal, without a timeout, and signals are sent all the time. Only they wake such a step.</summary>
        Signals = 4096
    }

    public static TheoryData<string, Trouble> Cases()
    {
        Trouble[] troubles =
        [
            Trouble.Unpin | Trouble.Duplicates,
            Trouble.Unpin | Trouble.Duplicates | Trouble.Stalls,
            Trouble.Cancel | Trouble.VersionGone | Trouble.Duplicates,
            Trouble.VersionGone | Trouble.Faults,
            Trouble.Kills,
            Trouble.Kills | Trouble.Stalls | Trouble.Duplicates | Trouble.Unpin | Trouble.VersionGone,
            Trouble.Kills | Trouble.Faults | Trouble.Stalls | Trouble.Duplicates | Trouble.Unpin | Trouble.Cancel | Trouble.VersionGone,
            Trouble.Kills | Trouble.Faults | Trouble.Stalls | Trouble.Duplicates | Trouble.VersionGone | Trouble.Deploys,
            Trouble.IgnoresPins | Trouble.Unpin | Trouble.Duplicates,
            Trouble.NoLeases | Trouble.Unpin | Trouble.VersionGone | Trouble.Duplicates,
            Trouble.NotPinned | Trouble.Kills,
            Trouble.NotPinned | Trouble.Kills | Trouble.Faults | Trouble.Stalls | Trouble.Duplicates | Trouble.Cancel,
            Trouble.InProcess | Trouble.Kills | Trouble.Deploys,
            Trouble.InProcess | Trouble.Kills | Trouble.Unpin,
            Trouble.InProcess | Trouble.Kills | Trouble.Cancel,
            Trouble.InProcess | Trouble.Kills | Trouble.NotPinned,
            Trouble.InProcess | Trouble.Kills | Trouble.NotPinned | Trouble.Faults,
            Trouble.Signals | Trouble.NotPinned,
            Trouble.Signals | Trouble.NotPinned | Trouble.Faults,
            Trouble.Signals | Trouble.NotPinned | Trouble.Kills,
            Trouble.Signals | Trouble.NotPinned | Trouble.NoLeases | Trouble.Duplicates,
            Trouble.Signals | Trouble.Kills | Trouble.Faults | Trouble.Stalls | Trouble.Duplicates | Trouble.Unpin | Trouble.Cancel | Trouble.VersionGone,
            Trouble.Signals | Trouble.InProcess | Trouble.Kills | Trouble.NotPinned | Trouble.Faults
        ];
        var data = new TheoryData<string, Trouble>();
        foreach (var shape in new[] { "top", "loop", "nested" })
        {
            foreach (var trouble in troubles)
            {
                data.Add(shape, trouble);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task WhateverHappens_TheRunEndsAsItShould(string shape, Trouble trouble)
    {
        // Arrange
        var failures = new List<string>();
        var seeds = EngineInterleavingTests.Seeds(Seeds);

        // Act
        foreach (var seed in seeds)
        {
            var problems = await RunAsync(seed, shape, trouble);
            if (problems.Count > 0)
            {
                failures.Add($"seed {seed}: {string.Join(" | ", problems.Distinct().Take(4))}");
            }
        }

        // Assert
        EngineInterleavingTests.Report(failures, Seeds);
    }

    private static async Task<List<string>> RunAsync(int seed, string shape, Trouble trouble)
    {
        bool Has(Trouble one) => trouble.HasFlag(one);
        var isPinned = !Has(Trouble.NotPinned);
        var isInProcess = Has(Trouble.InProcess);
        var sim = new InterleavingSim(seed, faultRate: Has(Trouble.NoLeases) ? 0 : Has(Trouble.Faults) ? 0.02 : 1e-9)
        {
            TraceSuffix = $".crash.{shape}.{(int)trouble}",
            Pinning = new ManifestPinningOptions { Enabled = isPinned }.PinAll(),
            OutputsAreRemote = true,
            LosesQueue = isInProcess,
            SignalsAreRemote = true,
            SignalTimeoutSeconds = null,
            HoldsLateMessages = true
        };
        var random = sim.Random;
        var flows = Arrange(sim, random, shape, trouble);
        var bad = new List<string>();
        sim.Outcome = (key, attempt) =>
        {
            var hash = ((seed * 7919) + Stable(key)) & 0xFFFFFF;
            return hash % 9 == 1 && attempt <= 2 ? StepStatus.Pending : hash % 5 < 2 && attempt <= 1 + (hash % 2) ? StepStatus.Failed : StepStatus.Succeeded;
        };
        await sim.StartReplicaAsync(0, flows[0], recover: false);
        var runId = sim.Trigger(0);
        var operations = new Operator(sim, flows, runId, trouble);
        for (var i = 0; i < 20_000; i++)
        {
            await operations.ActAsync();
            if (!sim.Step(workers: 3))
            {
                break;
            }
        }

        await operations.CalmDownAsync();
        Recover();
        if (Has(Trouble.Signals))
        {
            foreach (var (key, status) in sim.Statuses(runId).Where(p => p.Value is StepStatus.Running or StepStatus.Pending).ToList())
            {
                if (sim.RunStatus(runId) == "Running" && await sim.Signals.GetWaiterAsync(runId, key) is { DeliveredAt: not null })
                {
                    bad.Add($"{key} is {status} although its signal has come: {Rows(sim, runId)}");
                }
            }

            // One signal after the other for the steps that still wait, or begin to. A nested loop can have a hundred of them.
            for (var i = 0; i < 200 && sim.RunStatus(runId) == "Running"; i++)
            {
                sim.Signal(2, runId);
                sim.Drain(3);
            }

            Recover();
        }

        void Recover()
        {
            for (var i = 0; i < 5; i++)
            {
                sim.RecoverWithoutRestart(2, 3);
                if (operations.IsCancelled)
                {
                    sim.Sweep(2);
                }
            }
        }

        if (sim.RunStatus(runId) == "Running")
        {
            bad.Add($"stuck: {Rows(sim, runId)}; queued [{string.Join(", ", sim.QueuedKeys)}]; parked {(await sim.Store.GetBlockedRunsAsync(true, 9)).TotalCount}; "
                + $"ledger [{string.Join(" ", await sim.Store.GetDispatchedStepKeysAsync(runId))}]; claims [{string.Join(" ", await sim.Store.GetClaimedStepKeysAsync(runId))}]");
        }
        else if (!operations.IsCancelled && !(Has(Trouble.Deploys) && Has(Trouble.Unpin)))
        {
            // When a killed worker had claimed a step that is ruled out by now, startup recovery ends the run without a row for it, or with its outcome still to come:
            // an error branch that was sent before the failed step was retried can still run.
            var rows = sim.Statuses(runId);
            var ruledOut = flows[0].Manifest.Steps
                .Where(s => !rows.ContainsKey(s.Key) && s.Value.RunAfter.Any(a => !rows.TryGetValue(a.Key, out var status) || !a.Value.AcceptsStatus(status)))
                .Select(s => $"over without {s.Key}").ToHashSet();
            var ranLate = flows[0].Manifest.Steps.Any(s => rows.TryGetValue(s.Key, out var own) && own != StepStatus.Skipped
                && s.Value.RunAfter.Any(a => rows.TryGetValue(a.Key, out var status) && !a.Value.AcceptsStatus(status)));
            bad.AddRange((await WrongEndAsync(sim, flows[0], runId, shape)).Where(problem
                => !Has(Trouble.Kills) || !(ruledOut.Contains(problem) || (ranLate && problem.Contains(" instead of ", StringComparison.Ordinal)))));
        }

        if (isPinned && !Has(Trouble.IgnoresPins))
        {
            // An unpinned run without deploys has the inputs of the flow object, where the 1 is an int.
            var other = Has(Trouble.Deploys) && Has(Trouble.Unpin) ? [1L, 2, 3] : new object[] { 1L, 1 };
            bad.AddRange(sim.InputVersions.Where(i => !other.Contains(i.Version)).Select(i => $"{i.Key} ran with the inputs of version {i.Version ?? "?"}"));
        }

        // A killed or stalled worker may have executed its step already, and another one executes it again.
        var mayRepeat = Has(Trouble.Kills) || Has(Trouble.Stalls);
        bad.AddRange(sim.Violations.Where(v => !v.Contains(nameof(TimeoutException), StringComparison.Ordinal) && !(mayRepeat && v.Contains("executes twice", StringComparison.Ordinal))));
        return bad;
    }

    /// <summary>The flow of each host. Without deploys they have the same steps; hosts 0 and 1 may lack a handler that host 2 has.</summary>
    private static List<IFlowDefinition> Arrange(InterleavingSim sim, Random random, string shape, Trouble trouble)
    {
        var isDeployed = trouble.HasFlag(Trouble.Deploys);
        var flows = Versions(random, shape, isDeployed ? 3 : 1);
        for (var v = 0; v < flows.Count; v++)
        {
            ForEachStep(flows[v].Manifest.Steps, step => step.Inputs["v"] = v + 1);
        }

        if (!trouble.HasFlag(Trouble.NotPinned))
        {
            // One draw for each step of the first version, whatever the later ones have.
            ForEachStep(flows[0].Manifest.Steps, step => step.Type = step.Type == "Work" && random.Next(2) == 0 ? "Extra" : step.Type);
            sim.MissingTypes[trouble.HasFlag(Trouble.InProcess) ? 0 : random.Next(2)] = ["Extra"];
        }

        if (trouble.HasFlag(Trouble.IgnoresPins))
        {
            sim.PinningOf[1] = new ManifestPinningOptions();
        }

        if (trouble.HasFlag(Trouble.Signals))
        {
            ForEachStep(flows[0].Manifest.Steps, step => step.Type = step.Type == "Work" && random.Next(3) == 0 ? WaitForSignalHandler.StepTypeName : step.Type);
        }

        while (flows.Count < 3)
        {
            flows.Add(ManifestDeployHarness.Flow(flows[0].Id, flows[0].Version, flows[0].Manifest.Steps));
        }

        return flows;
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

    /// <summary>What happens to the run between two steps of the simulation.</summary>
    private sealed class Operator(InterleavingSim sim, List<IFlowDefinition> flows, Guid runId, Trouble trouble)
    {
        private readonly Random _random = sim.Random;
        private readonly bool _isInProcess = trouble.HasFlag(Trouble.InProcess);
        private int _current;
        private int _deployed = 1;
        private int _duplicates;
        private int _signals;
        private int _kills;
        private int _retries;
        private bool _isUnpinned;
        private FlowManifestVersion? _gone;

        public bool IsCancelled { get; private set; }

        private bool Now(Trouble kind, int oneIn) => trouble.HasFlag(kind) && _random.Next(oneIn) == 0;

        private int AnyHost => _isInProcess ? _current : _random.Next(_deployed);

        public async Task ActAsync()
        {
            if (!_isInProcess && _deployed < flows.Count && _random.Next(60) == 0)
            {
                await DeployNextAsync();
            }

            if (Now(Trouble.Unpin, 100) && !_isUnpinned && (await sim.Store.GetRunPinAsync(runId)).ManifestHash is { } hash)
            {
                _isUnpinned = await sim.Store.TryUnpinRunAsync(runId, hash) == UnpinRunResult.Unpinned;
            }

            if (Now(Trouble.Cancel, 100) && !IsCancelled)
            {
                IsCancelled = await sim.Store.RequestCancelAsync(runId, "test");
            }

            if (Now(Trouble.VersionGone, 60))
            {
                await LoseOrRestoreVersionAsync();
            }

            if (Now(Trouble.Signals, 20) && _signals++ < 25)
            {
                sim.Signal(AnyHost, runId);
            }

            if (Now(Trouble.Duplicates, 25) && _duplicates++ < 15)
            {
                sim.DeliverAnyMessageAgain();
            }

            if (Now(Trouble.Kills, 80) && _kills++ < 3)
            {
                sim.KillAll();
                if (_isInProcess)
                {
                    sim.StopReplica(_current);
                    _current = Math.Min(2, _current + 1);
                    await sim.StartReplicaAsync(_current, flows[_current], recover: true);
                }
            }

            if (_retries < 12 && _random.Next(6) == 0
                && sim.Statuses(runId).Where(p => p.Value == StepStatus.Failed).Select(p => p.Key).Order(StringComparer.Ordinal).ToList() is { Count: > 0 } failed)
            {
                _retries++;
                sim.Retry(AnyHost, runId, failed[_random.Next(failed.Count)]);
            }

            if (_random.Next(120) == 0)
            {
                await LetTimePassAsync(sim, flows[AnyHost], trouble.HasFlag(Trouble.Stalls) && _random.Next(3) == 0);
            }

            if (IsCancelled && _random.Next(60) == 0)
            {
                sim.Sweep(AnyHost);
            }
        }

        /// <summary>Only the last host is left, and it has everything.</summary>
        public async Task CalmDownAsync()
        {
            if (_gone is not null)
            {
                await LoseOrRestoreVersionAsync();
            }

            if (_isInProcess)
            {
                await sim.StartReplicaAsync(2, flows[2], recover: false);
            }

            while (!_isInProcess && _deployed < flows.Count)
            {
                await DeployNextAsync();
            }

            sim.StopReplica(0);
            sim.StopReplica(1);
        }

        private async Task DeployNextAsync()
        {
            await sim.StartReplicaAsync(_deployed, flows[_deployed], recover: false);
            _deployed++;
        }

        private async Task LoseOrRestoreVersionAsync()
        {
            if (_gone is { } lost)
            {
                ParkedStepTests.ReplaceVersion(sim.Store, lost, lost);
                _gone = null;
                return;
            }

            if ((await sim.Store.GetRunPinAsync(runId)).ManifestHash is { } hash && (_gone = await sim.Store.GetVersionAsync(flows[0].Id, hash)) is { } stored)
            {
                ParkedStepTests.ReplaceVersion(sim.Store, stored, null);
                sim.ForgetVersions();
            }
        }
    }
}
