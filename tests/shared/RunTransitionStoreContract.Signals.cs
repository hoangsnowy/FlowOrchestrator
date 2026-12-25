using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.Testing.Shared;

/// <summary>
/// A signal and the step it wakes (<see cref="IFlowSignalStore.DeliverSignalAsync(Guid, string, string, Guid, CancellationToken)"/>): the delivery marks the step's dispatch record as not
/// sent yet, so that the sweep of unsent dispatches wakes the step when nobody else does.
/// </summary>
public abstract partial class RunTransitionStoreContract
{
    private const string Signal = "go";

    /// <summary>A run with steps that wait for the signal, as the engine leaves them: nobody has them, and their daily look is queued.</summary>
    private static async Task<Guid> StartWithWaitingStepsAsync(FrontierStores stores, DateTimeOffset? expiresAt = null, params string[] keys)
    {
        var runId = Guid.NewGuid();
        await stores.Run.StartRunAsync(Guid.NewGuid(), "Signals", runId, "manual", null, null);
        foreach (var key in keys)
        {
            var token = Guid.NewGuid();
            Assert.True(await stores.Run.TryRecordDispatchAsync(runId, key, token, default));
            await stores.Run.RecordStepStartAsync(runId, key, "WaitForSignal", null, null);
            await stores.Signals.RegisterWaiterAsync(runId, key, Signal, expiresAt);
            await stores.Run.RecordStepCompleteAsync(runId, key, "Pending", null, null);
            await stores.Run.AnnotateDispatchAsync(runId, key, token, "daily look", default);
        }

        return runId;
    }

    /// <summary>The steps of the run that the sweep finds, with the tokens of their records.</summary>
    private static async Task<Dictionary<string, Guid>> SweepAsync(FrontierStores stores, Guid runId)
        => (await stores.Run.LeaseUnsentDispatchesAsync(TimeSpan.Zero, 10_000)).Where(row => row.RunId == runId).ToDictionary(row => row.StepKey, row => row.DispatchToken);

