using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <content>
/// What becomes of a run when a skip cannot be recorded, or when an operator's retry, a poll or a replica of another version comes
/// between a decision and its write. Most of these are the interleavings in which earlier designs went wrong.
/// </content>
public sealed partial class RepeatedAttemptInsideALoopTests
{
    private static StepMetadata After(string of, params StepStatus[] accepted)
        => new() { Type = "Work", RunAfter = new RunAfterCollection { [of] = accepted } };

    /// <summary>Runs <paramref name="action"/> once, before the first store call that <paramref name="match"/> accepts.</summary>
    private static void Before(Rig rig, Func<string, object?[], bool> match, Func<Task> action)
        => rig.BeforeCall = async (method, args) =>
        {
            if (match(method, args))
            {
                rig.BeforeCall = null;
                await action();
            }
        };

    /// <summary>Whether a store call records the start of <paramref name="stepKey"/>.</summary>
    private static bool IsStartOf(string stepKey, string method, object?[] args)
        => method == nameof(IFlowRunStore.TryRecordLeasedStepStartAsync) && args[0] is StepLease lease && lease.StepKey == stepKey;

    private static Task FailAsync() => throw new TimeoutException("The store is failing over.");

    /// <summary>The next attempt to record <paramref name="stepKey"/> Skipped fails.</summary>
    private static void RejectSkip(Rig rig, string stepKey) => Before(rig, (_, args) => args is [StepSkip skip] && skip.StepKey == stepKey, FailAsync);

    /// <summary>Delivers everything that is queued, the oldest message first, with the sweeps of a host in between.</summary>
    private static async Task SettleAsync(Rig rig)
    {
        for (var round = 0; round < 3; round++)
        {
            for (var i = 0; i < 200 && rig.Queue.Count > 0; i++)
            {
                await rig.RunAsync(rig.Queue[0].Key);
            }

            await rig.SweepAsync();
        }

        Assert.Empty(rig.Queue);
    }

