using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.StressHarness.Flows;

namespace FlowOrchestrator.StressHarness.Replicas;

/// <summary>
/// "Real work" handler for the multi-process scenarios: ledger start → sleep 20–<c>maxMs</c> ms →
/// ledger end. The sleep is the window in which a replica kill lands mid-handler.
/// </summary>
/// <param name="ledger">Durable ledger.</param>
internal sealed class WorkStepHandler(DurableLedger ledger) : IStepHandler
{
    /// <summary>Manifest type name.</summary>
    public const string TypeName = "Work";

    /// <summary>Upper bound of the simulated work, in ms.</summary>
    public static int MaxWorkMs { get; set; } = 150;

    /// <inheritdoc/>
    public async ValueTask<object?> ExecuteAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step)
    {
        await ledger.StartAsync(context.RunId, step.Key, context.JobId).ConfigureAwait(false);
        await Task.Delay(Random.Shared.Next(20, Math.Max(21, MaxWorkMs))).ConfigureAwait(false);
        await ledger.EndAsync(context.RunId, step.Key, "Succeeded").ConfigureAwait(false);
        return null;
    }
}

/// <summary>Returns <c>Pending</c> twice, then succeeds — exercises the poll / reschedule path across replicas.</summary>
/// <param name="ledger">Durable ledger (its start count is the poll counter, so it survives replicas).</param>
internal sealed class PollTwiceStepHandler(DurableLedger ledger) : IStepHandler
{
    /// <summary>Manifest type name.</summary>
    public const string TypeName = "PollTwice";

    /// <summary>Polls that return Pending before the step succeeds.</summary>
    public const int PendingPolls = 2;

    /// <inheritdoc/>
    public async ValueTask<object?> ExecuteAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step)
    {
        var attempt = await ledger.StartAsync(context.RunId, step.Key, context.JobId).ConfigureAwait(false);
        if (attempt <= PendingPolls)
        {
            await ledger.EndAsync(context.RunId, step.Key, "Pending").ConfigureAwait(false);
            return new StepResult { Key = step.Key, Status = StepStatus.Pending, DelayNextStep = TimeSpan.FromMilliseconds(300) };
        }

        await ledger.EndAsync(context.RunId, step.Key, "Succeeded").ConfigureAwait(false);
        return null;
    }
}

/// <summary>Fails its first execution when the trigger body says <c>"flaky": true</c>; the coordinator then retries it through the dashboard API.</summary>
/// <param name="ledger">Durable ledger.</param>
internal sealed class FlakyStepHandler(DurableLedger ledger) : IStepHandler
{
    /// <summary>Manifest type name.</summary>
    public const string TypeName = "Flaky";

    /// <summary>Why the first execution fails.</summary>
    public const string Reason = "harness: first attempt of a flaky step fails";

    /// <inheritdoc/>
    public async ValueTask<object?> ExecuteAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step)
    {
        var attempt = await ledger.StartAsync(context.RunId, step.Key, context.JobId).ConfigureAwait(false);
        var flaky = context.TriggerData is JsonElement { ValueKind: JsonValueKind.Object } body
            && body.TryGetProperty("flaky", out var f) && f.ValueKind == JsonValueKind.True;
        if (flaky && attempt == 1)
        {
            await ledger.EndAsync(context.RunId, step.Key, "Failed").ConfigureAwait(false);
            return new StepResult { Key = step.Key, Status = StepStatus.Failed, FailedReason = Reason };
        }

        await ledger.EndAsync(context.RunId, step.Key, "Succeeded").ConfigureAwait(false);
        return null;
    }
}

/// <summary>Works for 20–150 ms without touching the database, so an outage hits the library and not the handler.</summary>
internal sealed class PauseStepHandler : IStepHandler
{
    /// <summary>Manifest type name.</summary>
    public const string TypeName = "Pause";

    /// <inheritdoc/>
    public async ValueTask<object?> ExecuteAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step)
    {
        await Task.Delay(Random.Shared.Next(20, 150)).ConfigureAwait(false);
        return null;
    }
}

