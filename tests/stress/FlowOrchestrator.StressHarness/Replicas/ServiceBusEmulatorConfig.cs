using System.Text.Json;
using FlowOrchestrator.StressHarness.Flows;

namespace FlowOrchestrator.StressHarness.Replicas;

/// <summary>
/// Builds the Service Bus emulator's <c>Config.json</c> for every harness worker flow. The emulator
/// rejects management operations, so the runtime runs with <c>AutoCreateTopology = false</c> and the
/// entities have to exist up front: the <c>flow-steps</c> topic with one SQL-filtered subscription per
/// flow, and the <c>flow-cron-triggers</c> queue.
/// </summary>
/// <remarks>
/// The topic uses duplicate detection with 5 min (the emulator maximum; the runtime creates 10 min on a real
/// namespace) and the namespace must be named <c>sbemulatorns</c> (emulator 2.x). The cron queue's
/// duplicate-detection window is cut to 20 s — the Service Bus minimum — so the "restart re-schedules
/// a tick whose message is older than the window" double-fire case is reachable with a per-minute cron.
/// </remarks>
internal static class ServiceBusEmulatorConfig
{
    /// <summary>Builds the JSON.</summary>
    /// <returns>The emulator configuration.</returns>
    public static string Build()
    {
        var subscriptions = WorkerFlows.For("all").Concat([StressFlows.Signal(), StressFlows.Disconnect()]).Select(f => new
        {
            Name = $"flow-{f.Id}",
            Properties = new { MaxDeliveryCount = 10, LockDuration = "PT1M" },
            Rules = new[]
            {
                new { Name = "flow-filter", Properties = new { FilterType = "Sql", SqlFilter = new { SqlExpression = $"FlowId = '{f.Id}'" } } },
            },
        }).ToArray();

        var config = new
        {
            UserConfig = new
            {
                Namespaces = new[]
                {
                    new
                    {
                        Name = "sbemulatorns",
                        Queues = new[]
                        {
                            new
                            {
                                Name = "flow-cron-triggers",
                                Properties = new { MaxDeliveryCount = 10, RequiresDuplicateDetection = true, DuplicateDetectionHistoryTimeWindow = "PT20S", RequiresSession = false, LockDuration = "PT1M" },
                            },
                        },
                        Topics = new[]
                        {
                            new
                            {
                                Name = "flow-steps",
                                Properties = new { RequiresDuplicateDetection = true, DuplicateDetectionHistoryTimeWindow = "PT5M" },
                                Subscriptions = subscriptions,
                            },
                        },
                    },
                },
                Logging = new { Type = "Console" },
            },
        };

        return JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
    }
}
