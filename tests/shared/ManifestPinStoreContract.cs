using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.Testing.Shared;

/// <summary>
/// The contract of <see cref="IFlowManifestPinStore"/>, run unchanged against every built-in store: versions are stored byte for byte, a
/// run knows its version from its first moment, and a parked step has one row that nothing but the sweep of the parks sends.
/// </summary>
public abstract class ManifestPinStoreContract
{
    private const string HashA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string HashB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    /// <summary>Every due park again and again, and reported only after an hour.</summary>
    private static readonly ParkSchedule AtOnce = new() { MinDelay = TimeSpan.Zero, MaxDelay = TimeSpan.Zero, ReportAfter = Hour };

    /// <summary>A park that was taken is not due again during a test.</summary>
    private static readonly ParkSchedule Later = AtOnce with { MinDelay = Hour, MaxDelay = Hour };

    /// <summary>Repetitions of each race; enough to land both orders many times.</summary>
    protected virtual int Repetitions => 60;

    /// <summary>Creates the backend's stores over a migrated database.</summary>
    internal abstract FrontierStores CreateStores();

    private static FlowManifestVersion Version(Guid flowId, string hash = HashA, string json = "{}") => new()
    {
        FlowId = flowId,
        ManifestHash = hash,
        FlowVersion = "1.0",
        FormatVersion = 1,
        SnapshotJson = json
    };

    private static PinnedRunStart Start(Guid flowId, Guid runId, string hash = HashA) => new()
    {
        FlowId = flowId,
        FlowName = "Pins",
        RunId = runId,
        TriggerKey = "manual",
        TriggerDataJson = """{"order":7}""",
        JobId = "job-1",
        ManifestHash = hash,
        FlowVersion = "1.0"
    };

    private static StepPark Park(Guid flowId, Guid runId, string key = "a", TimeSpan delay = default) => new()
    {
        RunId = runId,
        FlowId = flowId,
        StepKey = key,
        StepType = "Gone",
        InputsJson = """{"b":1,"a":"é"}""",
        PrincipalId = "ann",
        Reason = RunBlockedReason.MissingHandler,
        Detail = "Gone",
        FirstDelay = delay
    };

    private static async Task<(Guid FlowId, Guid RunId)> StartAsync(FrontierStores stores, string hash = HashA)
    {
        var flowId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        await stores.Pins.SaveVersionAsync(Version(flowId, hash));
        Assert.Equal(PinnedRunStartResult.Started, await stores.Pins.StartPinnedRunAsync(Start(flowId, runId, hash)));
        await stores.Control.ConfigureRunAsync(runId, flowId, "manual", null, null);
        return (flowId, runId);
    }

    private static async Task<(Guid FlowId, Guid RunId)> StartParkedAsync(FrontierStores stores, string key = "a")
    {
        var (flowId, runId) = await StartAsync(stores);
        Assert.Equal(ParkStepResult.Parked, await stores.Pins.ParkStepAsync(Park(flowId, runId, key)));
        return (flowId, runId);
    }

    private static Task<IReadOnlyList<DuePark>> LeaseAsync(FrontierStores stores, Guid flowId, ParkSchedule? schedule = null)
        => stores.Pins.LeaseDueParksAsync([flowId], schedule ?? AtOnce, 100);