/// <summary>Flow definitions hosted by worker replicas.</summary>
internal static class WorkerFlows
{
    /// <summary>Items in the mixed flow's ForEach.</summary>
    public const int MixedLoopItems = 3;

    /// <summary><c>w1 → w2 → w3 → w4 → w5</c>, all <see cref="WorkStepHandler"/>.</summary>
    /// <returns>The flow.</returns>
    public static StressFlow Crash()
    {
        var steps = new StepCollection();
        string? previous = null;
        for (var i = 1; i <= 5; i++)
        {
            var key = $"w{i}";
            steps[key] = Step(WorkStepHandler.TypeName, previous is null ? [] : [previous]);
            previous = key;
        }

        return new StressFlow(new Guid("5f0e0000-0000-4000-8002-000000000001"), "StressCrashFlow", Manual(), steps);
    }

    /// <summary>
    /// <c>start → (a ∥ b) → loop(ForEach items, limit 2){ c0 → poll(PollTwice) } → wait(WaitForSignal) → f(Flaky) → end</c>.
    /// </summary>
    /// <returns>The flow.</returns>
    public static StressFlow Mixed()
    {
        var steps = new StepCollection
        {
            ["start"] = Step(WorkStepHandler.TypeName, []),
            ["a"] = Step(WorkStepHandler.TypeName, ["start"]),
            ["b"] = Step(WorkStepHandler.TypeName, ["start"]),
            ["loop"] = new LoopStepMetadata
            {
                Type = "ForEach",
                RunAfter = new RunAfterCollection { ["a"] = [StepStatus.Succeeded], ["b"] = [StepStatus.Succeeded] },
                ForEach = "@triggerBody()?.items",
                ConcurrencyLimit = 2,
                Steps = new StepCollection
                {
                    ["c0"] = Step(WorkStepHandler.TypeName, []),
                    ["poll"] = Step(PollTwiceStepHandler.TypeName, ["c0"]),
                },
            },
            ["wait"] = new StepMetadata
            {
                Type = WaitForSignalHandler.StepTypeName,
                RunAfter = new RunAfterCollection { ["loop"] = [StepStatus.Succeeded] },
                Inputs = new Dictionary<string, object?> { ["signalName"] = StressFlows.SignalName, ["timeoutSeconds"] = 6 * 3600 },
            },
            ["f"] = Step(FlakyStepHandler.TypeName, ["wait"]),
            ["end"] = Step(WorkStepHandler.TypeName, ["f"]),
        };
        return new StressFlow(new Guid("5f0e0000-0000-4000-8002-000000000002"), "StressMixedFlow", Manual(), steps);
    }

    /// <summary>
    /// <c>start → (a ∥ b) → each(ForEach 6, limit 2){ x → (y ∥ z) } → end</c>, all <see cref="PauseStepHandler"/>: enough
    /// dispatches, joins and loop admissions for an outage to land in every kind of continuation.
    /// </summary>
    /// <returns>The flow.</returns>
    public static StressFlow Outage() => new(
        new Guid("5f0e0000-0000-4000-8005-000000000001"), "StressOutageFlow", Manual(), new StepCollection
        {
            ["start"] = Step(PauseStepHandler.TypeName, []),
            ["a"] = Step(PauseStepHandler.TypeName, ["start"]),
            ["b"] = Step(PauseStepHandler.TypeName, ["start"]),
            ["each"] = new LoopStepMetadata
            {
                Type = "ForEach",
                RunAfter = new RunAfterCollection { ["a"] = [StepStatus.Succeeded], ["b"] = [StepStatus.Succeeded] },
                ForEach = Enumerable.Range(0, 6).Cast<object?>().ToList(),
                ConcurrencyLimit = 2,
                Steps = new StepCollection
                {
                    ["x"] = Step(PauseStepHandler.TypeName, []),
                    ["y"] = Step(PauseStepHandler.TypeName, ["x"]),
                    ["z"] = Step(PauseStepHandler.TypeName, ["x"]),
                },
            },
            ["end"] = Step(PauseStepHandler.TypeName, ["each"]),
        });

