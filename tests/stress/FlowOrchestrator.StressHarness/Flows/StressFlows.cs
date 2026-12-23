using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.StressHarness.Instrumentation;

namespace FlowOrchestrator.StressHarness.Flows;

/// <summary>
/// The harness's only business handler: records itself in the <see cref="ExecutionLedger"/>,
/// reports its own time to <see cref="HandlerClock"/>, and returns. Everything else a step costs
/// is engine + storage + runtime, which is what the harness measures.
/// </summary>
/// <param name="ledger">The shared execution ledger.</param>
internal sealed class NoOpStepHandler(ExecutionLedger ledger) : IStepHandler
{
    /// <summary>Manifest type name the harness flows use.</summary>
    public const string TypeName = "NoOp";

    /// <inheritdoc/>
    public ValueTask<object?> ExecuteAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step)
    {
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        ledger.Record(context.RunId, step.Key);
        HandlerClock.AddSince(start);
        return ValueTask.FromResult<object?>(null);
    }
}

/// <summary>Builds the manifests the scenarios run. Ids are fixed so reports can name them.</summary>
internal static class StressFlows
{
    /// <summary>Signal name every <c>WaitForSignal</c> step in the harness waits on.</summary>
    public const string SignalName = "go";

    /// <summary>Webhook slug of <see cref="Disconnect"/>.</summary>
    public const string DisconnectWebhookSlug = "stress-disconnect";

    /// <summary>
    /// Linear chain <c>s01 → s02 → … → sNN</c> of <see cref="NoOpStepHandler"/> steps.
    /// </summary>
    /// <param name="steps">Chain length.</param>
    /// <returns>The flow.</returns>
    public static StressFlow Linear(int steps)
    {
        var collection = new StepCollection();
        string? previous = null;
        for (var i = 1; i <= steps; i++)
        {
            var key = $"s{i:00}";
            collection[key] = NoOp(previous);
            previous = key;
        }

        return new StressFlow(new Guid("5f0e0000-0000-4000-8000-000000000001"), "StressLinearFlow", Manual(), collection);
    }

    /// <summary>
    /// <c>prepare → loop(ForEach @triggerBody()?.items; body c0 → c1 → …) → done</c>.
    /// </summary>
    /// <param name="concurrencyLimit">The loop's <c>ConcurrencyLimit</c>.</param>
    /// <param name="bodySteps">Linear body length per iteration.</param>
    /// <returns>The flow; its id encodes the limit so several limits can be registered side by side.</returns>
    public static StressFlow ForEach(int concurrencyLimit, int bodySteps)
    {
        var body = new StepCollection();
        string? previous = null;
        for (var i = 0; i < bodySteps; i++)
        {
            var key = $"c{i}";
            body[key] = NoOp(previous);
            previous = key;
        }

        var steps = new StepCollection
        {
            ["prepare"] = NoOp(null),
            ["loop"] = new LoopStepMetadata
            {
                Type = "ForEach",
                RunAfter = new RunAfterCollection { ["prepare"] = [StepStatus.Succeeded] },
                ForEach = "@triggerBody()?.items",
                ConcurrencyLimit = concurrencyLimit,
                Steps = body,
            },
            ["done"] = NoOp("loop"),
        };

        var id = new Guid($"5f0e0000-0000-4000-8001-{concurrencyLimit:000000000000}");
        return new StressFlow(id, $"StressForEachFlow_L{concurrencyLimit}", Manual(), steps);
    }

    /// <summary><c>start → wait(WaitForSignal "go") → finish</c>.</summary>
    /// <returns>The flow.</returns>
    public static StressFlow Signal() => new(
        new Guid("5f0e0000-0000-4000-8000-000000000003"),
        "StressSignalFlow",
        Manual(),
        WaitChain("start", "finish"));

    /// <summary>
    /// <c>a → wait(WaitForSignal "go") → b</c>, triggerable both manually and through the webhook
    /// <see cref="DisconnectWebhookSlug"/> (no secret, so the harness measures the endpoint, not auth).
    /// </summary>
    /// <returns>The flow.</returns>
    public static StressFlow Disconnect()
    {
        var triggers = Manual();
        triggers["hook"] = new TriggerMetadata
        {
            Type = TriggerType.Webhook,
            Inputs = new Dictionary<string, object?> { ["webhookSlug"] = DisconnectWebhookSlug },
        };
        return new StressFlow(new Guid("5f0e0000-0000-4000-8000-000000000004"), "StressDisconnectFlow", triggers, WaitChain("a", "b"));
    }

    private static StepCollection WaitChain(string first, string last) => new()
    {
        [first] = NoOp(null),
        ["wait"] = new StepMetadata
        {
            Type = WaitForSignalHandler.StepTypeName,
            RunAfter = new RunAfterCollection { [first] = [StepStatus.Succeeded] },
            Inputs = new Dictionary<string, object?>
            {
                ["signalName"] = SignalName,
                // Far beyond any scenario: a timeout firing would be a harness bug, not a result.
                ["timeoutSeconds"] = 6 * 3600,
            },
        },
        [last] = NoOp("wait"),
    };

    private static FlowTriggerCollection Manual() => new()
    {
        ["manual"] = new TriggerMetadata { Type = TriggerType.Manual },
    };

    private static StepMetadata NoOp(string? after) => new()
    {
        Type = NoOpStepHandler.TypeName,
        RunAfter = after is null ? new RunAfterCollection() : new RunAfterCollection { [after] = [StepStatus.Succeeded] },
    };
}

/// <summary>A flow definition built at runtime (the harness parameterises manifests from the command line).</summary>
/// <param name="id">Flow id.</param>
/// <param name="name">Name used in reports.</param>
/// <param name="triggers">Trigger collection.</param>
/// <param name="steps">Step collection.</param>
internal sealed class StressFlow(Guid id, string name, FlowTriggerCollection triggers, StepCollection steps) : IFlowDefinition
{
    /// <inheritdoc/>
    public Guid Id { get; } = id;

    /// <summary>Name used in reports (the engine itself names flows after their CLR type).</summary>
    public string Name { get; } = name;

    /// <inheritdoc/>
    public string Version => "1.0";

    /// <inheritdoc/>
    public FlowManifest Manifest { get; set; } = new() { Triggers = triggers, Steps = steps };
}
