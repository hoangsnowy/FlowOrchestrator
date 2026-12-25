using System.Reflection;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Hosting;
using FlowOrchestrator.Core.Hosting.Internal;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;
using CoreExecutionContext = FlowOrchestrator.Core.Execution.ExecutionContext;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// A step of a loop runs a second time: its worker died, an operator retried it, or its message came back. The loop keeps its
/// limit, goes on while other iterations wait, and what the first attempt left half done is finished.
/// </summary>
public sealed partial class RepeatedAttemptInsideALoopTests
{
    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000bf");

    private static LoopStepMetadata Items(int count, LoopStepMetadata loop)
    {
        loop.ForEach = Enumerable.Range(0, count).Cast<object?>().ToList();
        return loop;
    }

    private static IFlowDefinition LoopFlow(string version, int count, int limit, StepCollection body)
        => Flow(FlowId, version, new StepCollection { ["each"] = Items(count, Loop(limit, body)), ["z"] = Work("each") });

    /// <summary>
    /// The queue failed between the two steps an iteration begins with. The message that would send the second one had been replaced by that of an operator's retry, and then by a signal.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IterationStartedHalfWay_TheStepThatEndsSendsTheOther_AndOnlyWhenItIsMissing(bool isMissing)
    {
        // Arrange
        var rig = new Rig();
        await rig.DeployAsync(LoopFlow("1", 2, 1, new StepCollection { ["a"] = Work(), ["b"] = Work(), ["c"] = Work("a", "b") }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        Assert.Equal(["each.0.a", "each.0.b"], rig.Keys);
        if (isMissing)
        {
            rig.Queue.RemoveAll(step => step.Key == "each.0.b");
            await rig.Store.ReleaseDispatchAsync(runId, "each.0.b");
        }

        // Act
        await rig.RunAsync("each.0.a");
        var afterTheFirst = rig.Keys;
        foreach (var key in new[] { "each.0.b", "each.0.c", "each.1.a", "each.1.b", "each.1.c", "z" })
        {
            await rig.RunAsync(key);
        }

        // Assert
        Assert.Equal(["each.0.b"], afterTheFirst);
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(runId));
        Assert.Equal(rig.Executed.Count, rig.Executed.Distinct().Count());
    }

    /// <summary>
    /// A worker that evaluates the whole graph, because a deploy removed its step, records a skip in an iteration where another step is just ending. Then it fails, and its message goes to a
    /// replica that does not know this loop. The step that ends finds the skip there already and has to go on from it: nobody else will.
    /// </summary>
    /// <param name="isMixed">Whether a deploy changed the body meanwhile.</param>
    /// <param name="when">When the skip is recorded: while the step runs, or between the two reads of its continuation.</param>
    /// <param name="othersGoOn">Whether the other worker did not fail and has started the next iteration.</param>
    [Theory]
    [InlineData(false, "running", false)]
    [InlineData(false, "continuing", false)]
    [InlineData(false, "continuing", true)]
    [InlineData(true, "running", false)]
    [InlineData(true, "continuing", false)]
    [InlineData(true, "continuing", true)]
    public async Task AnotherWorkerHasRecordedTheSkip_TheStepThatEndsGoesOnFromIt_AndTheLoopKeepsItsLimit(bool isMixed, string when, bool othersGoOn)
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, _) => key == "each.0.a" ? StepStatus.Failed : StepStatus.Succeeded };
        var body = new StepCollection { ["a"] = Work(), ["y"] = Work("a"), ["w"] = Work("y") };
        await rig.DeployAsync(LoopFlow("1", 4, 1, isMixed ? new StepCollection { ["a"] = Work(), ["y"] = Work("a") } : body));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        await rig.DeployAsync(LoopFlow("2", 4, 1, body));
        var recorded = 0;

        async Task RecordAsync(params string[] keys)
        {
            foreach (var key in keys)
            {
                Assert.True(await rig.Store.TryRecordSkippedStepAsync(new StepSkip(runId, key, "Work", StepSkipReasons.PrerequisitesUnmet)));
                recorded++;
            }
        }

        if (when == "running")
        {
            rig.InHandler = async key =>
            {
                rig.InHandler = null;
                await RecordAsync("each.0.y");
            };
        }
        else
        {
            rig.BeforeCall = async (method, args) =>
            {
                if (method == nameof(IFlowRunRuntimeStore.GetStepStatusesAsync) && args is [_, IReadOnlyCollection<string> keys] && keys.Contains("each.0.y") && !keys.Contains("each"))
                {
                    // What the step that ends leads to is read. The loop has been looked at before.
                    rig.BeforeCall = null;
                    await RecordAsync(othersGoOn ? ["each.0.y", "each.0.w"] : ["each.0.y"]);
                    if (othersGoOn)
                    {
                        Assert.True(await rig.Store.TryRecordDispatchAsync(runId, "each.1.a"));
                        rig.Queue.Add(new StepInstance("each.1.a", "Work") { RunId = runId });
                    }
                }
            };
        }

        // Act
        await rig.RunAsync("each.0.a");
        var afterTheSkip = rig.Keys;
        for (var i = 0; i < 50 && rig.Queue.Count > 0; i++)
        {
            await rig.RunAsync(rig.Queue[0].Key);
        }

        // Assert
        Assert.Equal(othersGoOn ? 2 : 1, recorded);
        Assert.Equal(["each.1.a"], afterTheSkip);
        Assert.Equal("z", rig.Executed[^1]);
        Assert.Equal("Failed", await rig.Store.GetRunStatusAsync(runId));
        Assert.Equal(rig.Executed.Count, rig.Executed.Distinct().Count());
    }

    /// <summary>
    /// As above, but the skipped step is one that a deploy has added to the body and that follows from a step which was over before. The worker whose step ends finds it missing, and is refused when it records the skip.
    /// </summary>
    /// <param name="hasWhen">Whether a <c>When</c> clause rules the step out, and not the status of the step before it.</param>
    /// <param name="iteration">The iteration: the one of the step that ends, or one that had ended before the deploy.</param>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    public async Task ChangedBody_AnotherWorkerRecordsTheSkipFirst_TheLoopStillGoesOn(bool hasWhen, int iteration)
    {
        // Arrange
        var rig = new Rig();
        await rig.DeployAsync(LoopFlow("1", 4, 1, new StepCollection { ["a"] = Work(), ["x"] = Work() }));
        var runId = await rig.TriggerAsync();
        foreach (var key in new[] { "each", "each.0.a", "each.0.x", "each.1.a" })
        {
            await rig.RunAsync(key);
        }

        await rig.DeployAsync(LoopFlow("2", 4, 1, new StepCollection { ["a"] = Work(), ["c"] = RuledOut(hasWhen), ["x"] = Work() }));
        var recorded = 0;
        rig.BeforeCall = async (_, args) =>
        {
            if (args is [StepSkip skip] && skip.StepKey == $"each.{iteration}.c")
            {
                rig.BeforeCall = null;
                Assert.True(await rig.Store.TryRecordSkippedStepAsync(new StepSkip(runId, skip.StepKey, "Work", StepSkipReasons.PrerequisitesUnmet)));
                recorded++;
            }
        };

        // Act
        await rig.RunAsync("each.1.x");
        var afterTheSkip = rig.Keys;
        for (var i = 0; i < 50 && rig.Queue.Count > 0; i++)
        {
            await rig.RunAsync(rig.Queue[0].Key);
        }

        // Assert
        Assert.Equal(1, recorded);
        Assert.Equal(["each.2.a", "each.2.x"], afterTheSkip);
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(runId));
        Assert.Equal(rig.Executed.Count, rig.Executed.Distinct().Count());

        static StepMetadata RuledOut(bool hasWhen)
        {
            var step = Work("a");
            step.RunAfter["a"] = hasWhen ? new RunAfterCondition { Statuses = [StepStatus.Succeeded], When = "1 == 2" } : new RunAfterCondition { Statuses = [StepStatus.Failed] };
            return step;
        }
    }

    /// <summary>
    /// As above, but the other worker recorded two skips in a row and stopped before the third.
    /// </summary>
    [Fact]
    public async Task AnotherWorkerStoppedAfterTwoSkips_TheStepThatEndsRecordsTheThird()
    {
        // Arrange - c, d and e follow from each other, and c is ruled out by m
        var rig = new Rig { Outcome = static (key, _) => key == "each.0.m" ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(LoopFlow("1", 2, 1, new StepCollection { ["m"] = Work(), ["c"] = Work("m"), ["d"] = Work("c"), ["e"] = Work("d") }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        rig.InHandler = async _ =>
        {
            rig.InHandler = null;
            foreach (var skipped in new[] { "each.0.c", "each.0.d" })
            {
                Assert.True(await rig.Store.TryRecordSkippedStepAsync(new StepSkip(runId, skipped, "Work", StepSkipReasons.PrerequisitesUnmet)));
            }
        };

        // Act
        await rig.RunAsync("each.0.m");

        // Assert
        Assert.Equal(StepStatus.Skipped, (await rig.Store.GetStepStatusesAsync(runId))["each.0.e"]);
        Assert.Equal(["each.1.m"], rig.Keys);
    }

    /// <summary>A step that a deploy removed leads to skips in an outer and an inner loop at once, both of which are still open. The row of the inner loop belongs to both.</summary>
    [Fact]
    public async Task RemovedStep_LeadsToSkipsInAnOuterAndAnInnerLoop_BothGoOn()
    {
        // Arrange - y and c are new and ruled out; nobody has looked at them
        var rig = new Rig();
        static StepMetadata AfterFailure(string key) => new() { Type = "Work", RunAfter = new RunAfterCollection { [key] = [StepStatus.Failed] } };
        static StepCollection Steps(StepCollection inner, params (string Key, StepMetadata Step)[] more)
        {
            var body = new StepCollection { ["m"] = Work(), ["in"] = Items(1, Loop(1, inner)) };
            foreach (var (key, step) in more)
            {
                body[key] = step;
            }

            return new StepCollection { ["each"] = Items(2, Loop(1, body)) };
        }

        var first = Steps(new StepCollection { ["a"] = Work(), ["b"] = Work() });
        first["r"] = Work();
        await rig.DeployAsync(Flow(FlowId, "1", first));
        var runId = await rig.TriggerAsync();
        foreach (var key in new[] { "each", "each.0.m", "each.0.in", "each.0.in.0.a" })
        {
            await rig.RunAsync(key);
        }

        await rig.DeployAsync(Flow(FlowId, "2", Steps(new StepCollection { ["a"] = Work(), ["b"] = Work(), ["y"] = AfterFailure("a") }, ("c", AfterFailure("m")), ("n", AfterFailure("c")))));

        // Act
        await rig.RunAsync("r");
        var rows = await rig.Store.GetStepStatusesAsync(runId);
        for (var i = 0; i < 50 && rig.Queue.Count > 0; i++)
        {
            await rig.RunAsync(rig.Queue[0].Key);
        }

        // Assert
        Assert.Equal((StepStatus.Skipped, StepStatus.Skipped, StepStatus.Skipped), (rows["each.0.in.0.y"], rows["each.0.c"], rows["each.0.n"]));
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(runId));
        Assert.Equal(rig.Executed.Count, rig.Executed.Distinct().Count());
    }

    /// <summary>
    /// Two workers go through iterations that were over before the deploy and miss a new step. Where one finds that the other was first with a skip, it keeps the slot of the iteration it has ended itself.
    /// </summary>
    [Fact]
    public async Task ChangedBody_AnotherWorkerSkipsInAnOldIteration_TheSlotOfTheOwnOneIsStillUsed()
    {
        // Arrange - c follows from a failure of a: it is ruled out in iteration 0, and due in 1 to 5; 6 and 7 are under way
        var rig = new Rig { Outcome = static (key, _) => key is "each.1.a" or "each.2.a" or "each.3.a" or "each.4.a" or "each.5.a" ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(LoopFlow("1", 8, 2, new StepCollection { ["a"] = Work(), ["x"] = Work() }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        for (var i = 0; i < 6; i++)
        {
            await rig.RunAsync($"each.{i}.a");
            await rig.RunAsync($"each.{i}.x");
        }

        await rig.RunAsync("each.6.a");
        var c = Work("a");
        c.RunAfter["a"] = new RunAfterCondition { Statuses = [StepStatus.Failed] };
        await rig.DeployAsync(LoopFlow("2", 8, 2, new StepCollection { ["a"] = Work(), ["c"] = c, ["x"] = Work() }));
        await rig.RunAsync("each.7.a");
        rig.BeforeCall = async (_, args) =>
        {
            if (args is [StepSkip { StepKey: "each.0.c" } skip])
            {
                // The worker that ended 7 is first, and gives its own slot to 1.
                rig.BeforeCall = null;
                Assert.True(await rig.Store.TryRecordSkippedStepAsync(new StepSkip(runId, skip.StepKey, "Work", StepSkipReasons.PrerequisitesUnmet)));
                Assert.True(await rig.Store.TryRecordDispatchAsync(runId, "each.1.c"));
                rig.Queue.Clear();
                rig.Queue.Add(new StepInstance("each.1.c", "Work") { RunId = runId });
            }
        };

        // Act
        await rig.Store.RecordStepStartAsync(runId, "each.7.x", "Work", null, "other");
        await rig.Store.RecordStepCompleteAsync(runId, "each.7.x", nameof(StepStatus.Succeeded), null, null);
        await rig.RunAsync("each.6.x");

        // Assert
        Assert.Equal(["each.1.c", "each.2.c"], rig.Keys);
    }

    /// <summary>As above, and the old iteration has a step to run as well. It is sent once, whichever worker does it, and takes the one slot there is.</summary>
    /// <param name="othersGoOn">Whether the other worker has sent that step already, or failed before.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangedBody_AnotherWorkerSkipsInAnOldIterationThatGoesOn_ItsNextStepIsSentOnce(bool othersGoOn)
    {
        // Arrange
        var rig = new Rig();
        await rig.DeployAsync(LoopFlow("1", 3, 1, new StepCollection { ["a"] = Work(), ["x"] = Work() }));
        var runId = await rig.TriggerAsync();
        foreach (var key in new[] { "each", "each.0.a", "each.0.x", "each.1.a" })
        {
            await rig.RunAsync(key);
        }

        var c = Work("a");
        c.RunAfter["a"] = new RunAfterCondition { Statuses = [StepStatus.Failed] };
        await rig.DeployAsync(LoopFlow("2", 3, 1, new StepCollection { ["a"] = Work(), ["c"] = c, ["k"] = Work("a"), ["x"] = Work() }));
        await rig.RunAsync("each.1.x");
        Assert.Equal(["each.1.k"], rig.Keys);
        var recorded = 0;
        rig.BeforeCall = async (_, args) =>
        {
            if (args is [StepSkip { StepKey: "each.0.c" } skip])
            {
                rig.BeforeCall = null;
                Assert.True(await rig.Store.TryRecordSkippedStepAsync(new StepSkip(runId, skip.StepKey, "Work", StepSkipReasons.PrerequisitesUnmet)));
                recorded++;
                if (othersGoOn)
                {
                    Assert.True(await rig.Store.TryRecordDispatchAsync(runId, "each.0.k"));
                    rig.Queue.Add(new StepInstance("each.0.k", "Work") { RunId = runId });
                }
            }
        };

        // Act
        await rig.RunAsync("each.1.k");
        var afterTheSkip = rig.Keys;
        for (var i = 0; i < 50 && rig.Queue.Count > 0; i++)
        {
            await rig.RunAsync(rig.Queue[0].Key);
        }

        // Assert
        Assert.Equal(1, recorded);
        Assert.Equal(["each.0.k"], afterTheSkip);
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(runId));
        Assert.Equal(rig.Executed.Count, rig.Executed.Distinct().Count());
    }

    /// <summary>As above, and the other worker is first every time: the whole run must not be read again for each of those iterations.</summary>
    [Fact]
    public async Task ChangedBody_TwoWorkersSkipInManyOldIterations_TheRunIsNotReadForEach()
    {
        // Arrange
        const int old = 60;
        var rig = new Rig();
        await rig.DeployAsync(LoopFlow("1", old + 2, 1, new StepCollection { ["a"] = Work(), ["x"] = Work() }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        for (var i = 0; i < old; i++)
        {
            await rig.RunAsync($"each.{i}.a");
            await rig.RunAsync($"each.{i}.x");
        }

        await rig.RunAsync($"each.{old}.a");
        var c = Work("a");
        c.RunAfter["a"] = new RunAfterCondition { Statuses = [StepStatus.Failed] };
        await rig.DeployAsync(LoopFlow("2", old + 2, 1, new StepCollection { ["a"] = Work(), ["c"] = c, ["x"] = Work() }));
        var (fullReads, refused) = (0, 0);
        rig.BeforeCall = async (method, args) =>
        {
            fullReads += method == nameof(IFlowRunRuntimeStore.GetStepStatusesAsync) && args.Length == 1 ? 1 : 0;
            if (args is [StepSkip skip] && skip.StepKey != $"each.{old}.c" && await rig.Store.TryRecordSkippedStepAsync(new StepSkip(runId, skip.StepKey, "Work", StepSkipReasons.PrerequisitesUnmet)))
            {
                refused++;
            }
        };

        // Act
        await rig.RunAsync($"each.{old}.x");

        // Assert
        Assert.Equal(old, refused);
        Assert.InRange(fullReads, 1, 5);
        Assert.Equal([$"each.{old + 1}.a", $"each.{old + 1}.x"], rig.Keys);
    }

    /// <summary>
    /// A step of the iteration was skipped long before its last step ends, in the ordinary way. The slot of the iteration is this worker's to give away, although iterations from before a deploy
    /// still miss a step.
    /// </summary>
    [Fact]
    public async Task ChangedBody_AStepWasSkippedEarly_TheIterationStillHandsItsSlotOn()
    {
        // Arrange - f fails, so d is skipped before x ends; b is new, and missing in the iterations that are over
        var rig = new Rig { Outcome = static (key, _) => key.EndsWith(".f", StringComparison.Ordinal) ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(LoopFlow("1", 8, 2, new StepCollection { ["f"] = Work(), ["x"] = Work(), ["d"] = Work("f", "x") }));
        var runId = await rig.TriggerAsync();
        foreach (var key in new[] { "each", "each.0.f", "each.0.x", "each.1.f", "each.1.x" })
        {
            await rig.RunAsync(key);
        }

        var b = Work("x");
        b.RunAfter["x"] = new RunAfterCondition { Statuses = [StepStatus.Failed] };
        await rig.DeployAsync(LoopFlow("2", 8, 2, new StepCollection { ["f"] = Work(), ["x"] = Work(), ["d"] = Work("f", "x"), ["b"] = b }));
        await rig.RunAsync("each.2.f");
        var before = await rig.Store.GetStepStatusesAsync(runId);

        // Act
        await rig.RunAsync("each.2.x");

        // Assert
        Assert.Equal(StepStatus.Skipped, before["each.2.d"]);
        Assert.Equal(["each.3.f", "each.3.x", "each.4.f", "each.4.x"], rig.Keys.Order());
    }

    /// <summary>
    /// A retried step goes to sleep, and its worker finishes what the attempt before left undone. That fails, and the message of the next look has been and gone in the meantime.
    /// </summary>
    /// <param name="isOldCheck">Whether a check from before the retry runs it, whose message does not say that the step was retried.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinishingTheEarlierAttemptFails_WhenTheStepIsOverByThen_AMessageComesBackForIt(bool isOldCheck)
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, attempt) => key != "each.0.a" ? StepStatus.Succeeded : attempt switch { 1 => StepStatus.Failed, 2 => StepStatus.Pending, _ => StepStatus.Succeeded } };
        await rig.DeployAsync(LoopFlow("1", 2, 1, new StepCollection { ["a"] = new StepMetadata { Type = "Work", Inputs = { ["x"] = 1 } }, ["b"] = Work("a") }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        await rig.RunAsync("each.0.a");
        await rig.RetryAsync(runId, "each.0.a");
        if (isOldCheck)
        {
            rig.Queue.RemoveAll(step => step.Key == "each.0.a");
            rig.Queue.Add(new StepInstance("each.0.a", "Work") { RunId = runId, Inputs = new Dictionary<string, object?> { [FlowOrchestratorEngine.RecheckInput] = true } });
        }

        Before(
            rig,
            static (method, args) => method == nameof(IFlowRunRuntimeStore.GetStepStatusesAsync) && args is [_, IReadOnlyCollection<string> keys] && keys.SequenceEqual(["each"]),
            async () =>
            {
                await rig.RunAsync("each.0.a");
                await FailAsync();
            });

        // Act
        await rig.RunAsync("each.0.a");

        // Assert
        Assert.Equal("Succeeded", (await rig.Store.GetStepAsync(runId, "each.0.a"))!.Status);
        var message = Assert.Single(rig.Queue, step => step.Key == "each.0.a");
        Assert.True(message.Inputs.ContainsKey(FlowOrchestratorEngine.RetryInput));
        Assert.Equal(1, message.Inputs["x"]);
        Assert.NotEqual(default, message.ScheduledTime);
        await SettleAsync(rig);
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(runId));
        Assert.Equal(3, rig.Executed.Count(key => key == "each.0.a"));
    }

    /// <summary>The database is away when the step has gone to sleep. The next look is on its way; a message that came back as well would start a second chain of them.</summary>
    [Fact]
    public async Task FinishingTheEarlierAttemptFails_WhenNothingCanBeRead_TheStepIsCheckedByOneMessageOnly()
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, attempt) => key != "each.0.a" ? StepStatus.Succeeded : attempt switch { 1 => StepStatus.Failed, 2 => StepStatus.Pending, _ => StepStatus.Succeeded } };
        await rig.DeployAsync(LoopFlow("1", 2, 1, new StepCollection { ["a"] = Work(), ["b"] = Work("a") }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        await rig.RunAsync("each.0.a");
        await rig.RetryAsync(runId, "each.0.a");
        var isAway = false;
        rig.BeforeCall = (method, args) =>
        {
            isAway |= method == nameof(IFlowRunRuntimeStore.GetStepStatusesAsync) && args is [_, IReadOnlyCollection<string> keys] && keys.SequenceEqual(["each"]);
            return isAway ? FailAsync() : Task.CompletedTask;
        };

        // Act
        await rig.RunAsync("each.0.a");
        rig.BeforeCall = null;

        // Assert
        Assert.Single(rig.Keys, "each.0.a");
    }

    /// <summary>How the step of the iteration under way comes to run after the deploy.</summary>
    public enum How
    {
        /// <summary>Its worker died, and the lease sweep sends it again.</summary>
        WorkerDied,

        /// <summary>It is polled again by a message that 2.0.2 scheduled, which has no mark.</summary>
        PollOfOldPackage,

        /// <summary>It is polled again.</summary>
        PollOfThisPackage,

        /// <summary>For the first time.</summary>
        NormalFirstDelivery,

        /// <summary>The in-memory runtime over a durable store restarts, and startup recovery sends it again.</summary>
        InMemoryRestart
    }

    /// <summary>ConcurrencyLimit 1; a deploy adds step c to the body while iteration 1 is at step a.</summary>
    [Theory]
    [InlineData(How.WorkerDied)]
    [InlineData(How.PollOfOldPackage)]
    [InlineData(How.InMemoryRestart)]
    [InlineData(How.PollOfThisPackage)]
    [InlineData(How.NormalFirstDelivery)]
    public async Task ChangedBody_LimitOne_NeverTwoIterationsAtOnce(How how)
    {
        // Arrange
        var rig = new Rig { Outcome = (key, n) => key == "each.1.a" && n == 1 && how is How.PollOfOldPackage or How.PollOfThisPackage or How.InMemoryRestart ? StepStatus.Pending : StepStatus.Succeeded };
        await rig.DeployAsync(LoopFlow("1", 4, 1, new StepCollection { ["a"] = Work(), ["b"] = Work("a") }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        await rig.RunAsync("each.0.a");
        await rig.RunAsync("each.0.b");
        Assert.Equal(["each.1.a"], rig.Keys);
        if (how == How.WorkerDied)
        {
            await rig.DieInHandlerAsync(runId, "each.1.a");
        }
        else if (how != How.NormalFirstDelivery)
        {
            await rig.RunAsync("each.1.a");
            if (how == How.PollOfOldPackage)
            {
                Assert.True(rig.Queue.Single().Inputs.Remove("__recheck"));
            }
        }

        // Act
        await rig.DeployAsync(LoopFlow("2", 4, 1, new StepCollection { ["a"] = Work(), ["b"] = Work("a"), ["c"] = how == How.InMemoryRestart ? Work("a") : Work() }));
        if (how == How.WorkerDied)
        {
            await rig.SweepAsync();
        }
        else if (how == How.InMemoryRestart)
        {
            await rig.RestartInMemoryAsync();
        }

        var log = new List<string>();
        var most = 0;
        for (var i = 0; i < 100 && rig.Queue.Count > 0; i++)
        {
            log.Add($"[{string.Join(",", rig.Keys)}]");
            most = Math.Max(most, rig.Keys.Where(k => k.StartsWith("each.", StringComparison.Ordinal)).Select(k => k.Split('.')[1]).Distinct().Count());
            await rig.RunAsync(rig.Queue[0].Key);
        }

        // Assert
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(runId));
        Assert.True(most == 1, $"{most} iterations at once: {string.Join(" ", log)}");
    }

    /// <summary>The same limit when the message of iteration 1's step is delivered again because its continuation failed.</summary>
    [Fact]
    public async Task ChangedBody_LimitOne_MessageDeliveredAgain_ItsOwnIterationGoesOnFirst()
    {
        // Arrange
        var rig = new Rig();
        await rig.DeployAsync(LoopFlow("1", 4, 1, new StepCollection { ["a"] = Work(), ["b"] = Work("a") }));
        _ = await rig.TriggerAsync();
        await rig.RunAsync("each");
        await rig.RunAsync("each.0.a");
        await rig.RunAsync("each.0.b");
        await rig.DeployAsync(LoopFlow("2", 4, 1, new StepCollection { ["a"] = Work(), ["b"] = Work("a"), ["c"] = Work("a") }));
        rig.OnSend = step =>
        {
            rig.OnSend = null;
            rig.Queue.Remove(step);
            throw new TimeoutException("The queue is throttled.");
        };

        // Act
        await rig.RunAsync("each.1.a");
        await rig.RunAsync("each.1.a");

        // Assert
        Assert.True(rig.Keys.Select(k => k.Split('.')[1]).Distinct().Count() == 1, $"at once: {string.Join(",", rig.Keys)}");
    }

    /// <summary>ConcurrencyLimit 2; iteration 1 waits for something from outside; iteration 2 is taken over from a dead worker.</summary>
    [Theory]
    [InlineData(How.WorkerDied)]
    [InlineData(How.PollOfOldPackage)]
    [InlineData(How.InMemoryRestart)]
    [InlineData(How.NormalFirstDelivery)]
    public async Task ChangedBody_LimitTwo_OneIterationWaits_TheOthersGoOn(How how)
    {
        // Arrange
        var open = false;
        var rig = new Rig { Outcome = (key, n) => (key == "each.1.a" && !open) || (key == "each.2.a" && n == 1 && how is How.PollOfOldPackage or How.InMemoryRestart) ? StepStatus.Pending : StepStatus.Succeeded };
        await rig.DeployAsync(LoopFlow("1", 6, 2, new StepCollection { ["a"] = Work() }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        await rig.RunAsync("each.1.a");
        await rig.RunAsync("each.0.a");
        Assert.Equal(["each.1.a", "each.2.a"], rig.Keys.Order());
        if (how == How.WorkerDied)
        {
            await rig.DieInHandlerAsync(runId, "each.2.a");
        }
        else if (how == How.InMemoryRestart)
        {
            await rig.RunAsync("each.2.a");
        }
        else if (how == How.PollOfOldPackage)
        {
            await rig.RunAsync("each.2.a");
            rig.Queue.Single(s => s.Key == "each.2.a").Inputs.Remove("__recheck");
        }

        // Act - everything but the waiting iteration runs.
        await rig.DeployAsync(LoopFlow("2", 6, 2, new StepCollection { ["a"] = Work(), ["c"] = Work() }));
        if (how == How.WorkerDied)
        {
            await rig.SweepAsync();
        }
        else if (how == How.InMemoryRestart)
        {
            await rig.RestartInMemoryAsync();
        }

        for (var i = 0; i < 100 && rig.Keys.Any(k => k != "each.1.a"); i++)
        {
            await rig.RunAsync(rig.Keys.First(k => k != "each.1.a"));
        }

        var rows = string.Join(" ", (await rig.Store.GetStepStatusesAsync(runId)).OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}={s.Value}"));
        var waiting = rig.Executed.Distinct().Count(k => k.StartsWith("each.", StringComparison.Ordinal));

        open = true;
        for (var i = 0; i < 100 && rig.Queue.Count > 0; i++)
        {
            await rig.RunAsync(rig.Queue[0].Key);
        }

        // Assert - 6 iterations of 2 steps, less the waiting one's a (which has polled) and its c.
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(runId));
        Assert.True(waiting >= 11, $"while iteration 1 waited, only {waiting} body steps ran: {rows}");
    }

    /// <summary>
    /// The worker of a loop step died after its fan-out over 3 items. A deploy adds a step to the body, and the loop step runs again
    /// over 2 items with a limit of 1, while the third iteration of the first fan-out is still at work.
    /// </summary>
    [Fact]
    public async Task LoopStepTakenOver_WithFewerItems_TheEndOfAnIterationThatIsGoneStillFreesItsSlot()
    {
        // Arrange
        var rig = new Rig();
        var body = new StepCollection { ["x"] = Work() };
        await rig.DeployAsync(LoopFlow("1", 3, 3, body));
        var runId = await rig.TriggerAsync();
        await rig.DieAfterFanOutAsync(runId, "each", 3, body);
        await rig.RunAsync("each.0.x");
        await rig.RunAsync("each.1.x");
        await rig.DeployAsync(LoopFlow("2", 2, 1, new StepCollection { ["x"] = Work(), ["y"] = Work("x") }));

        // Act
        await rig.SweepAsync();
        await rig.RunAsync("each");
        while (rig.Keys.Count(k => k == "each.2.x") > 1)
        {
            // The sweep sent it once more; that message comes while the step runs, and ends.
            rig.Queue.RemoveAt(rig.Queue.FindIndex(s => s.Key == "each.2.x"));
        }

        for (var i = 0; i < 100 && rig.Queue.Count > 0; i++)
        {
            await rig.RunAsync(rig.Queue[0].Key);
        }

        // Assert
        var rows = string.Join(" ", (await rig.Store.GetStepStatusesAsync(runId)).OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}={s.Value}"));
        Assert.True(await rig.Store.GetRunStatusAsync(runId) == "Succeeded", rows);
    }

    /// <summary>
    /// Iteration 2 was started half way: it has w and misses x. The signal step of iteration 0 is retried by an operator, waits
    /// again, and is woken by its signal.
    /// </summary>
    [Fact]
    public async Task RetriedSignalStep_WokenByItsSignal_StillFinishesWhatTheFirstAttemptLeft()
    {
        // Arrange
        var rig = new Rig();
        var wait = new StepMetadata { Type = WaitForSignalHandler.StepTypeName, Inputs = new Dictionary<string, object?> { ["signalName"] = "go", ["timeoutSeconds"] = 60 } };
        await rig.DeployAsync(LoopFlow("1", 5, 2, new StepCollection { ["w"] = wait, ["x"] = Work() }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        await rig.RunAsync("each.0.x");
        await rig.RunAsync("each.1.x");
        await rig.RunAsync("each.0.w");
        await rig.RunAsync("each.1.w");
        await rig.HalfDoneStartAsync(runId, failing: "each.0.w", other: "each.1.w", missing: "each.2.x");
        await rig.SettleAsync(runId, except: "each.0.w");

        // Act - the operator is faster than the broker's redelivery of the failed message.
        await rig.RetryAsync(runId, "each.0.w");
        await rig.RunAsync("each.0.w", last: true);
        await rig.SettleAsync(runId);

        // Assert
        var rows = string.Join(" ", (await rig.Store.GetStepStatusesAsync(runId)).OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}={s.Value}"));
        Assert.True(await rig.Store.GetRunStatusAsync(runId) != "Running", $"stuck, queue [{string.Join(",", rig.Keys)}]: {rows}");
    }

    /// <summary>As above with a polling step whose own message, delivered again, wins the retried step before the retry's message.</summary>
    [Fact]
    public async Task RetriedPollStep_WonByTheRedeliveredPollMessage_StillFinishesWhatTheFirstAttemptLeft()
    {
        // Arrange - each.N.w polls once; each.0.w then fails, and succeeds when it is retried.
        var rig = new Rig { Outcome = static (key, n) => key.EndsWith(".w", StringComparison.Ordinal) && n == 1 ? StepStatus.Pending : key == "each.0.w" && n == 2 ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(LoopFlow("1", 5, 2, new StepCollection { ["w"] = Work(), ["x"] = Work() }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        await rig.RunAsync("each.0.x");
        await rig.RunAsync("each.1.x");
        await rig.RunAsync("each.0.w");
        await rig.RunAsync("each.1.w");
        await rig.HalfDoneStartAsync(runId, failing: "each.0.w", other: "each.1.w", missing: "each.2.x");
        await rig.SettleAsync(runId, except: "each.0.w");

        // Act - the redelivered poll message starts first; the retry's message arrives while its handler runs.
        await rig.RetryAsync(runId, "each.0.w");
        rig.InHandler = async key =>
        {
            if (key == "each.0.w")
            {
                rig.InHandler = null;
                await rig.RunAsync("each.0.w", last: true);
            }
        };
        await rig.RunAsync("each.0.w");
        await rig.SettleAsync(runId);

        // Assert
        var rows = string.Join(" ", (await rig.Store.GetStepStatusesAsync(runId)).OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}={s.Value}"));
        Assert.True(await rig.Store.GetRunStatusAsync(runId) != "Running", $"stuck, queue [{string.Join(",", rig.Keys)}]: {rows}");
    }

    /// <summary>As above, with a step that does not wait: its own first message, delivered again, wins the retried step.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetriedStep_WonByItsRedeliveredFirstMessage_StillFinishesWhatTheFirstAttemptLeft(bool leases)
    {
        // Arrange
        var rig = new Rig(leases) { Outcome = static (key, n) => key == "each.0.w" && n == 1 ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(LoopFlow("1", 5, 2, new StepCollection { ["w"] = Work(), ["x"] = Work() }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        await rig.RunAsync("each.0.x");
        await rig.RunAsync("each.1.x");
        await rig.HalfDoneStartAsync(runId, failing: "each.0.w", other: "each.1.w", missing: "each.2.x");
        await rig.SettleAsync(runId, except: "each.0.w");

        // Act
        await rig.RetryAsync(runId, "each.0.w");
        rig.InHandler = async key =>
        {
            if (key == "each.0.w")
            {
                rig.InHandler = null;
                await rig.RunAsync("each.0.w", last: true);
            }
        };
        await rig.RunAsync("each.0.w");
        await rig.SettleAsync(runId);

        // Assert
        var rows = string.Join(" ", (await rig.Store.GetStepStatusesAsync(runId)).OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}={s.Value}"));
        Assert.True(await rig.Store.GetRunStatusAsync(runId) != "Running", $"stuck, queue [{string.Join(",", rig.Keys)}]: {rows}");
    }

    /// <summary>A deploy removes a loop and another step. That other step's message is repeated while an old replica executes an iteration.</summary>
    [Fact]
    public async Task RemovedLoop_WithAnIterationAtWorkOnAnOldReplica_IsNotClosedByTheRepeatedMessageOfAnotherRemovedStep()
    {
        // Arrange
        var rig = new Rig();
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["s"] = Work(), ["each"] = Items(3, Loop(1, new StepCollection { ["a"] = Work() })), ["z"] = Work("each") }));
        var runId = await rig.TriggerAsync();
        rig.Queue.Add(new StepInstance("s", "Work") { RunId = runId });
        await rig.RunAsync("s");
        await rig.RunAsync("each");
        string? loop = null;
        rig.InHandler = async key =>
        {
            if (key == "each.0.a")
            {
                rig.InHandler = null;
                var old = rig.Current;
                await rig.DeployAsync(Flow(FlowId, "2", new StepCollection { ["y"] = Work(), ["z"] = Work("y") }));
                await rig.RunAsync("s");
                loop = (await rig.Store.GetStepStatusesAsync(runId))["each"].ToString();
                rig.Current = old;
            }
        };

        // Act
        await rig.RunAsync("each.0.a");
        for (var i = 0; i < 100 && rig.Queue.Count > 0; i++)
        {
            await rig.RunAsync(rig.Queue[0].Key);
        }

        // Assert
        var rows = string.Join(" ", (await rig.Store.GetStepStatusesAsync(runId)).OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}={s.Value}"));
        Assert.True(loop == "Running", $"loop {loop} while each.0.a ran; ran [{string.Join(",", rig.Executed)}], run {await rig.Store.GetRunStatusAsync(runId)}: {rows}");
    }

    private static IFlowDefinition Nested(string version, int limit, bool withB, bool withC)
    {
        var body = new StepCollection { ["inner"] = Items(1, Loop(1, new StepCollection { ["a"] = Work() })) };
        if (withB)
        {
            body["b"] = Work("inner");
        }

        if (withC)
        {
            body["c"] = Work();
        }

        return LoopFlow(version, 5, limit, body);
    }

    /// <summary>The step that runs again is in a nested loop; the body of the loop around it changed. Limit 2, iteration 1 waits.</summary>
    [Theory]
    [InlineData(How.WorkerDied)]
    [InlineData(How.PollOfOldPackage)]
    [InlineData(How.NormalFirstDelivery)]
    public async Task Nested_OuterBodyChanged_LimitTwo_OneIterationWaits_TheOthersGoOn(How how)
    {
        // Arrange
        var open = false;
        var rig = new Rig { Outcome = (key, n) => (key == "each.1.inner.0.a" && !open) || (key == "each.2.inner.0.a" && n == 1 && how == How.PollOfOldPackage) ? StepStatus.Pending : StepStatus.Succeeded };
        await rig.DeployAsync(Nested("1", 2, withB: false, withC: false));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        await rig.RunAsync("each.1.inner");
        await rig.RunAsync("each.1.inner.0.a");
        await rig.RunAsync("each.0.inner");
        await rig.RunAsync("each.0.inner.0.a");
        await rig.RunAsync("each.2.inner");
        Assert.Equal(["each.1.inner.0.a", "each.2.inner.0.a"], rig.Keys.Order());
        if (how == How.WorkerDied)
        {
            await rig.DieInHandlerAsync(runId, "each.2.inner.0.a");
        }
        else if (how == How.PollOfOldPackage)
        {
            await rig.RunAsync("each.2.inner.0.a");
            rig.Queue.Single(s => s.Key == "each.2.inner.0.a").Inputs.Remove("__recheck");
        }

        // Act
        await rig.DeployAsync(Nested("2", 2, withB: false, withC: true));
        if (how == How.WorkerDied)
        {
            await rig.SweepAsync();
        }

        for (var i = 0; i < 100 && rig.Keys.Any(k => k != "each.1.inner.0.a"); i++)
        {
            await rig.RunAsync(rig.Keys.First(k => k != "each.1.inner.0.a"));
        }

        var rows = Rows(await rig.Store.GetStepStatusesAsync(runId));
        var finished = Enumerable.Range(0, 5).Count(i => rig.Executed.Contains($"each.{i}.c"));
        open = true;
        for (var i = 0; i < 100 && rig.Queue.Count > 0; i++)
        {
            await rig.RunAsync(rig.Queue[0].Key);
        }

        // Assert
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(runId));
        Assert.True(finished >= 4, $"while iteration 1 waited, {finished} of the 4 others got their c: {rows}");
    }

    /// <summary>The same with limit 1: never two outer iterations at once.</summary>
    [Theory]
    [InlineData(How.WorkerDied)]
    [InlineData(How.NormalFirstDelivery)]
    public async Task Nested_OuterBodyChanged_LimitOne(How how)
    {
        // Arrange
        var rig = new Rig();
        await rig.DeployAsync(Nested("1", 1, withB: true, withC: false));
        var runId = await rig.TriggerAsync();
        foreach (var key in new[] { "each", "each.0.inner", "each.0.inner.0.a", "each.0.b", "each.1.inner" })
        {
            await rig.RunAsync(key);
        }

        if (how == How.WorkerDied)
        {
            await rig.DieInHandlerAsync(runId, "each.1.inner.0.a");
        }

        // Act
        await rig.DeployAsync(Nested("2", 1, withB: true, withC: true));
        if (how == How.WorkerDied)
        {
            await rig.SweepAsync();
        }

        var most = 0;
        var log = new List<string>();
        for (var i = 0; i < 100 && rig.Queue.Count > 0; i++)
        {
            log.Add($"[{string.Join(",", rig.Keys)}]");
            most = Math.Max(most, rig.Keys.Where(k => k.StartsWith("each.", StringComparison.Ordinal)).Select(k => k.Split('.')[1]).Distinct().Count());
            await rig.RunAsync(rig.Queue[0].Key);
        }

        // Assert
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(runId));
        Assert.True(most == 1, $"{most} at once: {string.Join(" ", log)}");
    }

    /// <summary>
    /// One entry step per iteration, so an iteration whose send failed has not begun at all, while the one after it has. Then a deploy
    /// lowers the limit, the message comes back, and the two iterations at work end at the same time.
    /// </summary>
    [Fact]
    public async Task SendOfAnIterationFailed_LaterOneBegun_LimitLowered_LastTwoEndTogether()
    {
        // Arrange
        var rig = new Rig();
        await rig.DeployAsync(LoopFlow("1", 7, 3, new StepCollection { ["a"] = Work() }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        var rejected = false;
        rig.OnSend = async step =>
        {
            if (step.Key == "each.3.a" && !rejected)
            {
                rejected = true;
                rig.Queue.Remove(step);
                await rig.RunAsync("each.1.a");
                throw new TimeoutException("The queue is throttled.");
            }
        };
        await rig.RunAsync("each.0.a");
        Assert.Equal(["each.0.a", "each.2.a", "each.4.a"], rig.Keys.Order());

        // Act
        await rig.DeployAsync(LoopFlow("2", 7, 1, new StepCollection { ["a"] = Work() }));
        await rig.RunAsync("each.0.a");
        rig.BeforeCall = async (method, args) =>
        {
            if (method == nameof(IFlowRunRuntimeStore.CountSettledIterationsAsync))
            {
                rig.BeforeCall = null;
                await rig.RunAsync("each.4.a");
            }
        };
        var beforeLast = string.Join(",", rig.Keys);
        await rig.RunAsync("each.2.a");
        var afterLast = string.Join(",", rig.Keys);
        for (var i = 0; i < 100 && rig.Queue.Count > 0; i++)
        {
            await rig.RunAsync(rig.Queue[0].Key);
        }

        await rig.SweepAsync();
        TestContext.Current.TestOutputHelper!.WriteLine($"before [{beforeLast}] after [{afterLast}] ran [{string.Join(",", rig.Executed)}]");

        // Assert
        Assert.True(await rig.Store.GetRunStatusAsync(runId) != "Running", $"stuck, queue [{string.Join(",", rig.Keys)}]: {Rows(await rig.Store.GetStepStatusesAsync(runId))}");
    }

    /// <summary>
    /// s -> j -> k. s failed, j was skipped, the skip of k could not be recorded. The operator's retry has reset s and is about to send it,
    /// when the message of s comes back, wins the step, waits again, and looks at what is left to skip.
    /// </summary>
    [Fact]
    public async Task TopLevel_RetryResetsTheSkips_WhileTheRedeliveredMessageWaits_NothingStaysSkipped()
    {
        // Arrange
        var rig = new Rig { Outcome = (key, n) => key == "s" ? n == 1 ? StepStatus.Failed : n == 2 ? StepStatus.Pending : StepStatus.Succeeded : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["s"] = Work(), ["j"] = Work("s"), ["k"] = Work("j") }));
        var runId = await rig.TriggerAsync();
        rig.BeforeCall = (method, args) =>
        {
            if (args is [StepSkip { StepKey: "k" }])
            {
                rig.BeforeCall = null;
                throw new TimeoutException("The store is failing over.");
            }

            return Task.CompletedTask;
        };
        await rig.RunAsync("s");
        Assert.Equal("j=Skipped s=Failed", Rows(await rig.Store.GetStepStatusesAsync(runId)));

        // Act
        rig.AfterReset = () => rig.RunAsync("s");
        await rig.RetryAsync(runId, "s");
        for (var i = 0; i < 100 && rig.Queue.Count > 0; i++)
        {
            await rig.RunAsync(rig.Queue[0].Key);
        }

        // Assert
        Assert.Equal("j=Succeeded k=Succeeded s=Succeeded", Rows(await rig.Store.GetStepStatusesAsync(runId)));
    }

    /// <summary>What it costs when the in-memory runtime restarts with N iterations waiting, and when their timeouts come after the signals.</summary>
    [Fact]
    public async Task InMemoryRestart_WaitingIterations_TheCostOfAMessageDoesNotGrowWithTheLoop()
    {
        // Arrange
        const int few = 50;
        const int many = 200;

        // Act
        var small = await CostOfMessagesAsync(few);
        var large = await CostOfMessagesAsync(many);

        // Assert
        Assert.Equal(small, large);
    }

    /// <summary>Store calls and status rows per redelivered message, and per timeout that comes after its signal.</summary>
    private static async Task<(long Redelivered, long LateTimeout)> CostOfMessagesAsync(int items)
    {
        var rig = new Rig { Outcome = static (key, n) => key.StartsWith("each.", StringComparison.Ordinal) && n <= 2 ? StepStatus.Pending : StepStatus.Succeeded };
        await rig.DeployAsync(LoopFlow("1", items, int.MaxValue, new StepCollection { ["w"] = Work(), ["u"] = Work("w") }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        _ = await CostOfEachAsync(rig, items, _ => rig.RunAsync(rig.Queue[0].Key));

        await rig.RestartInMemoryAsync();
        Assert.Equal(items, rig.Queue.Count);
        var redelivered = await CostOfEachAsync(rig, items, _ => rig.RunAsync(rig.Queue[0].Key));

        // The signals: a nudge each, as the dispatcher sends it; the last iteration keeps waiting.
        _ = await CostOfEachAsync(rig, items - 1, i => rig.NudgeAsync(runId, $"each.{i}.w"));
        var lateTimeout = await CostOfEachAsync(rig, items - 1, i => rig.RunAsync($"each.{i}.w"));
        return (redelivered, lateTimeout);
    }

    /// <summary>Handles <paramref name="count"/> messages and returns the average cost of one.</summary>
    private static async Task<long> CostOfEachAsync(Rig rig, int count, Func<int, Task> handle)
    {
        rig.Cost = 0;
        for (var i = 0; i < count; i++)
        {
            await handle(i);
        }

        return (long)Math.Round((double)rig.Cost / count);
    }

    /// <summary>
    /// Two versions side by side. The old one skips d after a failed, the new one runs it and has sent it. The old one's skip cannot be
    /// recorded. The message of d then wins the step, and before its start is recorded the message of a comes back to the old replica.
    /// </summary>
    [Fact]
    public async Task SkipCannotBeRecorded_TheNewerReplicaStartsTheStep_WhileTheSkipIsRepeated()
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, _) => key == "each.0.a" ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(LoopFlow("1", 3, 1, new StepCollection { ["a"] = Work(), ["d"] = Work("a") }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        var old = rig.Current;
        await rig.DeployAsync(LoopFlow("2", 3, 1, new StepCollection { ["a"] = Work(), ["d"] = Work() }));
        var current = rig.Current;
        rig.Current = old;
        rig.BeforeCall = async (method, args) =>
        {
            if (args is [StepSkip skip])
            {
                rig.BeforeCall = null;
                Assert.Equal("each.0.d", skip.StepKey);
                Assert.True(await rig.Store.TryRecordDispatchAsync(runId, "each.0.d"));
                rig.Queue.Add(new StepInstance("each.0.d", "Work") { RunId = runId });
                throw new TimeoutException("The store is failing over.");
            }
        };
        await rig.RunAsync("each.0.a");
        Assert.Equal(["each.0.a", "each.0.d"], rig.Keys.Distinct().Order());

        // Act
        rig.Current = current;
        var rowBeforeStart = "none";
        rig.BeforeCall = async (method, args) =>
        {
            if (IsStartOf("each.0.d", method, args))
            {
                rig.BeforeCall = null;
                rig.Current = old;
                await rig.RunAsync("each.0.a");
                rig.Current = current;
                if ((await rig.Store.GetStepStatusesAsync(runId)).TryGetValue("each.0.d", out var row))
                {
                    rowBeforeStart = row.ToString();
                }
            }
        };
        var others = "";
        rig.InHandler = key =>
        {
            others = key == "each.0.d" ? string.Join(",", rig.Keys.Where(k => k != "each.0.d")) : others;
            return Task.CompletedTask;
        };
        await rig.RunAsync("each.0.d");

        // Assert
        Assert.True(rowBeforeStart == "none" && others == "", $"d was {rowBeforeStart} when its handler started; also queued [{others}]; rows {Rows(await rig.Store.GetStepStatusesAsync(runId))}");
    }

    /// <summary>
    /// The older version has sent d, whose message is gone by now; in the newer one a's failure rules d out, and that cannot be
    /// recorded. 2.0.3 sent d once more here, and it ran if that message arrived before the one of a came back.
    /// </summary>
    [Fact]
    public async Task SkipCannotBeRecorded_TheStepIsNotSentAgain_AndIsSkippedWhenTheMessageComesBack()
    {
        // Arrange
        var rig = new Rig { Outcome = static (key, _) => key == "a" ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["a"] = Work(), ["d"] = Work() }));
        var runId = await rig.TriggerAsync();
        await rig.DeployAsync(Flow(FlowId, "2", new StepCollection { ["a"] = Work(), ["d"] = Work("a") }));
        Assert.Equal(1, rig.Queue.RemoveAll(step => step.Key == "d"));
        rig.BeforeCall = (_, args) =>
        {
            if (args is [StepSkip])
            {
                rig.BeforeCall = null;
                throw new TimeoutException("The store is failing over.");
            }

            return Task.CompletedTask;
        };
        await rig.RunAsync("a");
        var queued = rig.Keys;

        // Act
        await rig.RunAsync("a");

        // Assert
        Assert.Equal(["a"], queued);
        Assert.Equal("a=Failed d=Skipped", Rows(await rig.Store.GetStepStatusesAsync(runId)));
        Assert.Equal("Failed", await rig.Store.GetRunStatusAsync(runId));
        Assert.DoesNotContain("d", rig.Executed);
    }

    private static string Rows(IReadOnlyDictionary<string, StepStatus> rows) => string.Join(" ", rows.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}={s.Value}"));

    private sealed class Rig
    {
        private readonly FlowRunControlOptions _options = new();
        private readonly Dictionary<string, int> _attempts = [];
        private readonly ManualClock _clock = new();
        private readonly InMemoryFlowStore _flowStore = new();
        private readonly InMemoryOutputsRepository _outputs = new();
        private readonly InMemoryFlowSignalStore _signals;
        private readonly QueueDispatcher _dispatcher;
        private readonly Dictionary<IStepInstance, (string Id, Dictionary<string, object?> Inputs)> _sent = new(ReferenceEqualityComparer.Instance);
        private FlowOrchestratorEngine _engine = null!;
        private FlowRegistry _registry = null!;
        private IFlowDefinition _flow = null!;

        public (FlowOrchestratorEngine Engine, FlowRegistry Registry, IFlowDefinition Flow) Current
        {
            get => (_engine, _registry, _flow);
            set => (_engine, _registry, _flow) = value;
        }

        public Rig(bool leases = true)
        {
            if (!leases)
            {
                _options.StepLeaseDuration = null;
            }

            Store.Clock = _clock;
            _signals = new InMemoryFlowSignalStore(_clock);
            _dispatcher = new QueueDispatcher(this);
        }

        public InMemoryFlowRunStore Store { get; } = new();
        public List<IStepInstance> Queue { get; } = [];
        public List<string> Keys => Queue.ConvertAll(s => s.Key);
        public List<string> Executed { get; } = [];

        /// <summary>The inputs each step's handler got last.</summary>
        public Dictionary<string, Dictionary<string, object?>> Inputs { get; } = [];
        public Func<string, int, StepStatus> Outcome { get; init; } = static (_, _) => StepStatus.Succeeded;
        public Func<IStepInstance, Task>? OnSend { get; set; }
        public Func<string, Task>? InHandler { get; set; }

        /// <summary>Runs before every call to the run and runtime store; throw from it to fail the call.</summary>
        public Func<string, object?[], Task>? BeforeCall { get; set; }

        /// <summary>Runs once after an operator's retry has reset a step; throw from it to lose the answer.</summary>
        public Func<Task>? AfterReset { get; set; }

        /// <summary>Whether a call to the store is left out.</summary>
        public Func<string, object?[], bool>? Swallow { get; set; }

        /// <summary>The run triggered last.</summary>
        public Guid LastRunId { get; private set; }

        /// <summary>Calls to the store, and status rows read.</summary>
        public long Cost { get; set; }

        public async Task DeployAsync(IFlowDefinition flow)
        {
            _flow = flow;
            _registry = new FlowRegistry([flow]);
            await new FlowSyncHostedService(_registry, _flowStore, Substitute.For<IRecurringTriggerSync>(), new FlowGraphPlanner(), NullLogger<FlowSyncHostedService>.Instance)
                .StartAsync(CancellationToken.None);
            _engine = new FlowOrchestratorEngine(
                _dispatcher, new FlowGraphPlanner(),
                new DefaultStepExecutor([new WorkHandler(this), new LoopHandler(), new SignalHandler(new WaitForSignalHandler(_signals, _clock))], Substitute.For<IServiceProvider>(), _outputs, Store),
                _flowStore, Spy.Wrap<IFlowRunStore>(Store, this), _outputs, Substitute.For<IExecutionContextAccessor>(), _registry, [Spy.Wrap<IFlowRunRuntimeStore>(Store, this)], [Store], _options,
                new FlowObservabilityOptions { EnableOpenTelemetry = false }, InterleavingSim.Telemetry, NullLogger<FlowOrchestratorEngine>.Instance,
                NoopFlowEventNotifier.Instance, _signals, new StepLeaseKeeper(_options));
        }

        public async Task<Guid> TriggerAsync()
        {
            var runId = LastRunId = Guid.NewGuid();
            await _engine.TriggerAsync(new TriggerContext { RunId = runId, Flow = _flow, Trigger = new Trigger("manual", "Manual", null) });
            return runId;
        }

        public async Task RetryAsync(Guid runId, string key) => await _engine.RetryStepAsync(_flow.Id, runId, key);

        /// <summary>A worker claims the step, records its start, and is never heard of again; so is its message.</summary>
        public async Task DieInHandlerAsync(Guid runId, string key, string messageId = "dead-message")
        {
            Queue.RemoveAll(s => s.Key == key);
            Assert.NotNull(await Store.TryAcquireStepLeaseAsync(runId, key, "dead", TimeSpan.FromMinutes(1)));
            await Store.RecordStepStartAsync(runId, key, "Work", null, messageId);
        }

        /// <summary>The id a queued message is delivered under, each time.</summary>
        public string IdOf(IStepInstance message)
        {
            if (!_sent.TryGetValue(message, out var sent))
            {
                _sent[message] = sent = (Guid.NewGuid().ToString("N"), new Dictionary<string, object?>(message.Inputs));
            }

            return sent.Id;
        }

        /// <summary>As <see cref="DieInHandlerAsync"/> for a loop step whose output is saved and whose iterations' entry step x is queued.</summary>
        public async Task DieAfterFanOutAsync(Guid runId, string key, int iterations, StepCollection body)
        {
            await DieInHandlerAsync(runId, key);
            var loop = new StepInstance(key, "ForEach") { RunId = runId };
            await _outputs.SaveStepOutputAsync(
                new CoreExecutionContext { RunId = runId }, _flow, loop,
                new StepResult { Key = key, Status = StepStatus.Running, Result = LoopBarrier.FanOutOutput(iterations, LoopBodyVersion.Of(body)) });
            for (var i = 0; i < iterations; i++)
            {
                Assert.True(await Store.TryRecordDispatchAsync(runId, $"{key}.{i}.x"));
                Queue.Add(new StepInstance($"{key}.{i}.x", "Work") { RunId = runId });
            }
        }

        /// <summary>The process of the in-memory runtime over a durable store starts again: its queue is gone, startup recovery runs.</summary>
        public async Task RestartInMemoryAsync()
        {
            Queue.Clear();
            await new FlowRunRecoveryHostedService(Store, [Store], _registry, new FlowGraphPlanner(), _dispatcher, _outputs, NullLogger<FlowRunRecoveryHostedService>.Instance)
                .StartAsync(CancellationToken.None);
        }

        public async Task SweepAsync()
        {
            _clock.Now += TimeSpan.FromHours(1);
            await new UnsentDispatchRecoverer(Store, _registry, _dispatcher, _outputs, NullLogger.Instance).RecoverAsync(TimeSpan.FromMinutes(1), CancellationToken.None);
            await new ExpiredStepLeaseRecoverer(Store, _registry, _dispatcher, _outputs, NullLogger.Instance).RecoverAsync(TimeSpan.FromMinutes(1), CancellationToken.None);
        }

        /// <summary>
        /// The step <paramref name="failing"/> fails (its wait times out); while its worker starts the next iteration, whose second
        /// send is rejected, the worker of <paramref name="other"/> ends its own iteration and starts the one after.
        /// </summary>
        public async Task HalfDoneStartAsync(Guid runId, string failing, string other, string missing)
        {
            if (await _signals.GetWaiterAsync(runId, other) is not null)
            {
                // The other iteration's signal has come; its nudge is what is delivered below.
                await SignalAsync(runId, other);
            }

            _clock.Now += TimeSpan.FromMinutes(2);
            var rejected = false;
            OnSend = async step =>
            {
                if (step.Key == missing && !rejected)
                {
                    rejected = true;
                    Queue.Remove(step);
                    await RunAsync(other, last: true);
                    throw new TimeoutException("The queue is throttled.");
                }
            };
            await RunAsync(failing);
            Assert.True(rejected);
            OnSend = null;
            Assert.Equal(StepStatus.Failed, (await Store.GetStepStatusesAsync(runId))[failing]);
            Assert.DoesNotContain(missing, Keys);
            Assert.Contains(failing, Keys);
        }

        public async Task SignalAsync(Guid runId, string key)
        {
            // The built-in dispatcher addresses a waiter by run and name; every iteration here waits for "go", so give the other waiters another name for the moment.
            var waiter = (await _signals.GetWaiterAsync(runId, key))!;
            await _signals.RemoveWaiterAsync(runId, key);
            await _signals.RegisterWaiterAsync(runId, key, "only-" + key, waiter.ExpiresAt);
            var result = await new FlowSignalDispatcher(_signals, Store, _registry, _dispatcher, _outputs, [Store]).DispatchAsync(runId, "only-" + key, "{}");
            Assert.Equal(SignalDeliveryStatus.Delivered, result.Status);
        }

        /// <summary>A healthy host: delivers everything, signals every waiting step, and sweeps.</summary>
        public async Task SettleAsync(Guid runId, string? except = null)
        {
            for (var round = 0; round < 12; round++)
            {
                foreach (var (key, status) in await Store.GetStepStatusesAsync(runId))
                {
                    if (key != except && status == StepStatus.Pending && await _signals.GetWaiterAsync(runId, key) is { DeliveredAt: null })
                    {
                        await SignalAsync(runId, key);
                    }
                }

                // Nudges are the newest messages: deliver those first, the timeouts last.
                for (var i = 0; i < 100 && Queue.Exists(s => s.Key != except); i++)
                {
                    var step = Queue.FindLast(s => s.Key != except)!;
                    if (await _signals.GetWaiterAsync(runId, step.Key) is null && step.Type == WaitForSignalHandler.StepTypeName)
                    {
                        await RunAsync(step.Key, last: true);
                        await SignalAsync(runId, step.Key);
                        continue;
                    }

                    await RunAsync(step.Key, last: true);
                }
            }

            if (except is not null)
            {
                return;
            }

            await SweepAsync();
            for (var i = 0; i < 100 && Queue.Count > 0; i++)
            {
                await RunAsync(Queue[0].Key);
            }
        }

        /// <summary>Delivers the oldest (or newest) message of a step. Every message has an id, which it keeps when delivered again.</summary>
        public async Task RunAsync(string key, bool last = false)
        {
            var index = last ? Queue.FindLastIndex(s => s.Key == key) : Queue.FindIndex(s => s.Key == key);
            Assert.True(index >= 0, $"{key} is not queued: {string.Join(",", Keys)}");
            var step = Queue[index];
            Queue.RemoveAt(index);
            var (id, inputs) = _sent.TryGetValue(step, out var sent) ? sent : (Guid.NewGuid().ToString("N"), new Dictionary<string, object?>(step.Inputs));
            var delivery = new StepInstance(step.Key, step.Type) { RunId = step.RunId, ScheduledTime = step.ScheduledTime, Inputs = new Dictionary<string, object?>(inputs) };
            _sent[step] = (id, inputs);
            try
            {
                await _engine.RunStepAsync(new CoreExecutionContext { RunId = step.RunId, JobId = id }, _flow, delivery);
            }
            catch (TimeoutException)
            {
                var again = new StepInstance(step.Key, step.Type) { RunId = step.RunId, ScheduledTime = step.ScheduledTime, Inputs = new Dictionary<string, object?>(inputs) };
                _sent[again] = (id, inputs);
                Queue.Insert(0, again);
            }
        }

        private sealed class WorkHandler(Rig owner) : IStepHandlerMetadata
        {
            public string Type => "Work";

            public async ValueTask<IStepResult> ExecuteAsync(IServiceProvider sp, IExecutionContext ctx, IFlowDefinition flow, IStepInstance step)
            {
                owner.Executed.Add(step.Key);
                owner.Inputs[step.Key] = new Dictionary<string, object?>(step.Inputs);
                if (owner.InHandler is { } inHandler)
                {
                    await inHandler(step.Key);
                }

                var number = owner._attempts[step.Key] = owner._attempts.GetValueOrDefault(step.Key) + 1;
                var status = owner.Outcome(step.Key, number);
                return new StepResult { Key = step.Key, Status = status, DelayNextStep = status == StepStatus.Pending ? TimeSpan.FromMinutes(5) : null };
            }
        }

        private sealed class SignalHandler(WaitForSignalHandler inner) : IStepHandlerMetadata
        {
            public string Type => WaitForSignalHandler.StepTypeName;

            public async ValueTask<IStepResult> ExecuteAsync(IServiceProvider sp, IExecutionContext ctx, IFlowDefinition flow, IStepInstance step)
                => (IStepResult)(await inner.ExecuteAsync(ctx, flow, new Typed(step)))!;

            private sealed class Typed(IStepInstance inner) : IStepInstance<WaitForSignalInput>
            {
                public Guid RunId { get => inner.RunId; set => inner.RunId = value; }
                public string? PrincipalId { get => inner.PrincipalId; set => inner.PrincipalId = value; }
                public object? TriggerData { get => inner.TriggerData; set => inner.TriggerData = value; }
                public IReadOnlyDictionary<string, string>? TriggerHeaders { get => inner.TriggerHeaders; set => inner.TriggerHeaders = value; }
                public string? JobId { get => inner.JobId; set => inner.JobId = value; }
                public DateTimeOffset ScheduledTime { get => inner.ScheduledTime; set => inner.ScheduledTime = value; }
                public string Type { get => inner.Type; set => inner.Type = value; }
                public string Key => inner.Key;
                public WaitForSignalInput Inputs { get; set; } = new() { SignalName = "go", TimeoutSeconds = 60 };
                public int Index { get => inner.Index; set => inner.Index = value; }
            }
        }

        private sealed class LoopHandler : IStepHandlerMetadata
        {
            public string Type => "ForEach";

            public async ValueTask<IStepResult> ExecuteAsync(IServiceProvider sp, IExecutionContext ctx, IFlowDefinition flow, IStepInstance step)
                => (IStepResult)(await new ForEachStepHandler().ExecuteAsync(ctx, flow, step))!;
        }

        private sealed class QueueDispatcher(Rig owner) : IStepDispatcher
        {
            public bool LosesQueuedStepsOnRestart => true;

            public async ValueTask<string?> EnqueueStepAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step, CancellationToken ct = default)
            {
                // A message, not the caller's object.
                var message = new StepInstance(step.Key, step.Type) { RunId = step.RunId, ScheduledTime = step.ScheduledTime, Inputs = new Dictionary<string, object?>(step.Inputs) };
                owner.Queue.Add(message);
                if (owner.OnSend is { } onSend)
                {
                    await onSend(message);
                }

                return "job";
            }

            public ValueTask<string?> ScheduleStepAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step, TimeSpan delay, CancellationToken ct = default)
                => EnqueueStepAsync(context, flow, step, ct);
        }

        /// <summary>A resume as FlowSignalDispatcher of this package sends it, delivered at once.</summary>
        public async Task NudgeAsync(Guid runId, string key)
        {
            var step = new StepInstance(key, "Work") { RunId = runId, Inputs = new Dictionary<string, object?> { ["__recheck"] = true } };
            Queue.Add(step);
            await RunAsync(key, last: true);
            Queue.RemoveAll(s => s.Key.EndsWith(".u", StringComparison.Ordinal));
        }

        /// <summary>Counts and intercepts the calls to a store.</summary>
        private class Spy : DispatchProxy
        {
            private object _target = null!;
            private Rig _owner = null!;

            public static T Wrap<T>(T target, Rig owner)
                where T : class
            {
                var proxy = Create<T, Spy>();
                (((Spy)(object)proxy)._target, ((Spy)(object)proxy)._owner) = (target, owner);
                return proxy;
            }

            /// <inheritdoc/>
            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                _owner.Cost++;
                _owner.BeforeCall?.Invoke(targetMethod!.Name, args!).GetAwaiter().GetResult();
                if (_owner.Swallow?.Invoke(targetMethod!.Name, args!) == true)
                {
                    return Task.CompletedTask;
                }

                object? result;
                try
                {
                    result = targetMethod!.Invoke(_target, args);
                }
                catch (TargetInvocationException ex)
                {
                    throw ex.InnerException!;
                }

                if (args is [StepRetry] && _owner.AfterReset is { } afterReset)
                {
                    _owner.AfterReset = null;
                    afterReset().GetAwaiter().GetResult();
                }

                if (result is Task<IReadOnlyDictionary<string, StepStatus>> { IsCompletedSuccessfully: true } statuses)
                {
                    _owner.Cost += args!.Length > 1 ? ((IReadOnlyCollection<string>)args[1]!).Count : statuses.Result.Count;
                }

                return result;
            }
        }
    }
}