    /// <summary><c>start → wait(WaitForSignal, no timeout) → finish</c>: a run whose signal has come and that nobody wakes sleeps for a day.</summary>
    /// <returns>The flow.</returns>
    public static StressFlow OutageSignal() => new(
        new Guid("5f0e0000-0000-4000-8005-000000000003"), "StressOutageSignalFlow", Manual(), new StepCollection
        {
            ["start"] = Step(PauseStepHandler.TypeName, []),
            ["wait"] = new StepMetadata
            {
                Type = WaitForSignalHandler.StepTypeName,
                RunAfter = new RunAfterCollection { ["start"] = [StepStatus.Succeeded] },
                Inputs = new Dictionary<string, object?> { ["signalName"] = StressFlows.SignalName },
            },
            ["finish"] = Step(PauseStepHandler.TypeName, ["wait"]),
        });

    /// <summary>One <see cref="PauseStepHandler"/> step on a once-a-minute cron.</summary>
    /// <returns>The flow.</returns>
    public static StressFlow OutageCron() => new(
        new Guid("5f0e0000-0000-4000-8005-000000000002"), "StressOutageCronFlow", Cron().Manifest.Triggers, new StepCollection { ["tick_work"] = Step(PauseStepHandler.TypeName, []) });

    /// <summary>One <see cref="WorkStepHandler"/> step on a once-a-minute cron.</summary>
    /// <returns>The flow.</returns>
    public static StressFlow Cron()
    {
        var triggers = new FlowTriggerCollection
        {
            ["tick"] = new TriggerMetadata
            {
                Type = TriggerType.Cron,
                Inputs = new Dictionary<string, object?> { ["cronExpression"] = "* * * * *" },
            },
        };
        return new StressFlow(new Guid("5f0e0000-0000-4000-8002-000000000003"), "StressCronFlow", triggers,
            new StepCollection { ["tick_work"] = Step(WorkStepHandler.TypeName, []) });
    }

    /// <summary>Seconds of <c>timeoutSeconds</c> on the long-wait timeout flow's wait step.</summary>
    public const int LongWaitTimeoutSeconds = 60;

    /// <summary>Items of the loop in the <c>loop-body-*</c> variants.</summary>
    public const int LoopBodyItems = 100;

    /// <summary>Deploy-mid-run variants, in report order.</summary>
    public static readonly string[] DeployVariants = ["append", "insert-middle", "rename", "remove", "new-runafter", "new-entry", "loop-remove", "loop-rename", "loop-replace", "wait-remove", "loop-body-entry", "loop-body-append", "handler-removed"];

    /// <summary>Step type of <c>s3</c> in v1 of <c>handler-removed</c>; it does the same work as <see cref="WorkStepHandler"/>.</summary>
    public const string RetiredTypeName = "Retired";

    /// <summary>The deploy that has no handler for <see cref="RetiredTypeName"/>. The one after it has the same manifests and the handler again.</summary>
    public const int VersionWithoutRetiredHandler = 2;

    /// <summary>Flows for a <c>--worker-flows</c> value at manifest generation <paramref name="version"/>.</summary>
    /// <param name="set"><c>crash</c>, <c>mixed</c>, <c>cron</c>, <c>outage</c>, <c>longwait</c> or <c>deploy</c>.</param>
    /// <param name="version">1 = original manifest, 2 and later = the "deployed" change.</param>
    /// <returns>The flows.</returns>
    public static IReadOnlyList<StressFlow> For(string set, int version = 1) => set switch
    {
        "crash" => [Crash()],
        "mixed" => [Mixed(), Cron()],
        "cron" => [Cron()],
        "outage" => [Outage(), OutageCron(), OutageSignal()],
        "longwait" => [LongWaitIndefinite(version), LongWaitTimeout(version)],
        "deploy" => DeployVariants.Select((v, i) => Deploy(v, i, version)).ToList(),
        "all" => [Crash(), Mixed(), Cron(), Outage(), OutageCron(), OutageSignal(), LongWaitIndefinite(version), LongWaitTimeout(version), .. DeployVariants.Select((v, i) => Deploy(v, i, version))],
        _ => throw new ArgumentException($"Unknown worker flow set '{set}'."),
    };