    // ── versions ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Version_IsStoredOnce_AndReturnedByteForByte()
    {
        // Arrange
        var stores = CreateStores();
        var flowId = Guid.NewGuid();
        const string json = "{ \"z\" : 1.0,\n \"a\":\"caf\\u00E9 é 🚀 \",\"a2\":[1e3] }";

        // Act
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => stores.Pins.SaveVersionAsync(Version(flowId, json: json)))));
        await stores.Pins.SaveVersionAsync(Version(flowId, json: "changed"));

        // Assert
        var stored = await stores.Pins.GetVersionAsync(flowId, HashA);
        Assert.Equal(json, stored!.SnapshotJson);
        Assert.Equal((flowId, HashA, "1.0", (byte)1), (stored.FlowId, stored.ManifestHash, stored.FlowVersion, stored.FormatVersion));
        Assert.True(stored.CreatedAt > DateTimeOffset.UtcNow.AddHours(-1));
        Assert.Single(await stores.Pins.GetVersionUsageAsync(flowId));
        Assert.Null(await stores.Pins.GetVersionAsync(flowId, HashB));
        Assert.Null(await stores.Pins.GetVersionAsync(Guid.NewGuid(), HashA));
    }

    [Fact]
    public async Task Usage_CountsTheRunsThatHaveNotEnded()
    {
        // Arrange
        var stores = CreateStores();
        var (flowId, ended) = await StartAsync(stores);
        await stores.Pins.StartPinnedRunAsync(Start(flowId, Guid.NewGuid()));
        await stores.Pins.StartPinnedRunAsync(Start(flowId, Guid.NewGuid()));
        await stores.Pins.SaveVersionAsync(Version(flowId, HashB));
        await stores.Run.CompleteRunAsync(ended, "Succeeded");

        // Act
        var usage = await stores.Pins.GetVersionUsageAsync(flowId);

        // Assert
        Assert.Equal([(HashA, 2), (HashB, 0)], usage.Select(v => (v.ManifestHash, v.ActiveRuns)).Order());
        Assert.True(usage[0].CreatedAt >= usage[1].CreatedAt);
    }

    // ── pinned runs ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task PinnedRun_IsLikeAnyOtherRun_AndHasItsPin()
    {
        // Arrange
        var stores = CreateStores();
        var (flowId, runId) = await StartAsync(stores);
        var plain = Guid.NewGuid();
        await stores.Run.StartRunAsync(flowId, "Pins", plain, "manual", """{"order":7}""", "job-1");

        // Act
        var pinned = (await stores.Run.GetRunAsync(runId))!;
        var other = (await stores.Run.GetRunAsync(plain))!;

        // Assert
        Assert.Equal((other.FlowId, other.FlowName, other.Status, other.TriggerKey, other.BackgroundJobId), (pinned.FlowId, pinned.FlowName, pinned.Status, pinned.TriggerKey, pinned.BackgroundJobId));
        Assert.Equal((await stores.Run.GetRunDetailAsync(plain))!.TriggerDataJson, (await stores.Run.GetRunDetailAsync(runId))!.TriggerDataJson);
        Assert.Contains(await stores.Run.GetActiveRunsAsync(), run => run.Id == runId);
        Assert.Equal(new RunPin { RunExists = true, ManifestHash = HashA, FlowVersion = "1.0" }, await stores.Pins.GetRunPinAsync(runId));
        Assert.Equal(new RunPin { RunExists = true }, await stores.Pins.GetRunPinAsync(plain));
        Assert.Equal(default, await stores.Pins.GetRunPinAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task StartingARunTwice_IsRecognised_AndAnotherRunIsNotTouched()
    {
        // Arrange
        var stores = CreateStores();
        var (flowId, runId) = await StartAsync(stores);
        var plain = Guid.NewGuid();
        await stores.Run.StartRunAsync(flowId, "Pins", plain, "manual", null, null);

        // Act
        var again = await stores.Pins.StartPinnedRunAsync(Start(flowId, runId));
        var otherFlow = await stores.Pins.StartPinnedRunAsync(Start(Guid.NewGuid(), runId));
        var otherVersion = await stores.Pins.StartPinnedRunAsync(Start(flowId, runId, HashB));
        var unpinned = await stores.Pins.StartPinnedRunAsync(Start(flowId, plain));

        // Assert
        Assert.Equal(PinnedRunStartResult.AlreadyStarted, again);
        Assert.All([otherFlow, otherVersion, unpinned], result => Assert.Equal(PinnedRunStartResult.RunIdInUse, result));
        Assert.Equal(HashA, (await stores.Pins.GetRunPinAsync(runId)).ManifestHash);
        Assert.Null((await stores.Pins.GetRunPinAsync(plain)).ManifestHash);
    }

    [Fact]
    public async Task StartingARunFromManyPlaces_StartsItOnce()
    {
        // Arrange
        var stores = CreateStores();
        var flowId = Guid.NewGuid();
        await stores.Pins.SaveVersionAsync(Version(flowId));

        for (var i = 0; i < Repetitions / 4; i++)
        {
            var runId = Guid.NewGuid();

            // Act
            var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => stores.Pins.StartPinnedRunAsync(Start(flowId, runId)))));

            // Assert
            Assert.Single(results, PinnedRunStartResult.Started);
            Assert.Equal(3, results.Count(result => result == PinnedRunStartResult.AlreadyStarted));
        }
    }

    [Fact]
    public async Task Unpin_ReleasesTheRun_AndMakesItsParksDue()
    {
        // Arrange
        var stores = CreateStores();
        var (flowId, runId) = await StartParkedAsync(stores);
        Assert.Single(await LeaseAsync(stores, flowId, Later));

        // Act
        var conflict = await stores.Pins.TryUnpinRunAsync(runId, HashB);
        var pinAfterConflict = await stores.Pins.GetRunPinAsync(runId);
        var dueAfterConflict = await LeaseAsync(stores, flowId, Later);
        var unpinned = await stores.Pins.TryUnpinRunAsync(runId, HashA);
        var dueAfterUnpin = await LeaseAsync(stores, flowId, Later);
        var again = await stores.Pins.TryUnpinRunAsync(runId, HashA);
        var dueAfterRepeat = await LeaseAsync(stores, flowId, Later);

        // Assert
        Assert.Equal((UnpinRunResult.Conflict, UnpinRunResult.Unpinned, UnpinRunResult.AlreadyUnpinned), (conflict, unpinned, again));
        Assert.Equal(HashA, pinAfterConflict.ManifestHash);
        Assert.Empty(dueAfterConflict);
        Assert.Single(dueAfterUnpin);
        Assert.Single(dueAfterRepeat);
        Assert.Equal(new RunPin { RunExists = true, FlowVersion = "1.0", HasParks = true }, await stores.Pins.GetRunPinAsync(runId));
    }

    [Fact]
    public async Task Unpin_OfARunThatIsOverOrUnknown_ChangesNothing()
    {
        // Arrange
        var stores = CreateStores();
        var (_, runId) = await StartAsync(stores);
        await stores.Run.CompleteRunAsync(runId, "Succeeded");

        // Act
        var ended = await stores.Pins.TryUnpinRunAsync(runId, HashA);
        var unknown = await stores.Pins.TryUnpinRunAsync(Guid.NewGuid(), HashA);

        // Assert
        Assert.Equal((UnpinRunResult.NotRunning, UnpinRunResult.NotFound), (ended, unknown));
        Assert.Equal(HashA, (await stores.Pins.GetRunPinAsync(runId)).ManifestHash);
    }

    [Fact]
    public async Task Count_TellsTheHostsOwnFlowsFromOthers()
    {
        // Arrange
        var stores = CreateStores();
        var before = await stores.Pins.CountPinnedRunsAsync([]);
        var (flowId, _) = await StartAsync(stores);
        await stores.Pins.StartPinnedRunAsync(Start(flowId, Guid.NewGuid()));
        var (_, ended) = await StartAsync(stores);
        await stores.Run.CompleteRunAsync(ended, "Succeeded");
        await stores.Run.StartRunAsync(flowId, "Pins", Guid.NewGuid(), "manual", null, null);

        // Act
        var own = await stores.Pins.CountPinnedRunsAsync([flowId]);
        var none = await stores.Pins.CountPinnedRunsAsync([]);

        // Assert
        Assert.Equal(2, own.OfRegisteredFlows);
        Assert.Equal(before.OfOtherFlows, own.OfOtherFlows);
        Assert.Equal((0, before.OfOtherFlows + 2), (none.OfRegisteredFlows, none.OfOtherFlows));
    }

    // ── parking ────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Park_KeepsTheMessage_AndGivesItToOneCaller()
    {
        // Arrange
        var stores = CreateStores();
        var (flowId, runId) = await StartParkedAsync(stores, "loop.3.child");

        // Act
        var due = await LeaseAsync(stores, flowId, Later);
        var again = await LeaseAsync(stores, flowId, Later);

        // Assert
        var park = Assert.Single(due);
        Assert.Equal((runId, flowId, "loop.3.child", "Gone", RunBlockedReason.MissingHandler, "Gone"), (park.RunId, park.FlowId, park.StepKey, park.StepType, park.Reason, park.Detail));
        Assert.Equal("""{"b":1,"a":"é"}""", park.InputsJson);
        Assert.Equal("ann", park.PrincipalId);
        Assert.Equal(await stores.Pins.GetParkIdAsync(runId, "loop.3.child"), park.ParkId);
        Assert.InRange(park.ParkedFor, TimeSpan.Zero, Hour);
        Assert.False(park.ReportNow);
        Assert.Empty(again);
        Assert.True((await stores.Pins.GetRunPinAsync(runId)).HasParks);
    }

    [Fact]
    public async Task Park_IsNotDueBeforeItsFirstDelay_AndKeepsItsIdWhenTriedAgain()
    {
        // Arrange
        var stores = CreateStores();
        var (flowId, runId) = await StartAsync(stores);
        await stores.Pins.ParkStepAsync(Park(flowId, runId, "late", delay: Hour));
        await stores.Pins.ParkStepAsync(Park(flowId, runId, "now"));

        // Act
        var first = Assert.Single(await LeaseAsync(stores, flowId));
        var second = Assert.Single(await LeaseAsync(stores, flowId));

        // Assert
        Assert.Equal("now", first.StepKey);
        Assert.Equal(first.ParkId, second.ParkId);
    }

    [Fact]
    public async Task ParkingAgain_KeepsTheParkAndItsMessage_AndTakesTheReason()
    {
        // Arrange
        var stores = CreateStores();
        var (flowId, runId) = await StartParkedAsync(stores);
        var id = await stores.Pins.GetParkIdAsync(runId, "a");

        // Act
        var result = await stores.Pins.ParkStepAsync(Park(flowId, runId) with { InputsJson = "{}", Reason = RunBlockedReason.VersionMissing, Detail = null });

        // Assert
        Assert.Equal(ParkStepResult.AlreadyParked, result);
        var due = Assert.Single(await LeaseAsync(stores, flowId));
        Assert.Equal(id, due.ParkId);
        Assert.Equal(RunBlockedReason.VersionMissing, due.Reason);
        Assert.Null(due.Detail);
        Assert.NotEqual("{}", due.InputsJson);
    }

    [Fact]
    public async Task ALateMessage_DoesNotParkTheStepAgain_AndCannotClaimIt()
    {
        // Arrange - a message of the park has started the step, which waits for its next poll now
        var stores = CreateStores();
        var (flowId, runId) = await StartParkedAsync(stores);
        var parkId = (await stores.Pins.GetParkIdAsync(runId, "a"))!.Value;
        var first = await stores.Pins.TryClaimParkedStepAsync(runId, "a", parkId, "w1", Hour);
        var whileHeld = await stores.Pins.TryClaimParkedStepAsync(runId, "a", parkId, "w2", Hour);
        await stores.Run.RecordStepStartAsync(runId, "a", "Work", null, null);
        await stores.Pins.ClearParkAsync(runId, "a", first.Lease);
        await stores.Runtime.TryRecordLeasedStepCompleteAsync(first.Lease!, "Pending", null, null);
        await stores.Runtime.ReleaseStepLeaseAsync(first.Lease!);

        // Act
        var late = await stores.Pins.TryClaimParkedStepAsync(runId, "a", parkId, "w2", Hour);
        var lateWithoutLease = await stores.Pins.TryClaimParkedStepAsync(runId, "a", parkId, "w2", null);
        var parkedAgain = await stores.Pins.ParkStepAsync(Park(flowId, runId) with { ParkId = parkId });
        var ordinary = await stores.Runtime.TryAcquireStepLeaseAsync(runId, "a", "w1", Hour);

        // Assert
        Assert.True(first.Claimed);
        Assert.Equal((runId, "a"), (first.Lease!.RunId, first.Lease.StepKey));
        Assert.Equal(default, whileHeld);
        Assert.Equal(default, late);
        Assert.Equal(default, lateWithoutLease);
        Assert.Equal(ParkStepResult.ParkEnded, parkedAgain);
        Assert.Null(await stores.Pins.GetParkIdAsync(runId, "a"));
        Assert.True(ordinary!.Fence > first.Lease.Fence);
    }

    [Fact]
    public async Task AParkedStep_CanBeClaimedWithoutALease_AndFromAWorkerThatDied()
    {
        // Arrange
        var stores = CreateStores();
        var (flowId, runId) = await StartParkedAsync(stores);
        var plain = (await stores.Pins.GetParkIdAsync(runId, "a"))!.Value;
        var dead = await stores.Runtime.TryAcquireStepLeaseAsync(runId, "b", "dead", TimeSpan.FromMilliseconds(1));
        await Task.Delay(20);
        await stores.Pins.ParkStepAsync(Park(flowId, runId, "b"));
        var abandoned = (await stores.Pins.GetParkIdAsync(runId, "b"))!.Value;

        // Act
        var claimed = await stores.Pins.TryClaimParkedStepAsync(runId, "a", plain, "w", null);
        var takenOver = await stores.Pins.TryClaimParkedStepAsync(runId, "b", abandoned, "w", Hour);

        // Assert
        Assert.Equal(new ParkedStepClaim { Claimed = true }, claimed);
        Assert.True(await stores.Runtime.IsStepClaimedAsync(runId, "a"));
        Assert.Equal(dead!.Fence + 1, takenOver.Lease!.Fence);
    }

    [Fact]
    public async Task ParkingAgain_WithTheMessageOfThePark_IsNoNewPark()
    {
        // Arrange
        var stores = CreateStores();
        var (flowId, runId) = await StartParkedAsync(stores);
        var parkId = await stores.Pins.GetParkIdAsync(runId, "a");

        // Act
        var same = await stores.Pins.ParkStepAsync(Park(flowId, runId) with { ParkId = parkId });
        var other = await stores.Pins.ParkStepAsync(Park(flowId, runId) with { ParkId = Guid.NewGuid() });

        // Assert
        Assert.Equal((ParkStepResult.AlreadyParked, ParkStepResult.ParkEnded), (same, other));
        Assert.Equal(parkId, await stores.Pins.GetParkIdAsync(runId, "a"));
    }

    [Fact]
    public async Task Clear_ByAWorkerWhoseLeaseWasTakenOver_LeavesThePark()
    {
        // Arrange
        var stores = CreateStores();
        var (flowId, runId) = await StartAsync(stores);
        var stalled = await stores.Runtime.TryAcquireStepLeaseAsync(runId, "a", "w1", TimeSpan.FromMilliseconds(1));
        await Task.Delay(20);
        await stores.Pins.ParkStepAsync(Park(flowId, runId));
        var parkId = (await stores.Pins.GetParkIdAsync(runId, "a"))!.Value;
        var current = await stores.Pins.TryClaimParkedStepAsync(runId, "a", parkId, "w2", Hour);

        // Act
        await stores.Pins.ClearParkAsync(runId, "a", stalled);
        var afterStalled = await stores.Pins.GetParkIdAsync(runId, "a");
        await stores.Pins.ClearParkAsync(runId, "a", current.Lease);

        // Assert
        Assert.Equal(parkId, afterStalled);
        Assert.Null(await stores.Pins.GetParkIdAsync(runId, "a"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARetry_DeletesAParkThatWasLeft(bool atOnce)
    {
        // Arrange
        var stores = CreateStores();
        var (_, runId) = await StartParkedAsync(stores);
        await stores.Runtime.TryClaimStepAsync(runId, "a");
        await stores.Run.RecordStepStartAsync(runId, "a", "Work", null, null);
        await stores.Run.RecordStepCompleteAsync(runId, "a", "Failed", null, "boom");

        // Act
        if (atOnce)
        {
            Assert.Equal(StepRetryReset.ResetAndRecorded, await stores.Run.TryRetryStepAsync(new StepRetry(runId, "a")));
        }
        else
        {
            Assert.True(await stores.Run.RetryStepAsync(runId, "a"));
        }

        // Assert
        Assert.Null(await stores.Pins.GetParkIdAsync(runId, "a"));
        Assert.Equal(atOnce, (await stores.Run.LeaseUnsentDispatchesAsync(TimeSpan.Zero, 1000)).Any(row => row.RunId == runId));
    }

    [Fact]
    public async Task ReleasingAnOrphanedClaim_KeepsTheLedgerRowOfAParkedStep()
    {
        // Arrange - a worker died between claiming the step and starting it
        var stores = CreateStores();
        var (_, runId) = await StartParkedAsync(stores);
        await stores.Runtime.TryAcquireStepLeaseAsync(runId, "a", "dead", TimeSpan.FromMilliseconds(1));

        // Act
        var released = await stores.Runtime.ReleaseOrphanedClaimsAsync(runId, TimeSpan.Zero);

        // Assert
        Assert.Equal(["a"], released);
        Assert.True(await stores.Run.IsStepDispatchedAsync(runId, "a"));
        Assert.NotNull(await stores.Pins.GetParkIdAsync(runId, "a"));
    }

    public static TheoryData<string, ParkStepResult> States => new()
    {
        { "unknown run", ParkStepResult.RunEnded },
        { "run over", ParkStepResult.RunEnded },
        { "run over, step finished", ParkStepResult.RunEnded },
        { "step finished", ParkStepResult.StepFinished },
        { "step finished, run cancelled", ParkStepResult.StepFinished },
        { "claimed", ParkStepResult.StepRunning },
        { "live lease", ParkStepResult.StepRunning },
        { "live lease, run cancelled", ParkStepResult.StepRunning },
        { "cancelled", ParkStepResult.RunTerminating },
        { "timed out", ParkStepResult.RunTerminating },
        { "deadline passed", ParkStepResult.RunTerminating },
        { "cancelled, parked", ParkStepResult.RunTerminating },
        { "expired lease", ParkStepResult.Parked },
        { "released lease", ParkStepResult.Parked },
        { "waiting", ParkStepResult.Parked },
        { "deadline ahead", ParkStepResult.Parked },
    };

    [Theory]
    [MemberData(nameof(States))]
    public async Task Park_DependsOnTheRunAndTheStep(string state, ParkStepResult expected)
    {
        // Arrange
        var stores = CreateStores();
        var (flowId, runId) = await StartAsync(stores);
        var hadPark = false;
        foreach (var part in state.Split(", "))
        {
            switch (part)
            {
                case "unknown run": runId = Guid.NewGuid(); break;
                case "run over": await stores.Run.CompleteRunAsync(runId, "Succeeded"); break;
                case "step finished":
                    await stores.Runtime.TryClaimStepAsync(runId, "a");
                    await stores.Run.RecordStepStartAsync(runId, "a", "Work", null, null);
                    await stores.Run.RecordStepCompleteAsync(runId, "a", "Failed", null, "boom");
                    break;
                case "waiting":
                    await stores.Run.RecordStepStartAsync(runId, "a", "Work", null, null);
                    await stores.Run.RecordStepCompleteAsync(runId, "a", "Pending", null, null);
                    break;
                case "claimed": await stores.Runtime.TryClaimStepAsync(runId, "a"); break;
                case "live lease": Assert.NotNull(await stores.Runtime.TryAcquireStepLeaseAsync(runId, "a", "w", Hour)); break;
                case "expired lease":
                    // Any later instant of the store's clock is past a lease of no length.
                    Assert.NotNull(await stores.Runtime.TryAcquireStepLeaseAsync(runId, "a", "w", TimeSpan.FromMilliseconds(1)));
                    await stores.Run.RecordStepStartAsync(runId, "a", "Work", null, null);
                    await Task.Delay(20);
                    break;
                case "released lease":
                    var lease = await stores.Runtime.TryAcquireStepLeaseAsync(runId, "a", "w", Hour);
                    Assert.True(await stores.Runtime.ReleaseStepLeaseAsync(lease!));
                    break;
                case "cancelled" or "run cancelled": Assert.True(await stores.Control.RequestCancelAsync(runId, "test")); break;
                case "timed out": Assert.True(await stores.Control.MarkTimedOutAsync(runId, "test")); break;
                case "deadline passed": await stores.Control.ExtendDeadlineAsync(runId, DateTimeOffset.UtcNow.AddMinutes(-5)); break;
                case "deadline ahead": await stores.Control.ExtendDeadlineAsync(runId, DateTimeOffset.UtcNow.AddMinutes(5)); break;
                case "parked": break;
                default: throw new InvalidOperationException(part);
            }
        }

        if (state.EndsWith("parked", StringComparison.Ordinal))
        {
            var other = await StartParkedAsync(stores);
            (flowId, runId, hadPark) = (other.FlowId, other.RunId, true);
            await stores.Control.RequestCancelAsync(runId, "test");
        }

        // Act
        var result = await stores.Pins.ParkStepAsync(Park(flowId, runId));

        // Assert
        Assert.Equal(expected, result);
        Assert.Equal(expected == ParkStepResult.Parked || hadPark, await stores.Pins.GetParkIdAsync(runId, "a") is not null);
    }

    [Fact]
    public async Task ParkedStep_KeepsItsRunOpen_AlsoWithoutALedgerRow()
    {
        // Arrange
        var stores = CreateStores();
        var (_, runId) = await StartParkedAsync(stores);

        // Act
        var completed = await stores.Run.TryCompleteRunAsync(new RunCompletion(runId, "Succeeded") { DecidedOn = new Dictionary<string, StepStatus>() });

        // Assert
        Assert.False(completed);
        Assert.Contains("a", await stores.Run.GetDispatchedStepKeysAsync(runId));
        Assert.DoesNotContain(await stores.Run.LeaseUnsentDispatchesAsync(TimeSpan.Zero, 1000), row => row.RunId == runId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OtherSweeps_LeaveAParkedStepAlone_UntilItsParkIsOver(bool expiredLease)
    {
        // Arrange
        var stores = CreateStores();
        var (flowId, runId) = await StartAsync(stores);
        Assert.True(await stores.Run.TryRecordDispatchAsync(runId, "a"));
        if (expiredLease)
        {
            await stores.Runtime.TryAcquireStepLeaseAsync(runId, "a", "w", TimeSpan.FromMilliseconds(1));
            await Task.Delay(20);
        }

        async Task<bool> IsSweptAsync() => expiredLease
            ? (await stores.Runtime.LeaseExpiredStepLeasesAsync(TimeSpan.Zero, 1000)).Any(row => row.RunId == runId)
            : (await stores.Run.LeaseUnsentDispatchesAsync(TimeSpan.Zero, 1000)).Any(row => row.RunId == runId);
        Assert.Equal(ParkStepResult.Parked, await stores.Pins.ParkStepAsync(Park(flowId, runId)));

        // Act
        var whileParked = await IsSweptAsync();
        await stores.Pins.ClearParkAsync(runId, "a", null);
        var afterwards = await IsSweptAsync();

        // Assert
        Assert.False(whileParked);
        Assert.True(afterwards);
        Assert.Null(await stores.Pins.GetParkIdAsync(runId, "a"));
        Assert.False((await stores.Pins.GetRunPinAsync(runId)).HasParks);
    }

    [Fact]
    public async Task Lease_LeavesOutOtherFlowsAndRunningSteps()
    {
        // Arrange
        var stores = CreateStores();
        var (flowId, runId) = await StartParkedAsync(stores);
        await stores.Pins.ParkStepAsync(Park(flowId, runId, "b"));
        await StartParkedAsync(stores);
        await stores.Runtime.TryAcquireStepLeaseAsync(runId, "b", "w", Hour);

        // Act
        var due = await LeaseAsync(stores, flowId);
        var none = await stores.Pins.LeaseDueParksAsync([], AtOnce, 100);

        // Assert
        Assert.Equal([(runId, "a")], due.Select(park => (park.RunId, park.StepKey)));
        Assert.DoesNotContain(none, park => park.RunId == runId);
        Assert.NotNull(await stores.Pins.GetParkIdAsync(runId, "b"));
    }

    [Fact]
    public async Task Lease_ReturnsAtMostWhatWasAskedFor_AndTheRestNext()
    {
        // Arrange
        var stores = CreateStores();
        var (flowId, runId) = await StartAsync(stores);
        for (var i = 0; i < 5; i++)
        {
            await stores.Pins.ParkStepAsync(Park(flowId, runId, $"s{i}"));
        }

        // Act
        var first = await stores.Pins.LeaseDueParksAsync([flowId], Later, 3);
        var second = await stores.Pins.LeaseDueParksAsync([flowId], Later, 3);

        // Assert
        Assert.Equal((3, 2), (first.Count, second.Count));
        Assert.Equal(5, first.Concat(second).Select(park => park.StepKey).Distinct().Count());
    }

    [Fact]
    public async Task Lease_DeletesTheParkOfAStepThatIsOver_AndKeepsItsLedgerRow()
    {
        // Arrange
        var stores = CreateStores();
        var (_, runId) = await StartParkedAsync(stores);
        await stores.Runtime.TryClaimStepAsync(runId, "a");
        await stores.Run.RecordStepStartAsync(runId, "a", "Work", null, null);
        await stores.Run.RecordStepCompleteAsync(runId, "a", "Succeeded", null, null);

        // Act - by a host that does not even know the flow
        var due = await stores.Pins.LeaseDueParksAsync([Guid.NewGuid()], AtOnce, 100);

        // Assert
        Assert.DoesNotContain(due, park => park.RunId == runId);
        Assert.Null(await stores.Pins.GetParkIdAsync(runId, "a"));
        Assert.True(await stores.Run.IsStepDispatchedAsync(runId, "a"));
    }

    [Fact]
    public async Task Lease_WhenTheRunWasClosedOverAParkedStep_DeletesTheLedgerRowToo_SoThatARetryCanEndTheRun()
    {
        // Arrange
        var stores = CreateStores();
        var (flowId, runId) = await StartParkedAsync(stores);
        await stores.Run.TryRecordDispatchAsync(runId, "bad");
        await stores.Runtime.TryClaimStepAsync(runId, "bad");
        await stores.Run.RecordStepStartAsync(runId, "bad", "Work", null, null);
        await stores.Run.RecordStepCompleteAsync(runId, "bad", "Failed", null, "boom");
        Assert.True(await stores.Run.TryCompleteRunAsync(new RunCompletion(runId, "Cancelled") { IgnoresUnstartedSteps = true }));

        // Act
        var due = await LeaseAsync(stores, flowId);

        // Assert
        Assert.Empty(due);
        Assert.Null(await stores.Pins.GetParkIdAsync(runId, "a"));
        Assert.Equal(["bad"], await stores.Run.GetDispatchedStepKeysAsync(runId));
    }

    [Fact]
    public async Task Lease_WhenTheOnlyStepOfACancelledRunWasParked_KeepsTheLedgerRow_SoThatTheRunCountsAsStarted()
    {
        // Arrange
        var stores = CreateStores();
        var (flowId, runId) = await StartParkedAsync(stores);
        Assert.True(await stores.Control.TryRegisterIdempotencyKeyAsync(flowId, "manual", "delivery-1", runId));
        Assert.True(await stores.Run.TryCompleteRunAsync(new RunCompletion(runId, "Cancelled") { IgnoresUnstartedSteps = true }));

        // Act
        await LeaseAsync(stores, flowId);
        var owner = await stores.Control.TryTakeOverStaleIdempotencyKeyAsync(flowId, "manual", "delivery-1", runId, Guid.NewGuid(), TimeSpan.Zero);

        // Assert
        Assert.Null(await stores.Pins.GetParkIdAsync(runId, "a"));
        Assert.Equal(runId, owner);
    }

    [Fact]
    public async Task Wake_MakesAParkDue_Once()
    {
        // Arrange
        var stores = CreateStores();
        var (flowId, runId) = await StartParkedAsync(stores);
        Assert.Single(await LeaseAsync(stores, flowId, Later));

        // Act
        await stores.Pins.WakeParksAsync(runId);
        var woken = await LeaseAsync(stores, flowId, Later);
        await stores.Pins.WakeParksAsync(runId);
        var again = await LeaseAsync(stores, flowId, Later);

        // Assert
        Assert.Single(woken);
        Assert.Empty(again);
    }

    [Fact]
    public async Task Report_ComesOnce_AndTheListHasUnreportedParksOnRequest()
    {
        // Arrange
        var stores = CreateStores();
        var (flowId, runId) = await StartParkedAsync(stores);
        var reporting = AtOnce with { ReportAfter = TimeSpan.Zero };
        static async Task<BlockedStep?> FindAsync(FrontierStores stores, Guid runId, bool all)
            => (await stores.Pins.GetBlockedRunsAsync(all, 10_000)).Items.SingleOrDefault(item => item.RunId == runId);

        // Act
        var early = Assert.Single(await LeaseAsync(stores, flowId));
        var hidden = await FindAsync(stores, runId, all: false);
        var unreported = await FindAsync(stores, runId, all: true);
        var first = Assert.Single(await LeaseAsync(stores, flowId, reporting));
        var second = Assert.Single(await LeaseAsync(stores, flowId, reporting));
        var shown = await FindAsync(stores, runId, all: false);
        var page = await stores.Pins.GetBlockedRunsAsync(true, 0);
        var (_, otherRunId) = await StartParkedAsync(stores);
        var ofRun = await stores.Pins.GetBlockedRunsAsync(false, 10, runId);
        var ofOther = (await stores.Pins.GetBlockedRunsAsync(false, 10, otherRunId), await stores.Pins.GetBlockedRunsAsync(true, 10, otherRunId));
        await stores.Run.CompleteRunAsync(runId, "Cancelled");

        // Assert
        Assert.Equal((false, true, false), (early.ReportNow, first.ReportNow, second.ReportNow));
        Assert.Null(hidden);
        Assert.Equal((flowId, "a", RunBlockedReason.MissingHandler, "Gone", false), (unreported!.FlowId, unreported.StepKey, unreported.Reason, unreported.Detail, unreported.IsReported));
        Assert.True(shown!.IsReported);
        Assert.True(shown.FirstParkedAt > DateTimeOffset.UtcNow.AddHours(-1));
        Assert.True(page.TotalCount > 0);
        Assert.Empty(page.Items);
        Assert.Equal((1, runId), (ofRun.TotalCount, Assert.Single(ofRun.Items).RunId));
        Assert.Equal((0, 1, otherRunId), (ofOther.Item1.TotalCount, ofOther.Item2.TotalCount, Assert.Single(ofOther.Item2.Items).RunId));
        Assert.Null(await FindAsync(stores, runId, all: true));
    }

    [Fact]
    public async Task Retention_RemovesTheParksOfTheRun()
    {
        // Arrange
        var stores = CreateStores();
        var (_, runId) = await StartParkedAsync(stores);
        await stores.Run.CompleteRunAsync(runId, "Cancelled");

        // Act
        await ((IFlowRetentionStore)stores.Run).CleanupAsync(DateTimeOffset.UtcNow.AddMinutes(5), CancellationToken.None);

        // Assert
        Assert.Null(await stores.Pins.GetParkIdAsync(runId, "a"));
        Assert.Equal(default, await stores.Pins.GetRunPinAsync(runId));
    }

    // ── races ──────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Race_ParkingAndCompleting_NeverClosesTheRunOverTheStep()
    {
        // Arrange
        var stores = CreateStores();
        for (var i = 0; i < Repetitions; i++)
        {
            var (flowId, runId) = await StartAsync(stores);
            var completion = new RunCompletion(runId, "Succeeded") { DecidedOn = new Dictionary<string, StepStatus>() };

            // Act
            var park = Task.Run(() => stores.Pins.ParkStepAsync(Park(flowId, runId)));
            var completed = Task.Run(() => stores.Run.TryCompleteRunAsync(completion));

            // Assert
            Assert.Equal(await park == ParkStepResult.Parked, !await completed);
        }
    }

    [Fact]
    public async Task Race_ParkingAndRetrying_LeavesOnePark()
    {
        // Arrange
        var stores = CreateStores();
        for (var i = 0; i < Repetitions; i++)
        {
            var (flowId, runId) = await StartAsync(stores);
            await stores.Run.TryRecordDispatchAsync(runId, "a");
            await stores.Runtime.TryClaimStepAsync(runId, "a");
            await stores.Run.RecordStepStartAsync(runId, "a", "Work", null, null);
            await stores.Run.RecordStepCompleteAsync(runId, "a", "Failed", null, "boom");

            // Act
            var park = Task.Run(() => stores.Pins.ParkStepAsync(Park(flowId, runId)));
            var retry = Task.Run(() => stores.Run.TryRetryStepAsync(new StepRetry(runId, "a")));

            // Assert - before the retry the step is over, after it nobody has it
            Assert.Equal(StepRetryReset.ResetAndRecorded, await retry);
            Assert.True(await park is ParkStepResult.StepFinished or ParkStepResult.Parked);
            Assert.True(await stores.Run.IsStepDispatchedAsync(runId, "a"));
        }
    }

    [Fact]
    public async Task Race_ManySweeps_GiveEachParkToOne()
    {
        // Arrange
        var stores = CreateStores();
        var (flowId, runId) = await StartAsync(stores);
        for (var i = 0; i < 40; i++)
        {
            await stores.Pins.ParkStepAsync(Park(flowId, runId, $"s{i}"));
        }

        // Act - each sweep goes on until it finds nothing; one can skip a row another is just taking
        var taken = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            var mine = new List<DuePark>();
            while (await stores.Pins.LeaseDueParksAsync([flowId], Later, 3) is { Count: > 0 } batch)
            {
                mine.AddRange(batch);
            }

            return mine;
        })));
        var rest = await stores.Pins.LeaseDueParksAsync([flowId], Later, 100);

        // Assert
        Assert.Equal(40, taken.SelectMany(parks => parks).Concat(rest).Count());
        Assert.Equal(40, taken.SelectMany(parks => parks).Concat(rest).Select(park => park.StepKey).Distinct().Count());
    }

    [Fact]
    public async Task Race_EverythingAtOnce_NeverFails()
    {
        // Arrange - what replicas do to one run around a park: none of it may end as a deadlock victim.
        var stores = CreateStores();
        for (var i = 0; i < Repetitions; i++)
        {
            var (flowId, runId) = await StartAsync(stores);
            await stores.Run.TryRecordDispatchAsync(runId, "a");
            await stores.Pins.ParkStepAsync(Park(flowId, runId, "b"));

            // Act
            var error = await Record.ExceptionAsync(() => Task.WhenAll(
                Task.Run(() => stores.Pins.ParkStepAsync(Park(flowId, runId))),
                Task.Run(async () => await stores.Pins.TryClaimParkedStepAsync(runId, "b", (await stores.Pins.GetParkIdAsync(runId, "b")).GetValueOrDefault(), "w", Hour)),
                Task.Run(() => stores.Pins.LeaseDueParksAsync([flowId], AtOnce, 10)),
                Task.Run(() => stores.Pins.TryUnpinRunAsync(runId, HashA)),
                Task.Run(() => stores.Pins.WakeParksAsync(runId)),
                Task.Run(async () =>
                {
                    if (await stores.Runtime.TryAcquireStepLeaseAsync(runId, "a", "w", Hour) is { } lease)
                    {
                        await stores.Run.RecordStepStartAsync(runId, "a", "Work", null, null);
                        await stores.Pins.ClearParkAsync(runId, "a", lease);
                        await stores.Runtime.TryRecordLeasedStepCompleteAsync(lease, "Failed", null, "boom");
                    }
                }),
                Task.Run(() => stores.Runtime.TryRecordSkippedStepAsync(new StepSkip(runId, "c", "Work", "test"))),
                Task.Run(() => stores.Run.TryCompleteRunAsync(new RunCompletion(runId, "Succeeded") { DecidedOn = new Dictionary<string, StepStatus>() }))));

            // Assert
            Assert.Null(error);
        }
    }
}
