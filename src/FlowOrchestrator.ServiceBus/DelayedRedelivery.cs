using Azure.Messaging.ServiceBus;

namespace FlowOrchestrator.ServiceBus;

/// <summary>
/// Decides when a message that keeps failing is brought back after a delay instead of being abandoned.
/// </summary>
/// <remarks>
/// <para>
/// Service Bus redelivers an abandoned message at once, so a store that is unavailable for a few seconds used up all ten
/// deliveries in moments. The message was dead-lettered, and nothing ever ran that step or started that scheduled run.
/// </para>
/// <para>
/// The first deliveries are still abandoned, which covers a single failed call and lets another replica try. After that the
/// consumer sends a copy scheduled for later and completes the original. The copy carries its number in
/// <see cref="AttemptProperty"/>. A message that still fails after <see cref="MaxDelayedDeliveries"/> copies, a little over
/// two hours, is abandoned again until the broker dead-letters it.
/// </para>
/// </remarks>
internal static class DelayedRedelivery
{
    /// <summary>Application property carrying the number of the delayed copy.</summary>
    internal const string AttemptProperty = "RedeliveryAttempt";

    /// <summary>Deliveries of one message before a copy is scheduled.</summary>
    internal const int ImmediateDeliveries = 3;

    /// <summary>Copies scheduled before a message is left to the broker's dead-lettering.</summary>
    internal const int MaxDelayedDeliveries = 30;

    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LongestDelay = TimeSpan.FromMinutes(5);

    /// <summary>Whether <paramref name="message"/> has failed often enough to be brought back later.</summary>
    /// <param name="message">The message that could not be handled.</param>
    /// <param name="maxDeliveryCount">The entity's delivery limit; a copy is scheduled before the broker reaches it.</param>
    /// <param name="attempt">The 1-based number of the copy to schedule.</param>
    /// <returns><see langword="true"/> to schedule a copy; <see langword="false"/> to abandon the message.</returns>
    internal static bool IsDue(ServiceBusReceivedMessage message, int maxDeliveryCount, out int attempt)
    {
        attempt = (message.ApplicationProperties.TryGetValue(AttemptProperty, out var value) && value is int previous ? previous : 0) + 1;
        return message.DeliveryCount >= Math.Min(ImmediateDeliveries, maxDeliveryCount) && attempt <= MaxDelayedDeliveries;
    }

    /// <summary>The delay before copy number <paramref name="attempt"/>: 15 s, doubling up to 5 minutes.</summary>
    /// <param name="attempt">The 1-based number of the copy.</param>
    /// <returns>The delay.</returns>
    internal static TimeSpan DelayFor(int attempt)
        => attempt > 5 ? LongestDelay : TimeSpan.FromTicks(Math.Min(LongestDelay.Ticks, FirstDelay.Ticks << (attempt - 1)));
}