    /// <summary>
    /// <c>start → wait(WaitForSignal, no timeout) → finish</c>. v2 is a compatible deploy: <c>finish</c>
    /// gets different inputs and an independent <c>post</c> step is appended after it.
    /// </summary>
    /// <param name="version">Manifest generation.</param>
    /// <returns>The flow.</returns>
    public static StressFlow LongWaitIndefinite(int version) => new(
        new Guid("5f0e0000-0000-4000-8003-000000000001"), "StressLongWaitFlow", Manual(), LongWaitSteps(version, timeoutSeconds: null));

    /// <summary>Same shape as <see cref="LongWaitIndefinite"/>, but the wait times out after <see cref="LongWaitTimeoutSeconds"/>.</summary>
    /// <param name="version">Manifest generation.</param>
    /// <returns>The flow.</returns>
    public static StressFlow LongWaitTimeout(int version) => new(
        new Guid("5f0e0000-0000-4000-8003-000000000002"), "StressLongWaitTimeoutFlow", Manual(), LongWaitSteps(version, LongWaitTimeoutSeconds));

    /// <summary>
    /// Deploy-mid-run variant. v1 is always <c>s1 → wait → s3 → s4</c>; v2 applies one manifest change
    /// to it (see <see cref="DeployVariants"/>) while runs are parked at <c>wait</c>.
    /// </summary>
    /// <param name="variant">Variant name.</param>
    /// <param name="index">Variant index (encoded in the flow id).</param>
    /// <param name="version">Manifest generation.</param>
    /// <returns>The flow.</returns>
    public static StressFlow Deploy(string variant, int index, int version)
    {
        var steps = new StepCollection
        {
            ["s1"] = Step(WorkStepHandler.TypeName, []),
            ["wait"] = new StepMetadata
            {
                Type = WaitForSignalHandler.StepTypeName,
                RunAfter = new RunAfterCollection { ["s1"] = [StepStatus.Succeeded] },
                Inputs = new Dictionary<string, object?> { ["signalName"] = StressFlows.SignalName, ["timeoutSeconds"] = 6 * 3600 },
            },
            ["s3"] = Step(WorkStepHandler.TypeName, ["wait"]),
            ["s4"] = Step(WorkStepHandler.TypeName, ["s3"]),
        };

        if (variant.StartsWith("loop-", StringComparison.Ordinal))
        {
            // v1: s1 -> each(3 items, one at a time){ wait -> body } -> s4; the run is parked inside iteration 0.
            StepCollection Body() => new()
            {
                ["wait"] = new StepMetadata
                {
                    Type = WaitForSignalHandler.StepTypeName,
                    Inputs = new Dictionary<string, object?> { ["signalName"] = StressFlows.SignalName, ["timeoutSeconds"] = 6 * 3600 },
                },
                ["body"] = Step(WorkStepHandler.TypeName, ["wait"]),
            };
            LoopStepMetadata Each() => new()
            {
                Type = "ForEach",
                ForEach = new List<object?> { 1L, 2L, 3L },
                ConcurrencyLimit = 1,
                RunAfter = new RunAfterCollection { ["s1"] = [StepStatus.Succeeded] },
                Steps = Body(),
            };
            steps = new StepCollection { ["s1"] = Step(WorkStepHandler.TypeName, []) };
            if (variant.StartsWith("loop-body-", StringComparison.Ordinal))
            {
                // A long loop that is still running across the whole deploy; v2 adds a body step.
                var busy = Each();
                busy.ForEach = Enumerable.Range(0, LoopBodyItems).Cast<object?>().ToList();
                busy.ConcurrencyLimit = 2;
                busy.Steps = new StepCollection { ["a"] = Step(WorkStepHandler.TypeName, []), ["b"] = Step(WorkStepHandler.TypeName, ["a"]) };
                if (version >= 2) { busy.Steps["n"] = Step(WorkStepHandler.TypeName, variant == "loop-body-entry" ? [] : ["b"]); }
                steps["each"] = busy;
                steps["s4"] = Step(WorkStepHandler.TypeName, ["each"]);
            }
            else if (version < 2) { steps["each"] = Each(); steps["s4"] = Step(WorkStepHandler.TypeName, ["each"]); }
            else if (variant == "loop-remove") { steps["s4"] = Step(WorkStepHandler.TypeName, ["s1"]); }
            else if (variant == "loop-rename")
            {
                var renamed = Each();
                renamed.Steps = new StepCollection { ["body"] = Step(WorkStepHandler.TypeName, []) };
                steps["each2"] = renamed;
                steps["s4"] = Step(WorkStepHandler.TypeName, ["each2"]);
            }
            else { steps["each"] = Step(WorkStepHandler.TypeName, ["s1"]); steps["s4"] = Step(WorkStepHandler.TypeName, ["s1"]); }
        }
        else if (variant == "handler-removed")
        {
            steps["s3"] = Step(version >= 2 ? WorkStepHandler.TypeName : RetiredTypeName, ["wait"]);
        }
        else if (version >= 2)
        {
            switch (variant)
            {
                case "wait-remove":
                    steps.Remove("wait");
                    steps["s3"] = Step(WorkStepHandler.TypeName, ["s1"]);
                    break;
                case "append":
                    steps["s5"] = Step(WorkStepHandler.TypeName, ["s4"]);
                    break;
                case "insert-middle":
                    steps["mid"] = Step(WorkStepHandler.TypeName, ["wait"]);
                    steps["s3"] = Step(WorkStepHandler.TypeName, ["mid"]);
                    break;
                case "rename":
                    steps.Remove("s3");
                    steps["s3b"] = Step(WorkStepHandler.TypeName, ["wait"]);
                    steps["s4"] = Step(WorkStepHandler.TypeName, ["s3b"]);
                    break;
                case "remove":
                    steps.Remove("s3");
                    steps["s4"] = Step(WorkStepHandler.TypeName, ["wait"]);
                    break;
                case "new-runafter":
                    steps["side"] = Step(WorkStepHandler.TypeName, ["s1"]);
                    steps["s4"] = Step(WorkStepHandler.TypeName, ["s3", "side"]);
                    break;
                case "new-entry":
                    steps["e0"] = Step(WorkStepHandler.TypeName, []);
                    break;
                default:
                    throw new ArgumentException($"Unknown deploy variant '{variant}'.");
            }
        }

        return new StressFlow(new Guid($"5f0e0000-0000-4000-8004-{index:000000000000}"), $"StressDeploy_{variant}", Manual(), steps);
    }

