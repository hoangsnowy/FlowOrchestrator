using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.Testing.Shared;

/// <summary>
/// The contract of the conditional writes of 2.1, run unchanged against every built-in store: a step is skipped only while
/// the reason holds (<see cref="IFlowRunRuntimeStore.TryRecordSkippedStepAsync"/>), a run is completed only while its steps
/// are the ones the decision was based on (<see cref="IFlowRunStore.TryCompleteRunAsync"/>), and an operator's retry changes
/// everything it has to change at once (<see cref="IFlowRunStore.TryRetryStepAsync"/>). Since 2.2 also the start of an attempt
/// (<see cref="IFlowRunStore.TryRecordLeasedStepStartAsync"/>), which only the holder of the step's lease records.
/// </summary>
public abstract partial class RunTransitionStoreContract
{
    private const string Reason = StepSkipReasons.PrerequisitesUnmet;

    /// <summary>Repetitions of each race; enough to land both orders many times.</summary>
    protected virtual int Repetitions => 60;

    /// <summary>Creates the backend's stores over a migrated database.</summary>
    internal abstract FrontierStores CreateStores();

    /// <summary>How many deadlocks the server has resolved so far; <c>0</c> for a store that cannot tell.</summary>
    protected virtual Task<long> DeadlocksAsync() => Task.FromResult(0L);

    /// <summary>Waits until a lease of no length, taken just now, is over on the store's clock. That of SQL Server on Linux only moves on every 4 ms.</summary>
    protected virtual Task WaitForTheClockAsync() => Task.Delay(20, TestContext.Current.CancellationToken);

    private static StepSkip Skip(Guid runId, string key = "b", bool takeOver = false) => new(runId, key, "Work", Reason)
    {
        RuledOutBy = new StepPrerequisite("a", StepStatus.Failed),
        TakesOverAbandonedClaim = takeOver
    };

    /// <summary>A run whose step <c>a</c> has failed.</summary>
    private static async Task<Guid> StartWithFailedStepAsync(FrontierStores stores, bool sent = true)
    {
        var runId = Guid.NewGuid();
        await stores.Run.StartRunAsync(Guid.NewGuid(), "Transitions", runId, "manual", null, null);
        await EndAsync(stores, runId, "a", StepStatus.Failed, sent);
        return runId;
    }

    private static async Task EndAsync(FrontierStores stores, Guid runId, string key, StepStatus status, bool sent = true)
    {
        if (sent)
        {
            Assert.True(await stores.Run.TryRecordDispatchAsync(runId, key));
        }

        Assert.True(await stores.Runtime.TryClaimStepAsync(runId, key));
        await stores.Run.RecordStepStartAsync(runId, key, "Work", null, null);
        await stores.Run.RecordStepCompleteAsync(runId, key, status.ToString(), null, status == StepStatus.Failed ? "boom" : null);
    }

    private static Dictionary<string, StepStatus> Steps(params (string Key, StepStatus Status)[] steps)
        => steps.ToDictionary(step => step.Key, step => step.Status, StringComparer.Ordinal);

    /// <summary>The retry of an operator: at once, or as a replica of 2.0 does it, in two transactions.</summary>
    private static async Task RetryAsync(FrontierStores stores, Guid runId, bool atOnce, params string[] dependents)
    {
        if (atOnce)
        {
            Assert.Equal(StepRetryReset.ResetAndRecorded, await stores.Run.TryRetryStepAsync(new StepRetry(runId, "a") { Dependents = dependents }));
            return;
        }

        Assert.True(await stores.Run.RetryStepAsync(runId, "a"));
        await stores.Run.ResetCascadeSkippedDependentsAsync(runId, dependents);
    }

    private static async Task<string?> StatusAsync(FrontierStores stores, Guid runId, string key)
        => (await stores.Runtime.GetStepStatusesAsync(runId, [key])).TryGetValue(key, out var status) ? status.ToString() : null;

    /// <summary>
    /// Texts of errors that a database can refuse: a NUL, as native code puts it at the end of a message, and half of an emoji, where somebody has cut a text. By name: xunit does not hand
    /// on such a text as it is.
    /// </summary>
    private static readonly Dictionary<string, (string Text, string Kept)> TextsOfErrors = new()
    {
        ["NUL"] = ("native\0", "native"),
        ["cut at the end"] = ("cut \ud83d", "cut "),
        ["cut at the start"] = ("\udc00 begins with a half", " begins with a half"),
        ["whole"] = ("plain \ud83d\ude80 text", "plain \ud83d\ude80 text")
    };

