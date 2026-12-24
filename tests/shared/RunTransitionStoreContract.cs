using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.Testing.Shared;

/// <summary>
/// The contract of the conditional writes of 2.1, run unchanged against every built-in store: a step is skipped only while
/// the reason holds (<see cref="IFlowRunRuntimeStore.TryRecordSkippedStepAsync"/>), a run is completed only while its steps
/// are the ones the decision was based on (<see cref="IFlowRunStore.TryCompleteRunAsync"/>), and an operator's retry changes
/// everything it has to change at once (<see cref="IFlowRunStore.TryRetryStepAsync"/>).
/// </summary>
public abstract class RunTransitionStoreContract
{
    private const string Reason = StepSkipReasons.PrerequisitesUnmet;

    /// <summary>Repetitions of each race; enough to land both orders many times.</summary>
    protected virtual int Repetitions => 60;

    /// <summary>Creates the backend's stores over a migrated database.</summary>
    internal abstract FrontierStores CreateStores();

    /// <summary>How many deadlocks the server has resolved so far; <c>0</c> for a store that cannot tell.</summary>
    protected virtual Task<long> DeadlocksAsync() => Task.FromResult(0L);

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
