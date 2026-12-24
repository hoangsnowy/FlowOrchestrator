using Azure.Messaging.ServiceBus;
using NSubstitute;

namespace FlowOrchestrator.ServiceBus.UnitTests;

/// <summary>A clock the test moves by hand.</summary>
internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>
/// One Service Bus queue (or subscription) in memory: scheduled delivery, peek-lock, delivery count, dead-lettering,
/// peek with message states, cancellation of scheduled messages, and duplicate detection.
/// </summary>
/// <remarks>
/// Duplicate detection follows the broker: the ids of all messages accepted within the window are remembered, whether the
/// message was since completed, cancelled or is still waiting; a repeat is discarded and the sender gets no error.
/// </remarks>
internal sealed class FakeServiceBusEntity(TimeProvider clock, TimeSpan? duplicateDetectionWindow = null, int maxDeliveryCount = 10)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _acceptedIds = new(StringComparer.Ordinal);
    private readonly List<Entry> _entries = [];
    private long _sequence;

    /// <summary>Runs before a send or schedule is accepted; throw from it to fail the call.</summary>
    public Action<ServiceBusMessage>? OnSend { get; set; }

    /// <summary>Runs before a completion is accepted; throw from it to fail the call.</summary>
    public Action? OnComplete { get; set; }

    /// <summary>Runs before a peek; throw from it to fail the call.</summary>
    public Action? OnPeek { get; set; }

    /// <summary>Messages the broker moved to the dead-letter queue.</summary>
    public List<ServiceBusReceivedMessage> DeadLettered { get; } = [];

    /// <summary>Number of messages on the entity, scheduled and locked ones included.</summary>
    public int Count
    {
        get { lock (_gate) { return _entries.Count; } }
    }

    /// <summary>Builds a client whose senders, receivers and peeks all reach this entity.</summary>
    public ServiceBusClient CreateClient()
    {
        var client = Substitute.For<ServiceBusClient>();
        client.CreateSender(Arg.Any<string>()).Returns(_ => new Sender(this));
        client.CreateReceiver(Arg.Any<string>()).Returns(_ => new Receiver(this));
        return client;
    }

    /// <summary>
    /// Builds a client whose senders reach this entity but whose peeks find it empty: a process that looked before another one,
    /// starting at the same moment, had sent anything.
    /// </summary>
    public ServiceBusClient CreateClientThatPeeksNothing()
    {
        var client = CreateClient();
        client.CreateReceiver(Arg.Any<string>()).Returns(_ => new Receiver(new FakeServiceBusEntity(clock)));
        return client;
    }

    /// <summary>A receiver for settling the messages <see cref="TryReceive"/> hands out.</summary>
    public ServiceBusReceiver CreateReceiver() => new Receiver(this);

    /// <summary>Locks and returns the first message that is due at <paramref name="until"/>, oldest first.</summary>
    public bool TryReceive(DateTimeOffset until, out ServiceBusReceivedMessage message, out DateTimeOffset due)
    {
        lock (_gate)
        {
            var next = _entries.Where(e => !e.Locked && e.Due <= until).OrderBy(e => e.Due).ThenBy(e => e.Sequence).FirstOrDefault();
            if (next is null)
            {
                message = null!;
                due = default;
                return false;
            }

            next.Locked = true;
            next.DeliveryCount++;
            message = next.ToReceived(ServiceBusMessageState.Active);
            due = next.Due;
            return true;
        }
    }

    /// <summary>Loses every message, as an operator emptying the entity or recreating it does.</summary>
    public void Purge()
    {
        lock (_gate) { _entries.Clear(); }
    }

    /// <summary>Every lock runs out: the holders died, or lost their connection for longer than the lock duration.</summary>
    public void ExpireLocks()
    {
        lock (_gate)
        {
            foreach (var entry in _entries.Where(e => e.Locked).ToList())
            {
                Unlock(entry);
            }
        }
    }

    private void Unlock(Entry entry)
    {
        entry.Locked = false;
        if (entry.DeliveryCount >= maxDeliveryCount)
        {
            _entries.Remove(entry);
            DeadLettered.Add(entry.ToReceived(ServiceBusMessageState.Active));
        }
    }

    private long Accept(ServiceBusMessage message, DateTimeOffset due)
    {
        OnSend?.Invoke(message);
        lock (_gate)
        {
            var sequence = ++_sequence;
            var now = clock.GetUtcNow();
            if (duplicateDetectionWindow is { } window
                && _acceptedIds.TryGetValue(message.MessageId, out var acceptedAt)
                && now - acceptedAt < window)
            {
                return sequence;
            }

            _acceptedIds[message.MessageId] = now;
            _entries.Add(new Entry { Sequence = sequence, Message = message, Due = due });
            return sequence;
        }
    }

    private Entry? Locked(ServiceBusReceivedMessage message) => _entries.FirstOrDefault(e => e.Locked && e.Sequence == message.SequenceNumber);

    private sealed class Entry
    {
        public required long Sequence { get; init; }
        public required ServiceBusMessage Message { get; init; }
        public required DateTimeOffset Due { get; init; }
        public bool Locked { get; set; }
        public int DeliveryCount { get; set; }

        public ServiceBusReceivedMessage ToReceived(ServiceBusMessageState state) => ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: Message.Body,
            messageId: Message.MessageId,
            subject: Message.Subject,
            properties: Message.ApplicationProperties,
            deliveryCount: DeliveryCount,
            sequenceNumber: Sequence,
            lockTokenGuid: Guid.NewGuid(),
            serviceBusMessageState: state);
    }

    private sealed class Sender(FakeServiceBusEntity entity) : ServiceBusSender
    {
        public override Task SendMessageAsync(ServiceBusMessage message, CancellationToken cancellationToken = default)
        {
            entity.Accept(message, message.ScheduledEnqueueTime);
            return Task.CompletedTask;
        }

        public override Task<long> ScheduleMessageAsync(ServiceBusMessage message, DateTimeOffset scheduledEnqueueTime, CancellationToken cancellationToken = default)
            => Task.FromResult(entity.Accept(message, scheduledEnqueueTime));

        public override Task CancelScheduledMessageAsync(long sequenceNumber, CancellationToken cancellationToken = default)
        {
            lock (entity._gate)
            {
                return entity._entries.RemoveAll(e => e.Sequence == sequenceNumber && !e.Locked) > 0
                    ? Task.CompletedTask
                    : throw new ServiceBusException("not scheduled", ServiceBusFailureReason.MessageNotFound);
            }
        }

        public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Receiver(FakeServiceBusEntity entity) : ServiceBusReceiver
    {
        public override Task<IReadOnlyList<ServiceBusReceivedMessage>> PeekMessagesAsync(int maxMessages, long? fromSequenceNumber = null, CancellationToken cancellationToken = default)
        {
            entity.OnPeek?.Invoke();
            lock (entity._gate)
            {
                var now = entity.Now;
                return Task.FromResult<IReadOnlyList<ServiceBusReceivedMessage>>(entity._entries
                    .Where(e => e.Sequence >= (fromSequenceNumber ?? 0))
                    .OrderBy(e => e.Sequence)
                    .Take(maxMessages)
                    .Select(e => e.ToReceived(e.Due > now ? ServiceBusMessageState.Scheduled : ServiceBusMessageState.Active))
                    .ToList());
            }
        }

        public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default)
        {
            entity.OnComplete?.Invoke();
            lock (entity._gate)
            {
                entity._entries.Remove(entity.Locked(message) ?? throw LockLost());
            }

            return Task.CompletedTask;
        }

        public override Task AbandonMessageAsync(ServiceBusReceivedMessage message, IDictionary<string, object>? propertiesToModify = null, CancellationToken cancellationToken = default)
        {
            lock (entity._gate)
            {
                entity.Unlock(entity.Locked(message) ?? throw LockLost());
            }

            return Task.CompletedTask;
        }

        public override Task DeadLetterMessageAsync(ServiceBusReceivedMessage message, string deadLetterReason, string? deadLetterErrorDescription = null, CancellationToken cancellationToken = default)
        {
            lock (entity._gate)
            {
                entity._entries.Remove(entity.Locked(message) ?? throw LockLost());
                entity.DeadLettered.Add(message);
            }

            return Task.CompletedTask;
        }

        public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        private static ServiceBusException LockLost() => new("lock lost", ServiceBusFailureReason.MessageLockLost);
    }

    private DateTimeOffset Now => clock.GetUtcNow();
}