    [Theory]
    [InlineData("NUL")]
    [InlineData("cut at the end")]
    [InlineData("cut at the start")]
    [InlineData("whole")]
    public async Task ErrorOfAStep_IsRecordedWhateverItsTextIs(string text)
    {
        // Arrange
        var (error, kept) = TextsOfErrors[text];
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        await stores.Run.RecordStepStartAsync(runId, "b", "Work", null, null);
        var lease = await stores.Runtime.TryAcquireStepLeaseAsync(runId, "c", "worker", TimeSpan.FromMinutes(5));
        await stores.Run.TryRecordLeasedStepStartAsync(lease!, "Work", null, null, null);
        await stores.Run.RecordStepStartAsync(runId, "d", "Work", null, null);

        // Act
        await stores.Run.RecordStepCompleteAsync(runId, "b", "Failed", null, error);
        var isLeasedRecorded = await stores.Runtime.TryRecordLeasedStepCompleteAsync(lease!, "Failed", null, error);
        var isRunningRecorded = await stores.Run.TryCompleteRunningStepAsync(runId, "d", "Failed", null, error);
        await stores.Runtime.RecordSkippedStepAsync(runId, "e", "Work", error);
        await stores.Control.ConfigureRunAsync(runId, Guid.NewGuid(), "manual", null, null);
        var isCancelled = await stores.Control.RequestCancelAsync(runId, error);

        // Assert
        Assert.True(isLeasedRecorded && isRunningRecorded && isCancelled);
        var steps = (await stores.Run.GetRunDetailAsync(runId))!.Steps!.ToDictionary(s => s.StepKey);
        Assert.All(["b", "c", "d"], key => Assert.Equal("Failed", steps[key].Status));
        Assert.All(["b", "c", "d", "e"], key => Assert.Contains(kept, steps[key].ErrorMessage, StringComparison.Ordinal));
        Assert.Contains(kept, (await stores.Control.GetRunControlAsync(runId))!.CancelReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Start_ByTheHolderOfTheLease_WritesTheRowAndTheAttempt()
    {
        // Arrange
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        var lease = await stores.Runtime.TryAcquireStepLeaseAsync(runId, "b", "worker", TimeSpan.FromMinutes(5));

        // Act
        var recorded = await stores.Run.TryRecordLeasedStepStartAsync(lease!, "Work", """{"v":1}""", "job-1", "server-1");

        // Assert
        Assert.True(recorded);
        var step = (await stores.Run.GetRunDetailAsync(runId))!.Steps!.Single(s => s.StepKey == "b");
        Assert.Equal(("Running", "Work", """{"v":1}""", "job-1", 1), (step.Status, step.StepType, step.InputJson, step.JobId, step.AttemptCount));
        Assert.Null(step.CompletedAt);
        var attempt = Assert.Single(step.Attempts!);
        Assert.Equal(("Running", """{"v":1}""", "job-1", "server-1"), (attempt.Status, attempt.InputJson, attempt.JobId, attempt.ServerId));
        Assert.True(await stores.Runtime.TryRecordLeasedStepCompleteAsync(lease!, "Succeeded", null, null));
    }

    [Theory]
    [InlineData("taken over")]
    [InlineData("taken over and finished")]
    [InlineData("released")]
    [InlineData("released and claimed again")]
    [InlineData("finished and retried")]
    public async Task Start_IsRefused_AndChangesNothing_WhenTheLeaseIsNoLongerTheStepsOwn(string meanwhile)
    {
        // Arrange
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        var isRetried = meanwhile == "finished and retried";
        var lease = await stores.Runtime.TryAcquireStepLeaseAsync(runId, "b", "slow worker", meanwhile.StartsWith("taken", StringComparison.Ordinal) ? TimeSpan.Zero : TimeSpan.FromMinutes(5));
        await Task.Delay(20, TestContext.Current.CancellationToken);
        if (isRetried)
        {
            await stores.Run.RecordStepStartAsync(runId, "b", "Work", null, null);
            Assert.True(await stores.Runtime.TryRecordLeasedStepCompleteAsync(lease!, "Failed", null, "boom"));
            Assert.Equal(StepRetryReset.ResetAndRecorded, await stores.Run.TryRetryStepAsync(new StepRetry(runId, "b") { Dependents = [] }));
        }
        else if (meanwhile.StartsWith("released", StringComparison.Ordinal))
        {
            Assert.True(await stores.Runtime.ReleaseStepLeaseAsync(lease!));
        }

        if (meanwhile is not ("released" or "finished and retried"))
        {
            var next = await stores.Runtime.TryAcquireStepLeaseAsync(runId, "b", "other worker", TimeSpan.FromMinutes(5));
            Assert.True(await stores.Run.TryRecordLeasedStepStartAsync(next!, "Work", null, "job-2", "server-2"));
            if (meanwhile == "taken over and finished")
            {
                Assert.True(await stores.Runtime.TryRecordLeasedStepCompleteAsync(next!, "Succeeded", """{"ok":true}""", null));
            }
        }

        var before = await RowAsync();

        // Act
        var recorded = await stores.Run.TryRecordLeasedStepStartAsync(lease!, "Other", """{"late":1}""", "job-1", "server-1");

        // Assert
        Assert.False(recorded);
        Assert.Equal(before, await RowAsync());

        async Task<object?> RowAsync()
            => (await stores.Run.GetRunDetailAsync(runId))!.Steps!.SingleOrDefault(s => s.StepKey == "b") is { } step
                ? (step.Status, step.StepType, step.InputJson, step.OutputJson, step.JobId, step.AttemptCount, step.StartedAt, step.CompletedAt)
                : null;
    }

    [Theory]
    [InlineData("Succeeded", false)]
    [InlineData("Failed", false)]
    [InlineData("Skipped", false)]
    [InlineData("Pending", true)]
    [InlineData("Running", true)]
    public async Task Start_OfAStepThatIsOver_IsRefused_ThoughTheLeaseIsTheStepsOwn(string status, bool expected)
    {
        // Arrange - a loop that is being retried is ended by the last of its children, which does not hold its lease
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        await stores.Run.RecordStepStartAsync(runId, "b", "Work", null, null);
        if (status != "Running")
        {
            await stores.Run.RecordStepCompleteAsync(runId, "b", status, null, null);
        }

        var lease = await stores.Runtime.TryAcquireStepLeaseAsync(runId, "b", "worker", TimeSpan.FromMinutes(5));

        // Act
        var recorded = await stores.Run.TryRecordLeasedStepStartAsync(lease!, "Work", null, null, null);

        // Assert
        Assert.Equal(expected, recorded);
        Assert.Equal(expected ? "Running" : status, await StatusAsync(stores, runId, "b"));
    }

    [Fact]
    public async Task StartAndEndOfALoopAtOnce_TheLoopIsNotOpenedAgain()
    {
        // Arrange
        var stores = CreateStores();
        var deadlocks = await DeadlocksAsync();
        var startedFirst = 0;

        for (var i = 0; i < Repetitions; i++)
        {
            var runId = await StartWithFailedStepAsync(stores);
            await stores.Run.RecordStepStartAsync(runId, "b", "ForEach", null, null);
            var lease = await stores.Runtime.TryAcquireStepLeaseAsync(runId, "b", "retry", TimeSpan.FromMinutes(5));

            // Act
            var start = Task.Run(() => stores.Run.TryRecordLeasedStepStartAsync(lease!, "ForEach", null, null, null));
            var end = Task.Run(() => stores.Run.TryCompleteRunningStepAsync(runId, "b", "Succeeded", null, null));
            await Task.WhenAll(start, end);

            // Assert - whichever came first, the loop is over
            Assert.True(await end);
            Assert.Equal("Succeeded", await StatusAsync(stores, runId, "b"));
            startedFirst += await start ? 1 : 0;
        }

        Assert.Equal(deadlocks, await DeadlocksAsync());
        TestContext.Current.TestOutputHelper?.WriteLine($"{startedFirst} of {Repetitions} starts came first.");
    }

    [Fact]
    public async Task StartEndAndRetryAtOnce_NoneWaitsForTheOthersForEver()
    {
        // Arrange
        var stores = CreateStores();
        for (var i = 0; i < Repetitions; i++)
        {
            var runId = await StartWithFailedStepAsync(stores);
            await stores.Run.RecordStepStartAsync(runId, "b", "ForEach", null, null);
            await stores.Run.RecordStepCompleteAsync(runId, "b", "Failed", null, "boom");
            var lease = await stores.Runtime.TryAcquireStepLeaseAsync(runId, "b", "worker", TimeSpan.FromMinutes(5));

            // Act
            var calls = new[]
            {
                Task.Run(() => (Task)stores.Run.TryRecordLeasedStepStartAsync(lease!, "ForEach", null, null, null)),
                Task.Run(() => (Task)stores.Run.TryRetryStepAsync(new StepRetry(runId, "b") { Dependents = [] })),
                Task.Run(() => (Task)stores.Run.TryCompleteRunningStepAsync(runId, "b", "Succeeded", null, null))
            };
            await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);

            // Assert - which of them won is a matter of luck
            Assert.Contains(await StatusAsync(stores, runId, "b"), new[] { "Running", "Failed", "Succeeded" });
        }

        // Start and retry lock the step and its lease in opposite orders, and the store repeats what SQL Server breaks off. Its counter follows some 20 ms later;
        // the next test must not take such a deadlock for one of its own.
        await Task.Delay(500, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StartAndTakeoverAtOnce_AStepThatIsFinishedStaysFinished()
    {
        // Arrange
        var stores = CreateStores();
        var refused = 0;
        var deadlocks = await DeadlocksAsync();

        for (var i = 0; i < Repetitions; i++)
        {
            var runId = await StartWithFailedStepAsync(stores);
            var slow = await stores.Runtime.TryAcquireStepLeaseAsync(runId, "b", "slow worker", TimeSpan.Zero);
            await WaitForTheClockAsync();

            // Act
            var late = Task.Run(() => stores.Run.TryRecordLeasedStepStartAsync(slow!, "Work", null, null, null));
            var other = Task.Run(async () =>
            {
                var lease = await stores.Runtime.TryAcquireStepLeaseAsync(runId, "b", "other worker", TimeSpan.FromMinutes(5));
                return await stores.Run.TryRecordLeasedStepStartAsync(lease!, "Work", null, null, null)
                    && await stores.Runtime.TryRecordLeasedStepCompleteAsync(lease!, "Succeeded", null, null);
            });
            await Task.WhenAll(late, other);

            // Assert
            Assert.True(await other);
            Assert.Equal("Succeeded", await StatusAsync(stores, runId, "b"));
            refused += await late ? 0 : 1;
        }

        Assert.Equal(deadlocks, await DeadlocksAsync());
        TestContext.Current.TestOutputHelper?.WriteLine($"{refused} of {Repetitions} late starts were refused.");
    }

    [Fact]
    public async Task JobIdOfADispatchThatWasReleasedMeanwhile_DoesNotBringItBack()
    {
        // Arrange - a fast step has been executed, and waits for its next check, before the worker that sent it notes the job id
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        Assert.True(await stores.Run.TryRecordDispatchAsync(runId, "b"));
        await stores.Run.ReleaseDispatchAsync(runId, "b");

        // Act
        await stores.Run.AnnotateDispatchAsync(runId, "b", "job-1");

        // Assert
        Assert.False(await stores.Run.IsStepDispatchedAsync(runId, "b"));
        Assert.True(await stores.Run.TryRecordDispatchAsync(runId, "b"));
        Assert.Contains("b", await stores.Run.GetDispatchedStepKeysAsync(runId));
    }

    [Theory]
    [InlineData("retried", false)]
    [InlineData("retried", true)]
    [InlineData("dispatched again", false)]
    [InlineData("dispatched again", true)]
    [InlineData("put back without a token", false)]
    [InlineData("put back without a token", true)]
    public async Task WhatIsSaidLateAboutADispatch_DoesNotTouchTheRecordOfTheNextOne(string meanwhile, bool isRelease)
    {
        // Arrange - the first worker has sent the step, or failed to, and is held up before it says so
        var stores = CreateStores();
        var runId = Guid.NewGuid();
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        await stores.Run.StartRunAsync(Guid.NewGuid(), "Transitions", runId, "manual", null, null);
        Assert.True(await stores.Run.TryRecordDispatchAsync(runId, "a", first, default));
        switch (meanwhile)
        {
            case "retried":
                Assert.True(await stores.Runtime.TryClaimStepAsync(runId, "a"));
                await stores.Run.RecordStepStartAsync(runId, "a", "Work", null, null);
                await stores.Run.RecordStepCompleteAsync(runId, "a", "Failed", null, "boom");
                Assert.Equal(StepRetryReset.ResetAndRecorded, await stores.Run.TryRetryStepAsync(new StepRetry(runId, "a") { DispatchToken = second }));
                break;
            default:
                await stores.Run.ReleaseDispatchAsync(runId, "a");
                Assert.True(meanwhile == "dispatched again"
                    ? await stores.Run.TryRecordDispatchAsync(runId, "a", second, default)
                    : await stores.Run.TryRecordDispatchAsync(runId, "a"));
                break;
        }

        // Act
        await (isRelease ? stores.Run.ReleaseDispatchAsync(runId, "a", first, default) : stores.Run.AnnotateDispatchAsync(runId, "a", first, "job-1", default));

        // Assert - the sweep still finds the step, and what the next one says counts
        var unsent = await UnsentAsync(stores, runId);
        Assert.NotNull(unsent);
        Assert.NotEqual(first, unsent.DispatchToken);
        Assert.Equal(meanwhile != "put back without a token", unsent.DispatchToken == second);
        await stores.Run.AnnotateDispatchAsync(runId, "a", unsent.DispatchToken, "job-2", default);
        Assert.Null(await UnsentAsync(stores, runId));
        Assert.True(await stores.Run.IsStepDispatchedAsync(runId, "a"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARowTheSweepHasLeased_IsStillTheOneOfItsFirstSender(bool isSentByTheSweep)
    {
        // Arrange - the queue takes minutes over the step, and the sweep takes the row
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        var token = Guid.NewGuid();
        Assert.True(await stores.Run.TryRecordDispatchAsync(runId, "b", token, default));
        var leased = await UnsentAsync(stores, runId);
        if (isSentByTheSweep)
        {
            await stores.Run.AnnotateDispatchAsync(runId, "b", leased!.DispatchToken, "job of the sweep", default);
        }

        // Act - the queue refuses it after all, or takes it
        await stores.Run.ReleaseDispatchAsync(runId, "b", token, default);
        var isKept = await stores.Run.IsStepDispatchedAsync(runId, "b");
        _ = await stores.Run.TryRecordDispatchAsync(runId, "b", token, default);
        await stores.Run.AnnotateDispatchAsync(runId, "b", token, "job", default);

        // Assert
        Assert.Equal(token, leased?.DispatchToken);
        Assert.Equal(isSentByTheSweep, isKept);
        Assert.Null(await UnsentAsync(stores, runId));
    }

    [Fact]
    public async Task ARowWithoutAToken_IsGivenOneByTheLease_AndKeepsIt()
    {
        // Arrange - as a host of 2.1 records it
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        Assert.True(await stores.Run.TryRecordDispatchAsync(runId, "b"));

        // Act
        var first = await UnsentAsync(stores, runId);
        var second = await UnsentAsync(stores, runId);

        // Assert
        Assert.NotNull(first);
        Assert.NotEqual(Guid.Empty, first.DispatchToken);
        Assert.Equal(first, second);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARenewedRecord_IsThatOfTheNextDispatch_AndNotSentYet(bool isThere)
    {
        // Arrange - a waits for its next check
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        if (isThere)
        {
            Assert.True(await stores.Run.TryRecordDispatchAsync(runId, "b", first, default));
            await stores.Run.AnnotateDispatchAsync(runId, "b", first, "job of this check", default);
        }

        // Act
        var renewed = await stores.Run.RenewDispatchAsync(runId, "b", second, default);
        await stores.Run.AnnotateDispatchAsync(runId, "b", first, "late", default);
        var unsent = await UnsentAsync(stores, runId);
        await stores.Run.AnnotateDispatchAsync(runId, "b", second, "job of the next check", default);

        // Assert
        Assert.True(renewed);
        Assert.Equal(second, unsent?.DispatchToken);
        Assert.Null(await UnsentAsync(stores, runId));
        Assert.Contains("b", await stores.Run.GetDispatchedStepKeysAsync(runId));
    }

    [Fact]
    public async Task ARecordThatIsRenewed_IsThereAtEveryMoment()
    {
        // Arrange - workers that would send the step if they found no record of it
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        Assert.True(await stores.Run.TryRecordDispatchAsync(runId, "b", Guid.NewGuid(), default));
        using var isOver = new CancellationTokenSource();
        var others = Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
        {
            var (tries, gaps) = (0, 0);
            while (!isOver.IsCancellationRequested || tries == 0)
            {
                tries++;
                gaps += await stores.Run.TryRecordDispatchAsync(runId, "b", Guid.NewGuid(), default) ? 1 : 0;
            }

            return gaps;
        })).ToArray();

        // Act
        var renewed = 0;
        for (var i = 0; i < Repetitions; i++)
        {
            renewed += await stores.Run.RenewDispatchAsync(runId, "b", Guid.NewGuid(), default) ? 1 : 0;
        }

        await isOver.CancelAsync();
        var gaps = await Task.WhenAll(others);

        // Assert
        Assert.Equal(Repetitions, renewed);
        Assert.All(gaps, count => Assert.Equal(0, count));
    }

    [Fact]
    public async Task ARenewal_WhereThereIsNoRecordYet_AndAFirstDispatchAtOnce_LeaveTheRecordOfTheRenewal()
    {
        // Arrange
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        for (var i = 0; i < Repetitions; i++)
        {
            var key = $"s{i}";
            var token = Guid.NewGuid();

            // Act - either order is right, and neither may fail
            var others = Enumerable.Range(0, 3).Select(_ => Task.Run(() => stores.Run.TryRecordDispatchAsync(runId, key, Guid.NewGuid(), default))).ToList();
            var renewal = Task.Run(() => stores.Run.RenewDispatchAsync(runId, key, token, default));
            var first = await Task.WhenAll(others);

            // Assert
            Assert.True(await renewal);
            Assert.True(first.Count(won => won) <= 1);
            await stores.Run.ReleaseDispatchAsync(runId, key, token, default);
            Assert.False(await stores.Run.IsStepDispatchedAsync(runId, key));
        }
    }

    /// <summary>The run's row that the sweep finds, and leases.</summary>
    private static async Task<UnsentDispatch?> UnsentAsync(FrontierStores stores, Guid runId)
        => (await stores.Run.LeaseUnsentDispatchesAsync(TimeSpan.Zero, 10_000, TestContext.Current.CancellationToken)).SingleOrDefault(row => row.RunId == runId);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatIsSaidAboutADispatch_CountsForItsOwnRecord_AndWithoutATokenForAny(bool hasToken)
    {
        // Arrange
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        var token = Guid.NewGuid();
        Assert.True(await stores.Run.TryRecordDispatchAsync(runId, "b", token, default));
        Assert.False(await stores.Run.TryRecordDispatchAsync(runId, "b", Guid.NewGuid(), default));

        // Act
        await (hasToken ? stores.Run.ReleaseDispatchAsync(runId, "b", token, default) : stores.Run.ReleaseDispatchAsync(runId, "b"));
        var isReleased = await stores.Run.TryRecordDispatchAsync(runId, "b", token, default);
        await (hasToken ? stores.Run.AnnotateDispatchAsync(runId, "b", token, "job", default) : stores.Run.AnnotateDispatchAsync(runId, "b", "job"));
        var unsent = await UnsentAsync(stores, runId);
        var isKept = await stores.Run.IsStepDispatchedAsync(runId, "b");
        await stores.Run.ReleaseDispatchAsync(runId, "b");

        // Assert
        Assert.True(isReleased);
        Assert.Null(unsent);
        Assert.True(isKept);
        Assert.False(await stores.Run.IsStepDispatchedAsync(runId, "b"));
        Assert.DoesNotContain("b", await stores.Run.GetDispatchedStepKeysAsync(runId));
        Assert.True(await stores.Run.TryRecordDispatchAsync(runId, "b", Guid.NewGuid(), default));
    }

    [Fact]
    public async Task Skip_WritesTheRowTheAttemptAndTheClaim_Once()
    {
        // Arrange
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        var skip = Skip(runId) with { EvaluationTraceJson = """{"expression":"1 == 2"}""" };

        // Act
        var first = await stores.Runtime.TryRecordSkippedStepAsync(skip);
        var second = await stores.Runtime.TryRecordSkippedStepAsync(skip with { TakesOverAbandonedClaim = true });

        // Assert
        Assert.True(first);
        Assert.False(second);
        Assert.True(await stores.Runtime.IsStepClaimedAsync(runId, "b"));
        var step = (await stores.Run.GetRunDetailAsync(runId))!.Steps!.Single(s => s.StepKey == "b");
        Assert.Equal(("Skipped", Reason, "Work", 1), (step.Status, step.ErrorMessage, step.StepType, step.AttemptCount));
        Assert.NotNull(step.CompletedAt);
        Assert.Equal(skip.EvaluationTraceJson, step.EvaluationTraceJson);
        var attempt = Assert.Single(step.Attempts!);
        Assert.Equal(("Skipped", Reason, skip.EvaluationTraceJson), (attempt.Status, attempt.ErrorMessage, attempt.EvaluationTraceJson));
    }

    [Fact]
    public async Task Skip_IsRefused_AndLeavesNoClaim_WhenThePrerequisiteHasBeenReopened()
    {
        // Arrange
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        Assert.True(await stores.Run.RetryStepAsync(runId, "a"));

        // Act
        var recorded = await stores.Runtime.TryRecordSkippedStepAsync(Skip(runId));
        var unknownPrerequisite = await stores.Runtime.TryRecordSkippedStepAsync(
            Skip(runId) with { RuledOutBy = new StepPrerequisite("missing", StepStatus.Skipped) });

        // Assert
        Assert.False(recorded);
        Assert.False(unknownPrerequisite);
        Assert.Null(await StatusAsync(stores, runId, "b"));
        Assert.NotNull(await stores.Runtime.TryAcquireStepLeaseAsync(runId, "b", "worker", TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task Skip_IsRefused_WhenTheStepWaitsForItsNextPoll()
    {
        // Arrange - a waiting step has a row and no claim.
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        await stores.Run.RecordStepStartAsync(runId, "b", "Work", null, null);
        await stores.Run.RecordStepCompleteAsync(runId, "b", "Pending", null, null);

        // Act
        var recorded = await stores.Runtime.TryRecordSkippedStepAsync(Skip(runId, takeOver: true));

        // Assert
        Assert.False(recorded);
        Assert.Equal("Pending", await StatusAsync(stores, runId, "b"));
        Assert.False(await stores.Runtime.IsStepClaimedAsync(runId, "b"));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task Skip_OfAClaimedStep_OnlyTakesOverAClaimThatWasLeftBehind(bool takeOver, bool sent, bool expected)
    {
        // Arrange
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        Assert.True(await stores.Runtime.TryClaimStepAsync(runId, "b"));
        if (sent)
        {
            Assert.True(await stores.Run.TryRecordDispatchAsync(runId, "b"));
        }

        // Act
        var recorded = await stores.Runtime.TryRecordSkippedStepAsync(Skip(runId, takeOver: takeOver));

        // Assert
        Assert.Equal(expected, recorded);
        Assert.Equal(expected ? "Skipped" : null, await StatusAsync(stores, runId, "b"));
        Assert.True(await stores.Runtime.IsStepClaimedAsync(runId, "b"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Skip_OfALeasedStep_WaitsForTheLease_AndEndsAnExpiredOne(bool expired)
    {
        // Arrange
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        var lease = await stores.Runtime.TryAcquireStepLeaseAsync(runId, "b", "slow worker", expired ? TimeSpan.Zero : TimeSpan.FromMinutes(5));
        Assert.NotNull(lease);
        if (expired)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        // Act
        var recorded = await stores.Runtime.TryRecordSkippedStepAsync(Skip(runId, takeOver: true));
        var lateOutcome = await stores.Runtime.TryRecordLeasedStepCompleteAsync(lease, "Succeeded", null, null);

        // Assert
        Assert.Equal(expired, recorded);
        Assert.Equal(!expired, lateOutcome);
        Assert.Equal(expired ? "Skipped" : null, await StatusAsync(stores, runId, "b"));
    }

    [Fact]
    public async Task Skip_ByManyWorkersAtOnce_IsRecordedByOne()
    {
        // Arrange
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);

        // Act
        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => stores.Runtime.TryRecordSkippedStepAsync(Skip(runId)))));

        // Assert
        Assert.Single(results, true);
        Assert.Single((await stores.Run.GetRunDetailAsync(runId))!.Steps!.Single(s => s.StepKey == "b").Attempts!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SkipAndRetryAtOnce_NothingStaysSkippedBecauseOfAFailureThatIsRetried(bool atOnce)
    {
        // Arrange
        var stores = CreateStores();
        var skippedFirst = 0;

        for (var i = 0; i < Repetitions; i++)
        {
            var runId = await StartWithFailedStepAsync(stores);

            // Act - b is ruled out by a, and c by b; the operator retries a meanwhile.
            var skips = Task.Run(async () =>
            {
                var recorded = await stores.Runtime.TryRecordSkippedStepAsync(Skip(runId));
                if (recorded)
                {
                    await stores.Runtime.TryRecordSkippedStepAsync(Skip(runId, "c") with { RuledOutBy = new StepPrerequisite("b", StepStatus.Skipped) });
                }

                return recorded;
            });
            var retry = Task.Run(() => RetryAsync(stores, runId, atOnce, "b", "c"));
            await Task.WhenAll(skips, retry);
            skippedFirst += await skips ? 1 : 0;

            // Assert
            var rows = await stores.Runtime.GetStepStatusesAsync(runId);
            Assert.Equal(StepStatus.Running, Assert.Single(rows).Value);
            Assert.DoesNotContain("b", await stores.Runtime.GetClaimedStepKeysAsync(runId));
            Assert.DoesNotContain("c", await stores.Runtime.GetClaimedStepKeysAsync(runId));
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"{skippedFirst} of {Repetitions} skips came before the retry");
    }

    [Fact]
    public async Task SkipAndStartAtOnce_TheStepEitherRunsOrIsSkipped()
    {
        // Arrange
        var stores = CreateStores();
        for (var i = 0; i < Repetitions; i++)
        {
            var runId = await StartWithFailedStepAsync(stores);

            // Act
            var skip = Task.Run(() => stores.Runtime.TryRecordSkippedStepAsync(Skip(runId)));
            var start = Task.Run(async () =>
            {
                if (await stores.Runtime.TryAcquireStepLeaseAsync(runId, "b", "worker", TimeSpan.FromMinutes(1)) is null)
                {
                    return false;
                }

                await stores.Run.RecordStepStartAsync(runId, "b", "Work", null, null);
                return true;
            });
            await Task.WhenAll(skip, start);

            // Assert
            Assert.NotEqual(await skip, await start);
            Assert.Equal(await skip ? "Skipped" : "Running", await StatusAsync(stores, runId, "b"));
        }
    }

    [Fact]
    public async Task Complete_WhileNothingHasChanged_EndsTheRunOnce()
    {
        // Arrange
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        await EndAsync(stores, runId, "s", StepStatus.Succeeded);
        Assert.True(await stores.Runtime.TryRecordSkippedStepAsync(Skip(runId)));
        var completion = new RunCompletion(runId, "Failed") { DecidedOn = Steps(("a", StepStatus.Failed), ("b", StepStatus.Skipped), ("s", StepStatus.Succeeded)) };

        // Act
        var first = await stores.Run.TryCompleteRunAsync(completion);
        var second = await stores.Run.TryCompleteRunAsync(completion with { Status = "Succeeded" });
        var unknown = await stores.Run.TryCompleteRunAsync(new RunCompletion(Guid.NewGuid(), "Failed"));

        // Assert
        Assert.True(first);
        Assert.False(second);
        Assert.False(unknown);
        var run = (await stores.Run.GetRunDetailAsync(runId))!;
        Assert.Equal("Failed", run.Status);
        Assert.NotNull(run.CompletedAt);
    }

    [Theory]
    [InlineData("another step ended", false, false)]
    [InlineData("a step runs", false, false)]
    [InlineData("a step runs", true, false)]
    [InlineData("a step waits", true, false)]
    [InlineData("a step is queued", false, false)]
    [InlineData("a step is queued", true, true)]
    [InlineData("a step is claimed", false, false)]
    [InlineData("a step is claimed", true, true)]
    public async Task Complete_IsRefused_WhenTheStepsHaveChanged(string change, bool ignoresUnstarted, bool expected)
    {
        // Arrange
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        var decidedOn = await stores.Runtime.GetStepStatusesAsync(runId);
        switch (change)
        {
            case "another step ended":
                await EndAsync(stores, runId, "s", StepStatus.Succeeded);
                break;
            case "a step runs":
                await stores.Run.RecordStepStartAsync(runId, "s", "Work", null, null);
                break;
            case "a step waits":
                await stores.Run.RecordStepStartAsync(runId, "s", "Work", null, null);
                await stores.Run.RecordStepCompleteAsync(runId, "s", "Pending", null, null);
                break;
            case "a step is queued":
                Assert.True(await stores.Run.TryRecordDispatchAsync(runId, "s"));
                break;
            case "a step is claimed":
                Assert.True(await stores.Runtime.TryClaimStepAsync(runId, "s"));
                break;
        }

        // Act
        var completed = await stores.Run.TryCompleteRunAsync(new RunCompletion(runId, "Failed") { DecidedOn = decidedOn, IgnoresUnstartedSteps = ignoresUnstarted });

        // Assert
        Assert.Equal(expected, completed);
        Assert.Equal(expected ? "Failed" : "Running", await stores.Runtime.GetRunStatusAsync(runId));
    }

    [Fact]
    public async Task Complete_IsRefused_WhenOtherStepsMakeUpTheSameNumbers()
    {
        // Arrange - one Succeeded, one Failed and one Skipped, as decided, but not the same ones.
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        await EndAsync(stores, runId, "h", StepStatus.Succeeded);
        await EndAsync(stores, runId, "x", StepStatus.Skipped);

        // Act
        var other = await stores.Run.TryCompleteRunAsync(new RunCompletion(runId, "Failed")
        {
            DecidedOn = Steps(("a", StepStatus.Skipped), ("h", StepStatus.Succeeded), ("x", StepStatus.Failed))
        });
        var otherKey = await stores.Run.TryCompleteRunAsync(new RunCompletion(runId, "Failed")
        {
            DecidedOn = Steps(("a", StepStatus.Failed), ("h", StepStatus.Succeeded), ("y", StepStatus.Skipped))
        });

        // Assert
        Assert.False(other);
        Assert.False(otherKey);
    }

    [Fact]
    public async Task Complete_RecognisesTheStepsOfALongRun_WhateverTheirNames()
    {
        // Arrange - the store compares names and statuses in its own way; it must agree with what the engine read.
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        // No two of them are the same name to SQL Server either, whose default collation ignores case and treats "ß" as "ss".
        string[] odd = ["bước.1", "Straße", "MixedCase", "e\u0301", "\u00c5", "\U0001F680", "with space ", "quote'\"\\", "a=b", new string('k', 256)];
        foreach (var key in odd.Concat(Enumerable.Range(0, 300).Select(i => $"loop.{i}.child")))
        {
            Assert.True(await stores.Runtime.TryRecordSkippedStepAsync(Skip(runId, key)));
        }

        var read = await stores.Runtime.GetStepStatusesAsync(runId);
        var changed = read.ToDictionary(step => step.Key, step => step.Key == "loop.7.child" ? StepStatus.Succeeded : step.Value, StringComparer.Ordinal);

        // Act
        var refused = await stores.Run.TryCompleteRunAsync(new RunCompletion(runId, "Failed") { DecidedOn = changed });
        var completed = await stores.Run.TryCompleteRunAsync(new RunCompletion(runId, "Failed") { DecidedOn = read });

        // Assert
        Assert.Equal(odd.Length + 301, read.Count);
        Assert.False(refused);
        Assert.True(completed);
    }

    [Fact]
    public async Task Retry_ReopensTheStepAndTheRun_ClearsTheSkipsThatFollowed_AndRecordsTheDispatch()
    {
        // Arrange - b and c were skipped because a failed, w by its When clause; s has succeeded.
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        await stores.Run.AnnotateDispatchAsync(runId, "a", "job of the first attempt");
        await EndAsync(stores, runId, "s", StepStatus.Succeeded);
        Assert.True(await stores.Runtime.TryRecordSkippedStepAsync(Skip(runId)));
        Assert.True(await stores.Runtime.TryRecordSkippedStepAsync(Skip(runId, "c") with { RuledOutBy = new StepPrerequisite("b", StepStatus.Skipped) }));
        Assert.True(await stores.Runtime.TryRecordSkippedStepAsync(new StepSkip(runId, "w", "Work", "When clause '1 == 2' evaluated to false.")));
        await stores.Run.CompleteRunAsync(runId, "Failed");

        // Act
        var accepted = await stores.Run.TryRetryStepAsync(new StepRetry(runId, "a") { Dependents = ["b", "c", "w", "s", "unknown"] });
        var again = await stores.Run.TryRetryStepAsync(new StepRetry(runId, "a") { Dependents = ["w", "s"] });

        // Assert
        Assert.Equal(StepRetryReset.ResetAndRecorded, accepted);
        Assert.Equal(StepRetryReset.NotFailed, again);
        var run = (await stores.Run.GetRunDetailAsync(runId))!;
        Assert.Equal("Running", run.Status);
        Assert.Null(run.CompletedAt);
        Assert.Equal(["a=Running", "s=Succeeded", "w=Skipped"], run.Steps!.Select(s => $"{s.StepKey}={s.Status}").Order(StringComparer.Ordinal));
        Assert.Equal(["s", "w"], (await stores.Runtime.GetClaimedStepKeysAsync(runId)).Order(StringComparer.Ordinal));
        Assert.Equal(["a", "s"], (await stores.Run.GetDispatchedStepKeysAsync(runId)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Retry_OfAStepThatIsNotFailed_ChangesNothing()
    {
        // Arrange
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        await EndAsync(stores, runId, "s", StepStatus.Succeeded);
        Assert.True(await stores.Runtime.TryRecordSkippedStepAsync(Skip(runId)));

        // Act
        var succeeded = await stores.Run.TryRetryStepAsync(new StepRetry(runId, "s") { Dependents = ["b"] });
        var unknown = await stores.Run.TryRetryStepAsync(new StepRetry(runId, "nowhere") { Dependents = ["b"] });

        // Assert
        Assert.Equal(StepRetryReset.NotFailed, succeeded);
        Assert.Equal(StepRetryReset.NotFailed, unknown);
        Assert.Equal("Skipped", await StatusAsync(stores, runId, "b"));
        Assert.DoesNotContain("nowhere", await stores.Run.GetDispatchedStepKeysAsync(runId));
    }

    [Theory]
    [InlineData("nobody has sent it", true)]
    [InlineData("it was sent", false)]
    [InlineData("a worker has it", false)]
    public async Task Retry_ThatWasNeverSent_IsFoundByTheSweep(string what, bool expected)
    {
        // Arrange
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        Assert.Equal(StepRetryReset.ResetAndRecorded, await stores.Run.TryRetryStepAsync(new StepRetry(runId, "a")));
        if (what == "it was sent")
        {
            await stores.Run.AnnotateDispatchAsync(runId, "a", "job");
        }
        else if (what == "a worker has it")
        {
            Assert.NotNull(await stores.Runtime.TryAcquireStepLeaseAsync(runId, "a", "worker", TimeSpan.FromMinutes(1)));
            await stores.Run.RecordStepStartAsync(runId, "a", "Work", null, null);
        }

        // Act
        var unsent = await stores.Run.LeaseUnsentDispatchesAsync(TimeSpan.Zero, 10_000, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(expected, unsent.Any(row => row.RunId == runId && row.StepKey == "a"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompleteAndRetryAtOnce_TheRunIsOpen_BecauseTheRetriedStepIs(bool atOnce)
    {
        // Arrange
        var stores = CreateStores();
        var completedFirst = 0;
        for (var i = 0; i < Repetitions; i++)
        {
            var runId = await StartWithFailedStepAsync(stores);
            var completion = new RunCompletion(runId, "Failed") { DecidedOn = Steps(("a", StepStatus.Failed)) };

            // Act
            var complete = Task.Run(() => stores.Run.TryCompleteRunAsync(completion));
            var retry = Task.Run(() => RetryAsync(stores, runId, atOnce));
            await Task.WhenAll(complete, retry);
            completedFirst += await complete ? 1 : 0;

            // Assert
            Assert.Equal("Running", await stores.Runtime.GetRunStatusAsync(runId));
            Assert.Equal("Running", await StatusAsync(stores, runId, "a"));
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"{completedFirst} of {Repetitions} completions came before the retry");
    }

    [Fact]
    public async Task RetryBesideStepsThatStart_NoDeadlock()
    {
        // Arrange - z failed, and three steps were skipped because of that. By their names the steps that start come before those, and
        // those before z: the order in which a store that goes through its tables twice deadlocks.
        var stores = CreateStores();
        string[] dependents = ["m1", "m2", "m3"];
        var deadlocks = await DeadlocksAsync();
        for (var i = 0; i < Repetitions; i++)
        {
            var runId = Guid.NewGuid();
            await stores.Run.StartRunAsync(Guid.NewGuid(), "Transitions", runId, "manual", null, null);
            Assert.True(await stores.Run.TryRecordDispatchAsync(runId, "z"));
            var lease = await stores.Runtime.TryAcquireStepLeaseAsync(runId, "z", "worker", TimeSpan.FromMinutes(1));
            await stores.Run.RecordStepStartAsync(runId, "z", "Work", null, null);
            Assert.True(await stores.Runtime.TryRecordLeasedStepCompleteAsync(lease!, "Failed", null, "boom"));
            foreach (var key in dependents)
            {
                Assert.True(await stores.Runtime.TryRecordSkippedStepAsync(Skip(runId, key) with { RuledOutBy = new StepPrerequisite("z", StepStatus.Failed) }));
            }

            // Act - a store may repeat what a deadlock has ended, so ask the server as well.
            var retry = Task.Run(() => stores.Run.TryRetryStepAsync(new StepRetry(runId, "z") { Dependents = dependents }));
            await Task.WhenAll([retry, .. Enumerable.Range(0, 4).Select(worker => Task.Run(async () =>
            {
                for (var n = 0; n < 4; n++)
                {
                    var key = $"b{worker}{n}";
                    Assert.NotNull(await stores.Runtime.TryAcquireStepLeaseAsync(runId, key, "worker", TimeSpan.FromMinutes(1)));
                    await stores.Run.RecordStepStartAsync(runId, key, "Work", null, null);
                }
            }))]);

            // Assert
            Assert.Equal(StepRetryReset.ResetAndRecorded, await retry);
            var rows = await stores.Runtime.GetStepStatusesAsync(runId);
            Assert.Equal(17, rows.Count);
            Assert.All(rows.Values, status => Assert.Equal(StepStatus.Running, status));
        }

        Assert.Equal(deadlocks, await DeadlocksAsync());
    }

    [Fact]
    public async Task SkipsOfOneRunAtOnce_AllSucceed_BesideRetriesAndCompletions()
    {
        // Arrange - forty steps ruled out by a, skipped by eight workers, while the run is completed and a is retried again and again.
        var stores = CreateStores();
        var runId = await StartWithFailedStepAsync(stores);
        var keys = Enumerable.Range(0, 40).Select(i => $"b{i}").ToArray();
        using var done = new CancellationTokenSource();
        var noise = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested)
            {
                await RetryAsync(stores, runId, atOnce: true, keys);
                await stores.Run.RecordStepCompleteAsync(runId, "a", "Failed", null, "boom");
                _ = await stores.Run.TryCompleteRunAsync(new RunCompletion(runId, "Failed") { DecidedOn = Steps(("a", StepStatus.Failed)) });
            }
        });

        // Act
        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            for (var round = 0; round < 5; round++)
            {
                foreach (var key in keys.Where((_, i) => i % 8 == worker))
                {
                    _ = await stores.Runtime.TryRecordSkippedStepAsync(Skip(runId, key));
                }
            }
        })));
        await done.CancelAsync();
        await noise;
        foreach (var key in keys)
        {
            _ = await stores.Runtime.TryRecordSkippedStepAsync(Skip(runId, key));
        }

        // Assert - no deadlock, no unique violation, and every step ends skipped with its claim.
        var rows = await stores.Runtime.GetStepStatusesAsync(runId, keys);
        Assert.Equal(keys.Length, rows.Count(row => row.Value == StepStatus.Skipped));
        Assert.Empty(keys.Except(await stores.Runtime.GetClaimedStepKeysAsync(runId)));
    }
}
