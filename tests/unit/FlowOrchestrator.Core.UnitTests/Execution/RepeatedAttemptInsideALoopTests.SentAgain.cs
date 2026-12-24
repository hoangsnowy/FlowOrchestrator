using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <content>
/// A step that is queued is to be skipped, and the skip cannot be recorded. The step is sent again, because a replica of another
/// version may have to run it, and the replica that gets the message decides whether it runs.
/// </content>
public sealed partial class RepeatedAttemptInsideALoopTests
{
    /// <summary>How the manifest says that a step runs only when another one failed.</summary>
    public enum OnlyAfterFailure
    {
        /// <summary>By the statuses it accepts.</summary>
        Statuses,

        /// <summary>By a <c>When</c> clause.</summary>
        When
    }

    private static StepMetadata ErrorBranch(string of, OnlyAfterFailure how)
        => new()
        {
            Type = "Work",
            Inputs = new Dictionary<string, object?> { ["to"] = "ops" },
            RunAfter = new RunAfterCollection
            {
                [of] = how == OnlyAfterFailure.Statuses
                    ? [StepStatus.Failed]
                    : new RunAfterCondition { Statuses = [StepStatus.Succeeded, StepStatus.Failed], When = $"@steps('{of}').status == 'Failed'" }
            }
        };

