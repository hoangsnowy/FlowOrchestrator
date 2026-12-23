using FlowOrchestrator.Core.Abstractions;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>What a delivery costs that finds its step finished, when such deliveries are part of normal operation.</summary>
public sealed class LateDuplicateCostTests
{
    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000bd");

    /// <summary>
    /// A step that waits for a signal leaves its timeout message in the queue. The signal wakes the step with another message,
    /// so every signalled iteration gets one delivery more, when the timeout is over, without any failure.
    /// </summary>
    [Fact]
    public async Task TimeoutMessagesOfSignalledIterations_CostPerMessageDoesNotGrowWithTheLoop()
    {
        // Arrange - store calls plus status rows read
        async Task<double> CostPerMessageAsync(int items)
        {
            var sim = new InterleavingSim(seed: 0, yieldInStores: false, faultRate: 1e-9) { Outcome = (key, number) => key.StartsWith("each.", StringComparison.Ordinal) && number == 1 ? StepStatus.Pending : StepStatus.Succeeded };
            var loop = Loop(int.MaxValue, new StepCollection { ["wait"] = Gate(), ["use"] = Work("wait") }, "s1");
            loop.ForEach = Enumerable.Range(0, items).Cast<object?>().ToList();
            await sim.StartReplicaAsync(0, Flow(FlowId, "1", new StepCollection { ["s1"] = Work(), ["each"] = loop, ["s4"] = Work("each") }), recover: false);
            var runId = sim.Trigger(0);
            sim.RunAlone(0, "s1");
            sim.RunAlone(0, "each");
            for (var i = 0; i < items; i++)
            {
                sim.RunIndexAlone(0, 0);
            }

            // Every item but the last is signalled and goes on; the last one keeps the loop open.
            for (var i = 0; i < items - 1; i++)
            {
                sim.Redeliver(runId, $"each.{i}.wait");
                sim.RunIndexAlone(0, sim.QueuedKeys.Count - 1);
            }

            Assert.Equal(StepStatus.Succeeded, sim.Statuses(runId)["each.0.wait"]);
            sim.Rows.Clear();
            sim.Calls.Clear();

            // Act - the timeouts of the signalled items elapse.
            for (var i = 0; i < items - 1; i++)
            {
                sim.RunAlone(0, $"each.{i}.wait");
            }

            return (double)(sim.Rows.Values.Sum() + sim.Calls.Values.Sum()) / (items - 1);
        }

        // Act
        var small = await CostPerMessageAsync(50);
        var large = await CostPerMessageAsync(500);

        // Assert
        Assert.True(large <= small * 1.5, $"store calls and status rows per late timeout message: {small:F0} with 50 items, {large:F0} with 500 items");
    }
}
