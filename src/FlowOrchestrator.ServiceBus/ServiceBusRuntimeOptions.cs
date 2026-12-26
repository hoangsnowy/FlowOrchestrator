namespace FlowOrchestrator.ServiceBus;

/// <summary>
/// Configuration for the Azure Service Bus runtime adapter.
/// </summary>
public sealed class ServiceBusRuntimeOptions
{
    /// <summary>
    /// Connection string for the Service Bus namespace. Required.
    /// </summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>
    /// Name of the topic that step dispatch messages are sent to. Default <c>"flow-steps"</c>.
    /// All registered flows share this topic; each flow gets its own subscription with a SQL filter on <c>FlowId</c>.
    /// </summary>
    public string StepTopicName { get; set; } = "flow-steps";

    /// <summary>
    /// Name of the queue used for self-perpetuating cron trigger messages. Default <c>"flow-cron-triggers"</c>.
    /// </summary>
    public string CronQueueName { get; set; } = "flow-cron-triggers";

    /// <summary>
    /// Prefix for per-flow subscription names. Default <c>"flow-"</c>; subscription becomes <c>flow-{flowId}</c>.
    /// </summary>
    public string SubscriptionPrefix { get; set; } = "flow-";

    /// <summary>
    /// Maximum number of steps of one flow that a host runs at the same time. Default 32 (8 before 2.4).
    /// </summary>
    /// <remarks>
    /// Applies per flow and per host: with three hosts, up to 96 steps of one flow run at once. Lower it when the handlers
    /// use the CPU, block threads, or call something that does not take that many calls. A <c>ConcurrencyLimit</c> on a <c>ForEach</c> applies on top.
    /// </remarks>
    public int MaxConcurrentCallsPerSubscription { get; set; } = 32;

    /// <summary>
    /// When <see langword="true"/> (default), the adapter creates the topic, queue, and per-flow
    /// subscriptions at startup using <c>ServiceBusAdministrationClient</c>. Set to <see langword="false"/>
    /// in production where the topology is provisioned by IaC and the connection string lacks Manage rights.
    /// </summary>
    public bool AutoCreateTopology { get; set; } = true;

    /// <summary>
    /// Duplicate-detection history window applied to the topic and cron queue when
    /// <see cref="AutoCreateTopology"/> is enabled. Default 10 minutes — long enough to dedup
    /// crash-replay of step messages but short enough not to block legitimate retries.
    /// </summary>
    public TimeSpan DuplicateDetectionWindow { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Maximum delivery attempts before a message is dead-lettered. Default 10.
    /// </summary>
    /// <remarks>
    /// Counts the deliveries of one message. A message that cannot be handled because the store or the broker is unavailable is
    /// replaced by a delayed copy after its third delivery, for about two hours, before it is left to be dead-lettered.
    /// </remarks>
    public int MaxDeliveryCount { get; set; } = 10;
}