    private static StepCollection LongWaitSteps(int version, int? timeoutSeconds)
    {
        var waitInputs = new Dictionary<string, object?> { ["signalName"] = StressFlows.SignalName };
        if (timeoutSeconds is { } t)
        {
            waitInputs["timeoutSeconds"] = t;
        }

        var steps = new StepCollection
        {
            ["start"] = Step(WorkStepHandler.TypeName, []),
            ["wait"] = new StepMetadata
            {
                Type = WaitForSignalHandler.StepTypeName,
                RunAfter = new RunAfterCollection { ["start"] = [StepStatus.Succeeded] },
                Inputs = waitInputs,
            },
            ["finish"] = new StepMetadata
            {
                Type = WorkStepHandler.TypeName,
                RunAfter = new RunAfterCollection { ["wait"] = [StepStatus.Succeeded] },
                Inputs = new Dictionary<string, object?> { ["note"] = version >= 2 ? "deployed-v2" : "v1" },
            },
        };

        if (version >= 2)
        {
            steps["post"] = Step(WorkStepHandler.TypeName, ["finish"]);
        }

        return steps;
    }

    private static FlowTriggerCollection Manual() => new() { ["manual"] = new TriggerMetadata { Type = TriggerType.Manual } };

    private static StepMetadata Step(string type, string[] after)
    {
        var runAfter = new RunAfterCollection();
        foreach (var a in after)
        {
            runAfter[a] = [StepStatus.Succeeded];
        }

        return new StepMetadata { Type = type, RunAfter = runAfter };
    }
}