    /// <summary>
    /// One version, w then x then j. w fails: x is skipped, and that j is skipped cannot be recorded. The operator retries w, which
    /// succeeds. When the sweep's message of j arrives, x is due and not sent yet: w's continuation failed and its message comes back later,
    /// or w ends and sends x while the engine looks at the steps before j, from j upwards.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SkipFailed_StepBeforeIsDueButNotSentYet_TheStepDoesNotOvertakeIt(bool continuationFails)
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, n) => key == "w" && n == 1 ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["w"] = Work(), ["x"] = Work("w"), ["j"] = Work("x") }));
        await rig.TriggerAsync();
        RejectSkip(rig, "j");
        await rig.RunAsync("w");
        Assert.Equal("w=Failed x=Skipped", Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
        rig.Queue.Clear();
        await rig.RetryAsync(rig.LastRunId, "w");
        if (continuationFails)
        {
            Before(rig, static (method, args) => method == nameof(IFlowRunStore.TryRecordDispatchAsync) && "x".Equals(args[1]), FailAsync);
            await rig.RunAsync("w");
            await rig.SweepAsync();
        }
        else
        {
            await rig.SweepAsync();
            Before(rig, static (method, args) => method == nameof(IFlowRunRuntimeStore.GetStepStatusesAsync) && args.Length > 1 && args[1] is IReadOnlyCollection<string> keys && keys.SequenceEqual(["w"]), () => rig.RunAsync("w"));
        }

        // Act
        if (rig.Keys.Contains("j"))
        {
            await rig.RunAsync("j");
        }

        rig.BeforeCall = null;
        await SettleAsync(rig);

        // Assert
        Assert.Equal(["w", "w", "x", "j"], rig.Executed);
    }

    /// <summary>
    /// As above, but the retried w fails again, and this time the skip of x cannot be recorded. The sweep's message of j arrives before that
    /// of x: nothing before j is under way, although x is about to be skipped, and j with it.
    /// </summary>
    [Fact]
    public async Task SkipFailed_StepBeforeIsToBeSkippedButHasNoRowYet_TheStepDoesNotRun()
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, _) => key == "w" ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["w"] = Work(), ["x"] = Work("w"), ["j"] = Work("x") }));
        await rig.TriggerAsync();
        RejectSkip(rig, "j");
        await rig.RunAsync("w");
        rig.Queue.Clear();
        await rig.RetryAsync(rig.LastRunId, "w");
        RejectSkip(rig, "x");
        await rig.RunAsync("w");
        await rig.SweepAsync();

        // Act
        if (rig.Keys.Contains("j"))
        {
            await rig.RunAsync("j");
        }

        await SettleAsync(rig);

        // Assert
        Assert.Equal(["w", "w"], rig.Executed);
        Assert.Equal("j=Skipped w=Failed x=Skipped", Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
    }

    /// <summary>
    /// Rolling deploy; the newer version lets d run after a failure of a too, and has sent it. d's first start write fails, or not. The
    /// message then goes to a replica of the older version, whose manifest does not accept a's failure.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StepSentByTheNewerVersion_ItsStartFailedOnce_TheOlderReplicaStillRunsIt(bool startFailsOnce)
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, _) => key == "a" ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["d"] = Work("a") }));
        var older = rig.Current;
        await rig.DeployAsync(Flow(FlowId, "2", new StepCollection { ["a"] = Work(), ["d"] = After("a", StepStatus.Succeeded, StepStatus.Failed) }));
        await rig.TriggerAsync();
        await rig.RunAsync("a");
        Assert.Equal(["d"], rig.Keys);
        if (startFailsOnce)
        {
            Before(rig, static (method, args) => IsStartOf("d", method, args), FailAsync);
            await rig.RunAsync("d");
            Assert.Equal(["d"], rig.Keys);
        }

        // Act
        rig.Current = older;
        await rig.RunAsync("d");

        // Assert
        Assert.Equal("a=Failed d=Succeeded", Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
    }

    /// <summary>
    /// Nothing fails but steps. k was skipped because s and q failed. A deploy makes k independent of q, and the operator retries s on the
    /// new version, which sends k. A replica of the older version is still there and gets the message.
    /// </summary>
    [Fact]
    public async Task SkippedStepIsResetByARetry_AndSentByTheNewerVersion_TheOlderReplicaStillRunsIt()
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, n) => key == "q" || (key == "s" && n == 1) ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["s"] = Work(), ["q"] = Work(), ["k"] = Work("s", "q") }));
        await rig.TriggerAsync();
        await rig.RunAsync("s");
        await rig.RunAsync("q");
        Assert.Equal("k=Skipped q=Failed s=Failed", Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
        var older = rig.Current;
        await rig.DeployAsync(Flow(FlowId, "2", new StepCollection { ["s"] = Work(), ["q"] = Work(), ["k"] = Work("s") }));
        await rig.RetryAsync(rig.LastRunId, "s");
        await rig.RunAsync("s");
        Assert.Equal(["k"], rig.Keys);

        // Act
        rig.Current = older;
        await rig.RunAsync("k");

        // Assert
        Assert.Equal("k=Succeeded q=Failed s=Succeeded", Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
    }

    /// <summary>
    /// Rolling deploy from 2.0.2. A replica of this version cannot record that k is skipped, and a's message is late. The sweep (2.0.2 has
    /// the same one) sends k, which nobody had sent before. A 2.0.2 replica gets it: it takes the lease and executes the step.
    /// </summary>
    [Fact]
    public async Task SkipFailed_BlockedStepIsNotSentToA202Replica()
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, _) => key == "a" ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["k"] = Work("a") }));
        await rig.TriggerAsync();
        RejectSkip(rig, "k");
        await rig.RunAsync("a");

        // Act
        await rig.SweepAsync();

        // Assert - as RunStepAsync of v2.0.2 decides, see the lines after TryAcquireStepLeaseAsync there.
        var executedBy202 = rig.Keys.Contains("k") && await rig.Store.TryAcquireStepLeaseAsync(rig.LastRunId, "k", "2.0.2", TimeSpan.FromMinutes(1)) is not null;
        Assert.False(executedBy202, "2.0.2 executes k although a failed.");
    }

    /// <summary>
    /// One version, k after a and b. a failed, the skip of k could not be recorded, and its lease has expired: the sweep's message is queued.
    /// b ends and takes the lease over; a's message, which found the lease live a moment ago, records the skip; b finds the row and lets go of
    /// the claim. Then the sweep's message arrives.
    /// </summary>
    [Fact]
    public async Task SkipFailed_SkipRecordedByTheRepeatedMessage_WhileAnotherContinuationTakesTheLeaseOver_TheStepDoesNotRun()
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, _) => key == "a" ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["b"] = Work(), ["k"] = Work("a", "b") }));
        await rig.TriggerAsync();
        RejectSkip(rig, "k");
        await rig.RunAsync("a");
        await rig.SweepAsync();

        // The first keyed read of k alone is b's look at the row after it has taken the lease over. a's message then finds the claim taken.
        Before(rig, static (method, args) => method == nameof(IFlowRunRuntimeStore.GetStepStatusesAsync) && args.Length > 1 && args[1] is IReadOnlyCollection<string> keys && keys.SequenceEqual(["k"]), () => rig.RunAsync("a"));
        await rig.RunAsync("b");
        rig.BeforeCall = null;
        Assert.Equal("a=Failed b=Succeeded k=Skipped", Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));

        // Act
        await SettleAsync(rig);

        // Assert
        Assert.DoesNotContain("k", rig.Executed);
    }

    /// <summary>
    /// One version, no failed skip. s failed and its error branch j is queued; the first attempt to start j fails, which releases its claim and
    /// its ledger row. The operator retries s. j's message comes back and takes the claim; before j's start is recorded, s succeeds, and what
    /// follows from that is delivered twice. b keeps the run open meanwhile.
    /// </summary>
    [Fact]
    public async Task StepClaimedAgainAfterAFailedStart_IsNotTakenForLeftBehind()
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, n) => key == "s" && n == 1 ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["b"] = Work(), ["s"] = Work(), ["j"] = After("s", StepStatus.Failed) }));
        await rig.TriggerAsync();
        await rig.RunAsync("s");
        Before(rig, static (method, args) => IsStartOf("j", method, args), FailAsync);
        await rig.RunAsync("j");
        await rig.RetryAsync(rig.LastRunId, "s");
        Assert.Equal(["b", "j", "s"], rig.Keys.Order());
        string? rowBeforeStart = null;
        Before(rig, static (method, args) => IsStartOf("j", method, args), async () =>
        {
            RejectSkip(rig, "j");
            await rig.RunAsync("s");
            await rig.RunAsync("s");
            rowBeforeStart = Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId));
        });

        // Act
        await rig.RunAsync("j");
        await SettleAsync(rig);

        // Assert
        Assert.Equal("s=Succeeded", rowBeforeStart);
        Assert.Equal("b=Succeeded j=Succeeded s=Succeeded", Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(rig.LastRunId));
    }

    /// <summary>
    /// Leases off, two versions. The older one has sent d; the newer one skips it and cannot record that, and d's message ends at the claim. a's
    /// message comes back to the older replica, for which d does not depend on a.
    /// </summary>
    [Fact]
    public async Task LeasesOff_StepSentByTheOlderVersion_SkipFails_TheRunStillEnds()
    {
        // Arrange
        var rig = new Rig(leases: false) { Outcome = static (key, _) => key == "a" ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["d"] = Work() }));
        await rig.TriggerAsync();
        var older = rig.Current;
        await rig.DeployAsync(Flow(FlowId, "2", new StepCollection { ["a"] = Work(), ["d"] = Work("a") }));
        RejectSkip(rig, "d");
        await rig.RunAsync("a");

        // Act
        rig.Current = older;
        await SettleAsync(rig);

        // Assert
        Assert.True(await rig.Store.GetRunStatusAsync(rig.LastRunId) != "Running", Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
    }

    /// <summary>
    /// The newer version cannot record that its new step k is skipped, and is then not there for a while (a canary that is paused). The older
    /// replicas do not know k and hand it back each time, while the sweep goes on.
    /// </summary>
    [Fact]
    public async Task SkipFailed_OnlyReplicasWithoutTheStep_ItsMessagesDoNotAddUp()
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, _) => key == "a" ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["b"] = Work() }));
        var older = rig.Current;
        await rig.DeployAsync(Flow(FlowId, "2", new StepCollection { ["a"] = Work(), ["b"] = Work(), ["k"] = Work("a") }));
        await rig.TriggerAsync();
        RejectSkip(rig, "k");
        await rig.RunAsync("a");
        rig.Current = older;

        // Act
        var perRound = new List<int>();
        for (var round = 0; round < 8; round++)
        {
            foreach (var key in rig.Keys.Where(key => key != "b").ToList())
            {
                await rig.RunAsync(key);
            }

            await rig.SweepAsync();
            perRound.Add(rig.Keys.Count(key => key == "k"));
        }

        // Assert
        Assert.True(perRound.Max() <= 2, $"messages of k after each round: {string.Join(",", perRound)}");
    }

    /// <summary>
    /// j cleans up unless x failed. x failed, so j is to be skipped. Before that is written, the operator retries x, which then succeeds.
    /// </summary>
    [Fact]
    public async Task RetryBetweenTheDecisionAndTheSkip_TheStepIsNotLeftSkipped()
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, n) => key == "x" && n == 1 ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["x"] = Work(), ["j"] = Work("x") }));
        await rig.TriggerAsync();
        Before(rig, static (_, args) => args is [StepSkip { StepKey: "j" }], () => rig.RetryAsync(rig.LastRunId, "x"));

        // Act
        await rig.RunAsync("x");
        await SettleAsync(rig);

        // Assert
        Assert.Equal("j=Succeeded x=Succeeded", Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(rig.LastRunId));
    }

    /// <summary>
    /// The only step failed, and its worker is about to complete the run. The operator retries the step first, and it succeeds before or
    /// after the worker goes on.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetryBetweenTheDecisionAndTheEndOfTheRun_TheRunEndsAsItsStepsDid(bool retriedStepEndsFirst)
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, n) => key == "x" && n == 1 ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["x"] = Work(), ["y"] = Work("x") }));
        await rig.TriggerAsync();
        Before(rig, static (_, args) => args is [RunCompletion], async () =>
        {
            await rig.RetryAsync(rig.LastRunId, "x");
            if (retriedStepEndsFirst)
            {
                await rig.RunAsync("x");
            }
        });

        // Act
        await rig.RunAsync("x");
        var statusInBetween = await rig.Store.GetRunStatusAsync(rig.LastRunId);
        await SettleAsync(rig);

        // Assert
        Assert.Equal("Running", statusInBetween);
        Assert.Equal("x=Succeeded y=Succeeded", Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(rig.LastRunId));
    }

    /// <summary>
    /// s failed, j was skipped, and the skip of k failed, so s's message is due again. The operator retries s, and the old message runs it
    /// at once, before the retry goes on. Until 2.1 it found j still skipped and completed the run; j and k never ran.
    /// </summary>
    [Fact]
    public async Task OldMessageRunsTheRetriedStep_TheStepsAfterItRunToo()
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, n) => key == "s" && n == 1 ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["s"] = Work(), ["j"] = Work("s"), ["k"] = Work("j") }));
        await rig.TriggerAsync();
        RejectSkip(rig, "k");
        await rig.RunAsync("s");
        Assert.Equal("j=Skipped s=Failed", Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
        rig.AfterReset = () => rig.RunAsync("s");

        // Act
        await rig.RetryAsync(rig.LastRunId, "s");
        await SettleAsync(rig);

        // Assert
        Assert.Equal("j=Succeeded k=Succeeded s=Succeeded", Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(rig.LastRunId));
    }

    /// <summary>
    /// The store or the queue fails while an operator's retry is being carried out. Until 2.1 the step could stay Running with nobody to run
    /// it, refuse a second retry because it was not Failed, and survive a restart and a cancel.
    /// </summary>
    [Theory]
    [InlineData("before the reset", "Failed", true)]
    [InlineData("the answer of the reset is lost", "Running", true)]
    [InlineData("the send fails", "Running", false)]
    [InlineData("the send fails, and then the store", "Running", false)]
    [InlineData("the send only seems to fail", "Running", false)]
    public async Task RetryFailsHalfWay_TheStepIsRunAfterAll_Once(string where, string expectedInBetween, bool operatorSeesIt)
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, n) => key == "s" && n == 1 ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["s"] = Work(), ["j"] = Work("s") }));
        await rig.TriggerAsync();
        await rig.RunAsync("s");
        switch (where)
        {
            case "before the reset":
                Before(rig, static (_, args) => args is [StepRetry], FailAsync);
                break;
            case "the answer of the reset is lost":
                rig.AfterReset = FailAsync;
                break;
            default:
                rig.OnSend = _ =>
                {
                    rig.OnSend = null;
                    if (where != "the send only seems to fail")
                    {
                        rig.Queue.Clear();
                    }

                    if (where == "the send fails, and then the store")
                    {
                        rig.BeforeCall = static (_, _) => FailAsync();
                    }

                    return FailAsync();
                };
                break;
        }

        var failure = await Record.ExceptionAsync(() => rig.RetryAsync(rig.LastRunId, "s"));
        rig.BeforeCall = null;
        var inBetween = (await rig.Store.GetStepStatusesAsync(rig.LastRunId))["s"].ToString();
        var runInBetween = await rig.Store.GetRunStatusAsync(rig.LastRunId);

        // Act - the operator tries again, and the sweeps of a host run.
        await rig.RetryAsync(rig.LastRunId, "s");
        await SettleAsync(rig);

        // Assert
        Assert.Equal(operatorSeesIt, failure is TimeoutException);
        Assert.Equal((expectedInBetween, expectedInBetween), (inBetween, runInBetween));
        Assert.Equal("j=Succeeded s=Succeeded", Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(rig.LastRunId));
        Assert.Equal(["s", "s", "j"], rig.Executed);
    }

    /// <summary>
    /// a failed, e handles that, and a's message is due again because sending e failed. The operator retries a, and the store fails before anything
    /// is changed. Such a retry leaves the run alone; a's message sends e.
    /// </summary>
    [Fact]
    public async Task RetryThatChangedNothing_LeavesTheNextStepToTheWorker()
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, _) => key == "a" ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["e"] = After("a", StepStatus.Failed) }));
        await rig.TriggerAsync();
        rig.OnSend = message =>
        {
            rig.OnSend = null;
            rig.Queue.Remove(message);
            return FailAsync();
        };
        await rig.RunAsync("a");
        Assert.Equal(["a"], rig.Keys);
        Before(rig, static (_, args) => args is [StepRetry], FailAsync);

        // Act - should the retry send e, a's message finds it taken and ends, and the sending fails.
        rig.OnSend = async message =>
        {
            rig.OnSend = null;
            rig.Queue.Remove(message);
            await rig.RunAsync("a");
            await FailAsync();
        };
        await Assert.ThrowsAsync<TimeoutException>(() => rig.RetryAsync(rig.LastRunId, "a"));
        rig.OnSend = null;
        await SettleAsync(rig);

        // Assert
        Assert.Equal("a=Failed e=Succeeded", Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
        Assert.NotEqual("Running", await rig.Store.GetRunStatusAsync(rig.LastRunId));
    }

    /// <summary>The in-memory runtime over a durable store: the retried step is still in the channel when the process ends.</summary>
    [Fact]
    public async Task RetriedStepIsQueued_WhenTheInMemoryRuntimeRestarts_ItRunsAfterTheRestart()
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, n) => key == "s" && n == 1 ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["s"] = Work(), ["j"] = Work("s") }));
        await rig.TriggerAsync();
        await rig.RunAsync("s");
        await rig.RetryAsync(rig.LastRunId, "s");

        // Act - the queue is gone, and startup recovery runs.
        await rig.RestartInMemoryAsync();
        await SettleAsync(rig);

        // Assert
        Assert.Equal("j=Succeeded s=Succeeded", Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(rig.LastRunId));
        Assert.Equal(["s", "s", "j"], rig.Executed);
    }

    /// <summary>
    /// The queue is down when a step is retried, and by the time the sweep sends it the run's new deadline has passed as well. The operator was
    /// told that the step runs again; skipped as timed out it could not even be retried once more. A cancel in the meantime does count.
    /// </summary>
    [Theory]
    [InlineData(false, "j=Succeeded s=Succeeded", "Succeeded")]
    [InlineData(true, "s=Skipped", "Cancelled")]
    public async Task RetryIsSentLate_AfterTheDeadlineOfTheRun_TheStepRuns_UnlessTheRunWasCancelled(bool cancelled, string expectedRows, string expectedStatus)
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, n) => key == "s" && n == 1 ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["s"] = Work(), ["j"] = Work("s") }));
        await rig.TriggerAsync();
        await rig.RunAsync("s");
        rig.OnSend = _ =>
        {
            rig.OnSend = null;
            rig.Queue.Clear();
            return FailAsync();
        };
        await rig.RetryAsync(rig.LastRunId, "s");
        await rig.Store.ExtendDeadlineAsync(rig.LastRunId, DateTimeOffset.UtcNow.AddSeconds(-1));
        if (cancelled)
        {
            await rig.Store.RequestCancelAsync(rig.LastRunId, "operator");
        }

        // Act
        await SettleAsync(rig);

        // Assert
        Assert.Equal(expectedRows, Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
        Assert.Equal(expectedStatus, await rig.Store.GetRunStatusAsync(rig.LastRunId));
    }

    /// <summary>The same, but another step of the run finds the deadline passed first and records the timeout.</summary>
    [Fact]
    public async Task RetryIsSentLate_AfterAnotherStepRecordedTheTimeout_TheStepRuns()
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, n) => key == "s" && n == 1 ? StepStatus.Failed : key == "b" ? StepStatus.Pending : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["s"] = Work(), ["b"] = Work(), ["j"] = Work("s") }));
        await rig.TriggerAsync();
        await rig.RunAsync("s");
        await rig.RunAsync("b");
        rig.OnSend = message =>
        {
            rig.OnSend = null;
            rig.Queue.Remove(message);
            return FailAsync();
        };
        await rig.RetryAsync(rig.LastRunId, "s");
        await rig.Store.ExtendDeadlineAsync(rig.LastRunId, DateTimeOffset.UtcNow.AddSeconds(-1));

        // Act
        await rig.RunAsync("b");
        await SettleAsync(rig);

        // Assert
        Assert.Equal("b=Skipped j=Succeeded s=Succeeded", Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
        Assert.NotEqual("Running", await rig.Store.GetRunStatusAsync(rig.LastRunId));
    }

    /// <summary>A retried step kills its worker, and the run's time is up by the time the broker delivers the message again.</summary>
    [Fact]
    public async Task RetriedStepKillsItsWorker_TheTimeoutOfTheRunStillEndsIt()
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, n) => key == "s" && n == 1 ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["s"] = Work() }));
        await rig.TriggerAsync();
        await rig.RunAsync("s");
        await rig.RetryAsync(rig.LastRunId, "s");
        var message = rig.Queue.Single();
        await rig.DieInHandlerAsync(rig.LastRunId, "s", rig.IdOf(message));
        await rig.Store.ExtendDeadlineAsync(rig.LastRunId, DateTimeOffset.UtcNow.AddSeconds(-1));
        await rig.SweepAsync();     // an hour passes: the lease has expired
        rig.Queue.Clear();
        rig.Queue.Add(message);

        // Act
        await rig.RunAsync("s");

        // Assert
        Assert.Equal(["s"], rig.Executed);
        Assert.Equal("TimedOut", await rig.Store.GetRunStatusAsync(rig.LastRunId));
    }

    /// <summary>
    /// The store fails once as a retried or waiting step starts, and the message is gone, as with the in-memory runtime. The step has a row, so it
    /// does not read as due; the sweep has to find it.
    /// </summary>
    [Theory]
    [InlineData(nameof(IFlowRunStore.TryRecordLeasedStepStartAsync), false)]
    [InlineData(nameof(IFlowRunStore.GetStepAsync), false)]
    [InlineData(nameof(IFlowRunStore.TryRecordLeasedStepStartAsync), true)]
    public async Task StartOfAStepWithARowFailsOnce_AndTheMessageIsGone_TheStepRunsAfterAll(string failing, bool waits)
    {
        // Arrange
        var rig = new Rig { Outcome = (key, n) => key == "s" && n == 1 ? waits ? StepStatus.Pending : StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["s"] = Work(), ["j"] = Work("s") }));
        await rig.TriggerAsync();
        await rig.RunAsync("s");
        if (!waits)
        {
            await rig.RetryAsync(rig.LastRunId, "s");
        }

        var failed = false;
        Before(rig, (method, _) => method == failing, () =>
        {
            failed = true;
            return FailAsync();
        });
        await rig.RunAsync("s");
        rig.Queue.Clear();

        // Act
        await SettleAsync(rig);

        // Assert
        Assert.True(failed);
        Assert.Equal("j=Succeeded s=Succeeded", Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(rig.LastRunId));
    }

    /// <summary>
    /// A WaitForSignal timed out and is retried, and the process ends right after the reset, before the expired wait is removed. The step must
    /// wait again, not fail with the old timeout.
    /// </summary>
    [Fact]
    public async Task RetryOfATimedOutSignalStep_IsSentByTheSweep_TheStepWaitsAgain()
    {
        // Arrange
        var rig = new Rig();
        var wait = new StepMetadata { Type = WaitForSignalHandler.StepTypeName, Inputs = new Dictionary<string, object?> { ["signalName"] = "go", ["timeoutSeconds"] = 60 } };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["w"] = wait, ["z"] = Work("w") }));
        await rig.TriggerAsync();
        await rig.RunAsync("w");
        var timeout = rig.Queue.Single();
        await rig.SweepAsync();     // an hour passes
        rig.Queue.RemoveAll(step => !ReferenceEquals(step, timeout));
        await rig.RunAsync("w");
        Assert.Equal("w=Failed z=Skipped", Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
        rig.AfterReset = FailAsync;
        await Assert.ThrowsAsync<TimeoutException>(() => rig.RetryAsync(rig.LastRunId, "w"));
        await rig.SweepAsync();

        // Act
        await rig.RunAsync("w");

        // Assert
        Assert.Equal("w=Pending", Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
    }

    /// <summary>
    /// In a loop, a and b rule c out at the same moment, and d follows from that. b's worker records the skip of c first and fails; its message is
    /// lost. a's worker, which came second, goes on from c.
    /// </summary>
    [Fact]
    public async Task AnotherWorkerRecordsTheSkipFirst_AndGoesAway_TheRunStillEnds()
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, _) => key is "each.0.a" or "each.0.b" ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(LoopFlow("1", 1, 1, new StepCollection { ["a"] = Work(), ["b"] = Work(), ["c"] = Work("a", "b"), ["d"] = After("c", StepStatus.Skipped) }));
        await rig.TriggerAsync();
        await rig.RunAsync("each");
        Before(rig, static (_, args) => args is [StepSkip { StepKey: "each.0.c" }], async () =>
        {
            Before(rig, static (method, args) => method == nameof(IFlowRunStore.TryRecordDispatchAsync) && "each.0.d".Equals(args[1]), FailAsync);
            await rig.RunAsync("each.0.b");
            Assert.Equal(1, rig.Queue.RemoveAll(static step => step.Key == "each.0.b"));
        });

        // Act
        await rig.RunAsync("each.0.a");
        await SettleAsync(rig);

        // Assert
        Assert.Equal(
            "each=Succeeded each.0.a=Failed each.0.b=Failed each.0.c=Skipped each.0.d=Succeeded z=Succeeded",
            Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
        Assert.NotEqual("Running", await rig.Store.GetRunStatusAsync(rig.LastRunId));
    }

    /// <summary>
    /// a failed, h handled that, and x was skipped. A worker is about to complete the run; meanwhile a is retried and skips itself, and x
    /// fails. One step of each status, as before, but not the same ones.
    /// </summary>
    [Fact]
    public async Task OtherStepsMakeUpTheSameNumbers_TheRunEndsAsTheyDid()
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, n) => key == "a" ? n == 1 ? StepStatus.Failed : StepStatus.Skipped : key == "x" ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection
        {
            ["a"] = Work(),
            ["h"] = After("a", StepStatus.Failed),
            ["x"] = After("a", StepStatus.Succeeded, StepStatus.Skipped)
        }));
        await rig.TriggerAsync();
        await rig.RunAsync("a");
        Before(rig, static (_, args) => args is [RunCompletion], async () =>
        {
            await rig.RetryAsync(rig.LastRunId, "a");
            await rig.RunAsync("a");

            // x's outcome is recorded, and then its worker fails.
            Before(rig, static (method, _) => method == nameof(IFlowRunRuntimeStore.HasRunningOrPendingStepAsync), FailAsync);
            await rig.RunAsync("x");
            rig.BeforeCall = null;
        });

        // Act
        await rig.RunAsync("h");
        await SettleAsync(rig);

        // Assert
        Assert.Equal("a=Skipped h=Succeeded x=Failed", Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
        Assert.Equal("Failed", await rig.Store.GetRunStatusAsync(rig.LastRunId));
    }

    /// <summary>
    /// Two versions side by side; the older one runs d, which polls, the newer one skips it. The newer one has read that d has no row.
    /// Before it records the skip, the older one handles d's first message, and d waits for its next poll with its claim released.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StepStartsToPollBetweenTheDecisionAndTheSkip_ItIsNotSkipped(bool leases)
    {
        // Arrange
        var rig = new Rig(leases) { Outcome = static (key, n) => key == "a" ? StepStatus.Failed : n == 1 ? StepStatus.Pending : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["d"] = Work() }));
        await rig.TriggerAsync();
        var older = rig.Current;
        await rig.DeployAsync(Flow(FlowId, "2", new StepCollection { ["a"] = Work(), ["d"] = Work("a") }));
        var newer = rig.Current;
        Before(rig, static (_, args) => args is [StepSkip { StepKey: "d" }], async () =>
        {
            rig.Current = older;
            await rig.RunAsync("d");
            rig.Current = newer;
        });

        // Act
        await rig.RunAsync("a");
        await SettleAsync(rig);

        // Assert
        Assert.Equal("a=Failed d=Succeeded", Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
        Assert.NotEqual("Running", await rig.Store.GetRunStatusAsync(rig.LastRunId));
    }

    /// <summary>
    /// A replica of 2.0 claimed k to skip it and went away before it recorded that. The message of a comes back to a replica of this
    /// version, which takes the claim over.
    /// </summary>
    [Fact]
    public async Task ClaimThatAnOlderReplicaLeftBehind_IsTakenOver_WhenTheMessageComesBack()
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, _) => key == "a" ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["k"] = Work("a") }));
        await rig.TriggerAsync();
        Before(rig, static (_, args) => args is [StepSkip], async () =>
        {
            Assert.True(await rig.Store.TryClaimStepAsync(rig.LastRunId, "k"));
            await FailAsync();
        });
        await rig.RunAsync("a");

        // Act
        await rig.RunAsync("a");

        // Assert
        Assert.Equal("a=Failed k=Skipped", Rows(await rig.Store.GetStepStatusesAsync(rig.LastRunId)));
        Assert.Equal("Failed", await rig.Store.GetRunStatusAsync(rig.LastRunId));
    }
}