    /// <summary>
    /// One version. The error branch j is queued because s failed. The operator's retry of s succeeds first, so j is to be skipped, and
    /// the store rejects that write a number of times. Meanwhile j's own message arrives and ends at the claim held for the skip.
    /// </summary>
    [Theory]
    [InlineData(OnlyAfterFailure.Statuses, 1, true)]
    [InlineData(OnlyAfterFailure.Statuses, 1, false)]
    [InlineData(OnlyAfterFailure.Statuses, 6, true)]
    [InlineData(OnlyAfterFailure.When, 1, true)]
    [InlineData(OnlyAfterFailure.When, 6, false)]
    public async Task ErrorBranchQueued_RetrySucceeds_SkipCannotBeRecorded_ErrorBranchDoesNotRun(OnlyAfterFailure how, int failures, bool leases)
    {
        // Arrange
        var rig = new Rig(leases) { Outcome = static (key, n) => key == "s" && n == 1 ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["s"] = Work(), ["j"] = ErrorBranch("s", how), ["k"] = Work("s"), ["l"] = Always("j") }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("s");
        rig.Queue.RemoveAll(step => step.Key == "k");
        await rig.RetryAsync(runId, "s");
        Assert.Equal(["j", "s"], rig.Keys.Order());
        RejectSkips(rig, "j", failures);
        var handled = "s";
        var sentByItself = 0;
        rig.OnSend = step =>
        {
            sentByItself += step.Key == "j" && handled == "j" ? 1 : 0;
            return Task.CompletedTask;
        };

        // Act - the message that failed comes back after a while, as with Hangfire; what is queued goes first.
        await rig.RunAsync("s");
        for (var i = 0; i < 100 && rig.Queue.Count > 0; i++)
        {
            handled = rig.Queue[^1].Key;
            await rig.RunAsync(handled, last: true);
        }

        // Assert - the runtime delivers j's message again when it fails; it must not send another one as well.
        Assert.DoesNotContain("j", rig.Executed);
        Assert.Contains("l", rig.Executed);
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(runId));
        Assert.Equal(0, sentByItself);
    }

    /// <summary>The same inside a loop with a limit of 1: the iteration ends with the skip, and then the next one starts.</summary>
    [Theory]
    [InlineData(OnlyAfterFailure.Statuses, false)]
    [InlineData(OnlyAfterFailure.Statuses, true)]
    [InlineData(OnlyAfterFailure.When, false)]
    [InlineData(OnlyAfterFailure.When, true)]
    public async Task ErrorBranchOfAnIteration_SkipCannotBeRecorded_TheLoopGoesOnOneAtATime(OnlyAfterFailure how, bool bodyChanged)
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, n) => key == "each.0.a" && n == 1 ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(LoopFlow("1", 4, 1, new StepCollection { ["a"] = Work(), ["f"] = ErrorBranch("a", how) }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        await rig.RunAsync("each.0.a");
        await rig.RetryAsync(runId, "each.0.a");
        if (bodyChanged)
        {
            await rig.DeployAsync(LoopFlow("2", 4, 1, new StepCollection { ["a"] = Work(), ["f"] = ErrorBranch("a", how), ["g"] = Always("f") }));
        }

        RejectSkips(rig, "each.0.f", failures: 1);

        // Act
        await rig.RunAsync("each.0.a");
        var most = 0;
        for (var i = 0; i < 100 && rig.Queue.Count > 0; i++)
        {
            most = Math.Max(most, rig.Queue.Where(s => s.Key.StartsWith("each.", StringComparison.Ordinal)).Select(s => s.Key.Split('.')[1]).Distinct().Count(n => n != "0"));
            await rig.RunAsync(rig.Queue[^1].Key, last: true);
        }

        // Assert
        Assert.DoesNotContain("each.0.f", rig.Executed);
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(runId));
        Assert.Equal(1, most);
        Assert.All(Enumerable.Range(0, 4), i => Assert.Contains($"each.{i}.a", rig.Executed));
    }

    /// <summary>
    /// Limit 2, and iteration 1 waits for something from outside. A deploy adds c, which iteration 0 is over without. Iteration 2 ends
    /// with the skip that the sent message records: its slot goes to the next iteration, and only once.
    /// </summary>
    [Fact]
    public async Task IterationEndsWithTheSkip_WhileAnotherOneWaits_ItsSlotIsGivenOnOnce()
    {
        // Arrange
        var open = false;
        var rig = new Rig { Outcome = (key, n) => key == "each.1.a" && !open ? StepStatus.Pending : key == "each.2.a" && n == 1 ? StepStatus.Failed : StepStatus.Succeeded };
        var onError = ErrorBranch("a", OnlyAfterFailure.Statuses);
        await rig.DeployAsync(LoopFlow("1", 6, 2, new StepCollection { ["a"] = Work(), ["f"] = onError }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        await rig.RunAsync("each.1.a");
        await rig.RunAsync("each.0.a");
        await rig.RunAsync("each.2.a");
        await rig.RetryAsync(runId, "each.2.a");
        await rig.DeployAsync(LoopFlow("2", 6, 2, new StepCollection { ["a"] = Work(), ["f"] = onError, ["c"] = Work() }));
        RejectSkips(rig, "each.2.f", failures: 2);
        await rig.RunAsync("each.2.a");
        await rig.RunAsync("each.2.c");
        Assert.Equal(["1", "2"], IterationsQueued(rig));

        // Act
        await rig.RunAsync("each.2.f");
        var afterTheSkip = IterationsQueued(rig).Except(["1", "2"]).ToList();
        while (rig.Keys.Exists(key => key.StartsWith("each.2.", StringComparison.Ordinal)))
        {
            await rig.RunAsync(rig.Keys.First(key => key.StartsWith("each.2.", StringComparison.Ordinal)));
        }

        var afterTheOthers = IterationsQueued(rig);
        open = true;
        for (var i = 0; i < 100 && rig.Queue.Count > 0; i++)
        {
            await rig.RunAsync(rig.Queue[0].Key);
        }

        // Assert
        Assert.Single(afterTheSkip);
        Assert.Equal(["1", .. afterTheSkip], afterTheOthers.ToHashSet());
        Assert.DoesNotContain("each.2.f", rig.Executed);
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(runId));
        Assert.All(Enumerable.Range(0, 6), i => Assert.Contains($"each.{i}.c", rig.Executed));
    }

    private static List<string> IterationsQueued(Rig rig)
        => [.. rig.Keys.Where(key => key.StartsWith("each.", StringComparison.Ordinal)).Select(key => key.Split('.')[1]).Distinct().Order()];

    /// <summary>
    /// The skip was recorded, but neither that answer nor the row came back, so the claim is gone. Without leases nothing but the row
    /// keeps the step from running.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SkipWasRecordedAfterAll_AndTheClaimReleased_TheStepDoesNotRun(bool leases)
    {
        // Arrange
        var rig = new Rig(leases) { Outcome = static (key, n) => key == "s" && n == 1 ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["s"] = Work(), ["j"] = ErrorBranch("s", OnlyAfterFailure.Statuses), ["l"] = Always("j") }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("s");
        rig.Queue.Clear();
        await rig.RetryAsync(runId, "s");
        rig.BeforeCall = async (method, args) =>
        {
            if (method == nameof(IFlowRunRuntimeStore.RecordSkippedStepAsync))
            {
                await rig.Store.RecordSkippedStepAsync(runId, "j", "Work", StepSkipReasons.PrerequisitesUnmet);
                rig.BeforeCall = (_, _) =>
                {
                    rig.BeforeCall = null;
                    throw new TimeoutException("The store is failing over.");
                };
                throw new TimeoutException("The store is failing over.");
            }
        };

        // Act - only the step's own message; the one of s does not come back.
        await rig.RunAsync("s");
        Assert.Equal(["s", "j"], rig.Keys);
        await rig.RunAsync("j");

        // Assert
        Assert.DoesNotContain("j", rig.Executed);
        Assert.Contains("l", rig.Keys);
    }

    /// <summary>The run was closed while the message was under way.</summary>
    [Fact]
    public async Task RunIsOver_TheMessageChangesNothing()
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, n) => key == "s" && n == 1 ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["s"] = Work(), ["j"] = ErrorBranch("s", OnlyAfterFailure.Statuses), ["l"] = Always("j") }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("s");
        await rig.RetryAsync(runId, "s");
        RejectSkips(rig, "j", failures: 1);
        await rig.RunAsync("s");
        rig.Queue.RemoveAll(step => step.Key == "s");
        await rig.Store.CompleteRunAsync(runId, "Succeeded");

        // Act
        await rig.RunAsync("j");

        // Assert
        Assert.Empty(rig.Queue);
        Assert.Equal("s=Succeeded", Rows(await rig.Store.GetStepStatusesAsync(runId)));
    }

    /// <summary>
    /// Two versions side by side. The older one runs d after a failure, and has sent it; the newer one skips it and cannot record that.
    /// </summary>
    [Fact]
    public async Task AnotherVersionRunsTheStep_ItGetsItsOwnInputs_AndTheMessageServesA202ReplicaToo()
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, _) => key == "a" ? StepStatus.Failed : StepStatus.Succeeded };
        var olderStep = Work();
        olderStep.Inputs["to"] = "older";
        var newerStep = Work("a");
        newerStep.Inputs["to"] = "newer";
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["d"] = olderStep }));
        var runId = await rig.TriggerAsync();
        var older = rig.Current;
        await rig.DeployAsync(Flow(FlowId, "2", new StepCollection { ["a"] = Work(), ["d"] = newerStep }));
        RejectSkips(rig, "d", failures: 1);
        await rig.RunAsync("a");

        // Act
        var message = Assert.Single(rig.Queue, step => step.Key == "d");
        rig.Current = older;
        await rig.RunAsync("d");

        // Assert - 2.0.2 executes the message as it is.
        Assert.Equal("Work", message.Type);
        Assert.Equal("newer", message.Inputs["to"]);
        Assert.Equal(["to"], rig.Inputs["d"].Keys);
        Assert.Equal("older", rig.Inputs["d"]["to"]);
        Assert.Equal(StepStatus.Succeeded, (await rig.Store.GetStepStatusesAsync(runId))["d"]);
    }

    /// <summary>2.0.2 executed such a message, and the step polls: its next poll carries the mark on, and what the handler keeps in its inputs.</summary>
    [Fact]
    public async Task PollScheduledByA202Replica_KeepsWhatTheHandlerStored()
    {
        // Arrange
        var rig = new Rig { Outcome = static (_, n) => n == 1 ? StepStatus.Pending : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["s"] = Work() }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("s");
        var poll = Assert.Single(rig.Queue);
        poll.Inputs["__ifDue"] = true;
        poll.Inputs["pollAttempt"] = 3;

        // Act
        await rig.RunAsync("s");

        // Assert
        Assert.Equal(["pollAttempt"], rig.Inputs["s"].Keys);
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(runId));
    }

    private static StepMetadata Always(string after)
        => new() { Type = "Work", RunAfter = new RunAfterCollection { [after] = [StepStatus.Succeeded, StepStatus.Failed, StepStatus.Skipped] } };

    /// <summary>
    /// The store rejects the next <paramref name="failures"/> attempts to record a step Skipped. During the first one the message that is
    /// queued for the step arrives and ends at the claim.
    /// </summary>
    private static void RejectSkips(Rig rig, string stepKey, int failures)
    {
        var left = failures;
        rig.BeforeCall = async (method, args) =>
        {
            if (method != nameof(IFlowRunRuntimeStore.RecordSkippedStepAsync) || !stepKey.Equals(args[1]) || left == 0)
            {
                return;
            }

            if (left-- == failures)
            {
                await rig.RunAsync(stepKey);
                Assert.DoesNotContain(stepKey, rig.Executed);
            }

            throw new TimeoutException("The store is failing over.");
        };
    }
}