    [Fact]
    public async Task ADeliveredSignal_MarksItsStepAsNotSent()
    {
        // Arrange
        var stores = CreateStores();
        var runId = await StartWithWaitingStepsAsync(stores, keys: "w");
        var before = await SweepAsync(stores, runId);
        var token = Guid.NewGuid();

        // Act
        var result = await stores.Signals.DeliverSignalAsync(runId, Signal, """{"ok":true}""", token, default);

        // Assert
        Assert.Empty(before);
        Assert.Equal((SignalDeliveryStatus.Delivered, "w", true), (result.Status, result.StepKey, result.IsDispatchRecorded));
        Assert.Equal(new Dictionary<string, Guid> { ["w"] = token }, await SweepAsync(stores, runId));
        var waiter = await stores.Signals.GetWaiterAsync(runId, "w");
        Assert.NotNull(waiter!.DeliveredAt);
        Assert.Contains("true", waiter.PayloadJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASignalThatIsNotDelivered_LeavesTheRecordAlone()
    {
        // Arrange
        var stores = CreateStores();
        var tooLate = await StartWithWaitingStepsAsync(stores, DateTimeOffset.UtcNow.AddHours(-1), "w");
        var waiting = await StartWithWaitingStepsAsync(stores, keys: "w");
        var token = Guid.NewGuid();
        await stores.Signals.DeliverSignalAsync(waiting, Signal, "{}", token, default);
        await stores.Run.AnnotateDispatchAsync(waiting, "w", token, "nudge", default);

        // Act
        var expired = await stores.Signals.DeliverSignalAsync(tooLate, Signal, "{}", Guid.NewGuid(), default);
        var again = await stores.Signals.DeliverSignalAsync(waiting, Signal, "{}", Guid.NewGuid(), default);
        var unknown = await stores.Signals.DeliverSignalAsync(waiting, "stop", "{}", Guid.NewGuid(), default);

        // Assert
        Assert.Equal(
            [(SignalDeliveryStatus.Expired, false), (SignalDeliveryStatus.AlreadyDelivered, false), (SignalDeliveryStatus.NotFound, false)],
            new[] { expired, again, unknown }.Select(result => (result.Status, result.IsDispatchRecorded)));
        Assert.Empty(await SweepAsync(stores, tooLate));
        Assert.Empty(await SweepAsync(stores, waiting));
    }

    [Fact]
    public async Task ADeliveryWithoutAToken_OnlyDelivers()
    {
        // Arrange
        var stores = CreateStores();
        var runId = await StartWithWaitingStepsAsync(stores, keys: "w");

        // Act
        var result = await stores.Signals.DeliverSignalAsync(runId, Signal, "{}");

        // Assert
        Assert.Equal((SignalDeliveryStatus.Delivered, false), (result.Status, result.IsDispatchRecorded));
        Assert.Empty(await SweepAsync(stores, runId));
    }

    [Fact]
    public async Task ADeliveryToAStepWithoutARecord_SaysWhetherThereIsOneNow()
    {
        // Arrange - a host of 2.1 has just deleted the record, and is about to write the next one
        var stores = CreateStores();
        var runId = await StartWithWaitingStepsAsync(stores, keys: "w");
        await stores.Run.ReleaseDispatchAsync(runId, "w");

        // Act
        var result = await stores.Signals.DeliverSignalAsync(runId, Signal, "{}", Guid.NewGuid(), default);

        // Assert
        Assert.Equal(SignalDeliveryStatus.Delivered, result.Status);
        Assert.Equal(await stores.Run.IsStepDispatchedAsync(runId, "w"), result.IsDispatchRecorded);
    }

    [Fact]
    public async Task SignalsForSeveralWaitersAtOnce_EachMarkTheStepTheyAreDeliveredTo()
    {
        // Arrange
        var stores = CreateStores();
        for (var i = 0; i < Math.Min(Repetitions, 200); i++)
        {
            var runId = await StartWithWaitingStepsAsync(stores, keys: ["w0", "w1", "w2"]);
            var tokens = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };

            // Act
            var results = await Task.WhenAll(tokens.Select(token => Task.Run(() => stores.Signals.DeliverSignalAsync(runId, Signal, "{}", token, default).AsTask())));

            // Assert
            var delivered = results.Zip(tokens).ToDictionary(pair => pair.First.StepKey!, pair => pair.Second);
            Assert.Equal(["w0", "w1", "w2"], delivered.Keys.Order(StringComparer.Ordinal));
            Assert.Equal(delivered.OrderBy(pair => pair.Key, StringComparer.Ordinal), (await SweepAsync(stores, runId)).OrderBy(pair => pair.Key, StringComparer.Ordinal));
        }
    }

    [Fact]
    public async Task AStepThatGoesToSleepWhileItsSignalComes_IsWokenByOneOfTheTwo()
    {
        // Arrange
        var stores = CreateStores();
        var (seen, left) = (0, 0);
        for (var i = 0; i < Repetitions; i++)
        {
            var runId = await StartWithWaitingStepsAsync(stores, keys: "w");

            // Act - as the engine does when the step is to look again tomorrow, and whoever delivers the signal ends right after that. Either side starts with a delay of some reads.
            var (delayOfTheSleeper, delayOfTheSignal) = i / 16 % 2 == 0 ? (0, i % 16) : (i % 16, 0);
            var sleeper = Task.Run(async () =>
            {
                await ReadAsync(delayOfTheSleeper);
                var token = Guid.NewGuid();
                await stores.Run.RenewDispatchAsync(runId, "w", token, default);
                if (await stores.Signals.GetWaiterAsync(runId, "w") is { DeliveredAt: not null })
                {
                    return true;
                }

                await stores.Run.AnnotateDispatchAsync(runId, "w", token, "tomorrow", default);
                return false;
            });
            var signal = Task.Run(async () =>
            {
                await ReadAsync(delayOfTheSignal);
                return await stores.Signals.DeliverSignalAsync(runId, Signal, "{}", Guid.NewGuid(), default);
            });

            // Assert
            Assert.Equal(SignalDeliveryStatus.Delivered, (await signal).Status);
            var isSeen = await sleeper;
            var isLeftToTheSweep = (await SweepAsync(stores, runId)).ContainsKey("w");
            Assert.True(isSeen || isLeftToTheSweep, $"Round {i}: nobody wakes the step.");
            (seen, left) = (seen + (isSeen ? 1 : 0), left + (isLeftToTheSweep ? 1 : 0));

            async Task ReadAsync(int times)
            {
                for (var n = 0; n < times; n++)
                {
                    _ = await stores.Signals.GetWaiterAsync(runId, "w");
                }
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"Of {Repetitions}, the step has seen its signal {seen} times, and the sweep would have found it {left} times.");
    }
}
