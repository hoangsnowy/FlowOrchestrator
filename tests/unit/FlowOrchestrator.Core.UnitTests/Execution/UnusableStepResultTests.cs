using System.Reflection;
using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using FlowOrchestrator.Testing.Shared;
using NSubstitute;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// Results of a handler that the engine or the storage can do nothing with. Each of them left the run open for good: the step kept its claim, or it ran again and again,
/// because the storage refused the same result every time.
/// </summary>
public sealed class UnusableStepResultTests
{
    private static IFlowDefinition Chain() => FrontierFlows.Flow(new StepCollection
    {
        ["a"] = new StepMetadata { Type = "Work" },
        ["after"] = new StepMetadata { Type = "Work", RunAfter = new RunAfterCollection { ["a"] = [StepStatus.Failed] } }
    });

    private static (StoreEngineRig Rig, InMemoryFlowRunStore Store, List<string> Ran) Start(
        IFlowDefinition flow, Func<IStepInstance, IStepResult> execute, Func<MethodInfo, object?[], Exception?>? refuse = null, bool hasLeases = true, IOutputsRepository? outputs = null)
    {
        var store = new InMemoryFlowRunStore();
        var ran = new List<string>();
        var rig = new StoreEngineRig(
            flow,
            Refusing.Wrap<IFlowRunStore>(store, refuse),
            Refusing.Wrap<IFlowRunRuntimeStore>(store, refuse),
            store,
            outputs ?? new InMemoryOutputsRepository(),
            step =>
            {
                lock (ran)
                {
                    ran.Add(step.Key);
                }

                return ValueTask.FromResult(execute(step));
            },
            hasLeases,
            static _ => Task.CompletedTask);
        return (rig, store, ran);
    }

    private static async Task<FlowStepRecord> StepAsync(InMemoryFlowRunStore store, Guid runId, string key)
        => (await store.GetRunDetailAsync(runId))!.Steps!.Single(s => s.StepKey == key);

    [Fact]
    public async Task Running_FromAHandlerThatIsNoLoop_FailsTheStep()
    {
        // Arrange - only a ForEach may say this: its iterations end it. Nothing would ever end this step.
        var (rig, store, ran) = Start(Chain(), step => step.Key == "a"
            ? new StepResult { Key = step.Key, Status = StepStatus.Running, Result = new { ticket = 7 } }
            : FrontierFlows.Succeeded(step.Key));

        // Act
        var runId = await rig.TriggerAsync();
        await rig.DrainAsync();

        // Assert
        var step = await StepAsync(store, runId, "a");
        Assert.Equal("Failed", step.Status);
        Assert.Contains("StepStatus.Running", step.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("Pending", step.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("7", step.OutputJson, StringComparison.Ordinal);
        Assert.Equal(["a", "after"], ran);
        Assert.NotEqual("Running", await rig.RunStatusAsync(runId));
    }

    [Fact]
    public async Task Running_FromAStepInsideALoop_FailsThatStepAndTheLoopEnds()
    {
        // Arrange - a loop ends as Succeeded when an iteration has failed. It must not wait for this one for ever.
        var flow = FrontierFlows.Loop(items: 2, limit: 2);
        var (rig, store, _) = Start(flow, step => step.Key switch
        {
            "loop" => FrontierFlows.ParkedLoop(flow, "loop", 2, 2, "c0"),
            "loop.0.c0" => new StepResult { Key = step.Key, Status = StepStatus.Running },
            _ => FrontierFlows.Succeeded(step.Key)
        });

        // Act
        var runId = await rig.TriggerAsync();
        await rig.DrainAsync();

        // Assert
        Assert.Equal("Failed", (await StepAsync(store, runId, "loop.0.c0")).Status);
        Assert.Equal("Succeeded", (await StepAsync(store, runId, "loop.1.c1")).Status);
        Assert.Equal("Succeeded", (await StepAsync(store, runId, "loop")).Status);
        Assert.Equal("Succeeded", (await StepAsync(store, runId, "done")).Status);
        Assert.NotEqual("Running", await rig.RunStatusAsync(runId));
    }

    [Fact]
    public async Task Running_FromALoop_StillWaitsForItsIterations()
    {
        // Arrange
        var flow = FrontierFlows.Loop(items: 2, limit: 1);
        var (rig, store, _) = Start(flow, step => step.Key == "loop" ? FrontierFlows.ParkedLoop(flow, "loop", 2, 1, "c0") : FrontierFlows.Succeeded(step.Key));

        // Act
        var runId = await rig.TriggerAsync();
        await rig.DrainAsync();

        // Assert
        Assert.Equal("Succeeded", (await StepAsync(store, runId, "done")).Status);
        Assert.Equal("Succeeded", await rig.RunStatusAsync(runId));
    }

    [Theory]
    [InlineData("@triggerBody()?.status == 'open'")]
    [InlineData("@steps('a').output.status == 'open'")]
    public async Task WhenClauseThatReadsHalfAnEmoji_DoesNotLeaveTheRunOpen(string when)
    {
        // Arrange - the payload of a trigger from .NET, and the JSON of somebody else that a handler hands on. The clause threw after the step had been recorded, each time it was looked at.
        var odd = JsonDocument.Parse("""{"status":"\ud83d","\ud83d\ud83d\ud83d":1}""").RootElement.Clone();
        var flow = FrontierFlows.Flow(new StepCollection
        {
            ["a"] = new StepMetadata { Type = "Work" },
            ["b"] = new StepMetadata { Type = "Work", RunAfter = new RunAfterCollection { ["a"] = new RunAfterCondition { Statuses = [StepStatus.Succeeded], When = when } } }
        });
        var (rig, store, ran) = Start(flow, step => new StepResult { Key = step.Key, Status = StepStatus.Succeeded, Result = odd });

        // Act
        var runId = await rig.TriggerAsync(odd);
        await rig.DrainAsync();

        // Assert
        Assert.Equal("Skipped", (await StepAsync(store, runId, "b")).Status);
        Assert.Equal(["a"], ran);
        Assert.NotEqual("Running", await rig.RunStatusAsync(runId));
    }

    [Theory]
    [InlineData(StepStatus.Succeeded, true)]
    [InlineData(StepStatus.Succeeded, false)]
    [InlineData(StepStatus.Failed, true)]
    [InlineData(StepStatus.Failed, false)]
    public async Task ResultThatTheStorageRefuses_FailsTheStep(StepStatus status, bool hasLeases)
    {
        // Arrange - a document store with a limit for one record, say. The same write would be refused every time.
        var (rig, store, ran) = Start(
            Chain(),
            step => step.Key == "a" ? new StepResult { Key = step.Key, Status = status, Result = new { v = "too large" }, FailedReason = status == StepStatus.Failed ? "too large" : null } : FrontierFlows.Succeeded(step.Key),
            (method, args) => method.Name is nameof(IFlowRunRuntimeStore.TryRecordLeasedStepCompleteAsync) or nameof(IFlowRunStore.RecordStepCompleteAsync)
                && args.OfType<string>().Any(text => text.Contains("too large", StringComparison.Ordinal)) ? new InvalidOperationException("The record exceeds the limit of 16 MB.") : null,
            hasLeases);

        // Act
        var runId = await rig.TriggerAsync();
        await rig.DrainAsync();

        // Assert
        var step = await StepAsync(store, runId, "a");
        Assert.Equal("Failed", step.Status);
        Assert.Contains("The record exceeds the limit of 16 MB.", step.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains(status.ToString(), step.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(["a", "after"], ran);
        Assert.NotEqual("Running", await rig.RunStatusAsync(runId));
    }

    [Fact]
    public async Task RefusalThatQuotesTheText_FailsTheStepWithoutTheQuote()
    {
        // Arrange - the message of the refusal contains what the storage does not take.
        var (rig, store, ran) = Start(
            Chain(),
            step => step.Key == "a" ? new StepResult { Key = step.Key, Status = StepStatus.Failed, FailedReason = "odd text" } : FrontierFlows.Succeeded(step.Key),
            (method, args) => method.Name == nameof(IFlowRunRuntimeStore.TryRecordLeasedStepCompleteAsync)
                && args.OfType<string>().Any(text => text.Contains("odd", StringComparison.Ordinal)) ? new InvalidOperationException("Cannot store 'odd text'.") : null);

        // Act
        var runId = await rig.TriggerAsync();
        await rig.DrainAsync();

        // Assert
        var step = await StepAsync(store, runId, "a");
        Assert.Equal("Failed", step.Status);
        Assert.Contains("see the log", step.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(["a", "after"], ran);
    }

    [Fact]
    public async Task StorageThatIsBackAfterTheLastPause_StillGetsTheResult()
    {
        // Arrange - a store of the host that reports an outage with an exception of its own, for the first write and the three after a pause.
        var writes = 0;
        var (rig, store, ran) = Start(
            Chain(),
            step => FrontierFlows.Succeeded(step.Key),
            (method, _) => method.Name == nameof(IFlowRunRuntimeStore.TryRecordLeasedStepCompleteAsync) && ++writes <= 4 ? new InvalidOperationException("No primary.") : null);

        // Act
        var runId = await rig.TriggerAsync();
        await rig.DrainAsync();

        // Assert
        Assert.Equal("Succeeded", (await StepAsync(store, runId, "a")).Status);
        Assert.Equal(["a"], ran);
        Assert.NotEqual("Running", await rig.RunStatusAsync(runId));
    }

    [Fact]
    public async Task ResultThatWasWrittenAtTheLastTryAlthoughItsAnswerWasLost_IsKept()
    {
        // Arrange - the first write and the three after a pause fail, and the fifth fails after it has gone through.
        var writes = 0;
        InMemoryFlowRunStore? inner = null;
        var (rig, store, ran) = Start(
            Chain(),
            step => FrontierFlows.Succeeded(step.Key),
            (method, args) =>
            {
                if (method.Name != nameof(IFlowRunRuntimeStore.TryRecordLeasedStepCompleteAsync) || ++writes > 5)
                {
                    return null;
                }

                if (writes == 5)
                {
                    Assert.True(((Task<bool>)method.Invoke(inner, args)!).Result);
                }

                return new InvalidOperationException("No primary.");
            });
        inner = store;

        // Act
        var runId = await rig.TriggerAsync();
        await rig.DrainAsync();

        // Assert
        Assert.Equal("Succeeded", (await StepAsync(store, runId, "a")).Status);
        Assert.Equal((5, 1), (writes, ran.Count));
        Assert.NotEqual("Running", await rig.RunStatusAsync(runId));
    }

    [Fact]
    public async Task ResultThatCannotBeWrittenAsJson_FailsTheStep()
    {
        // Arrange - an object that contains itself, and outputs that keep it as it is, so that the row of the step is the first to notice.
        var loop = new Dictionary<string, object?>();
        loop["self"] = loop;
        var (rig, store, ran) = Start(Chain(), step => step.Key == "a" ? new StepResult { Key = step.Key, Status = StepStatus.Succeeded, Result = loop } : FrontierFlows.Succeeded(step.Key), outputs: Substitute.For<IOutputsRepository>());

        // Act
        var runId = await rig.TriggerAsync();
        await rig.DrainAsync();

        // Assert
        Assert.Equal("Failed", (await StepAsync(store, runId, "a")).Status);
        Assert.Equal(["a", "after"], ran);
        Assert.NotEqual("Running", await rig.RunStatusAsync(runId));
    }

    [Fact]
    public async Task ResultThatIsNotRecordedBecauseTheStorageIsAway_DoesNotFailTheStep()
    {
        // Arrange - an outage passes: the step runs again once its lease has expired.
        var (rig, store, ran) = Start(
            Chain(),
            step => FrontierFlows.Succeeded(step.Key),
            (method, _) => method.Name == nameof(IFlowRunRuntimeStore.TryRecordLeasedStepCompleteAsync) ? new Away() : null);

        // Act
        var runId = await rig.TriggerAsync();
        await rig.DrainAsync();

        // Assert
        Assert.Equal("Running", (await StepAsync(store, runId, "a")).Status);
        Assert.Equal(["a"], ran);
    }

    private sealed class Away() : System.Data.Common.DbException("The database is away.")
    {
        public override bool IsTransient => true;
    }

    /// <summary>Forwards to the store, unless the test refuses the call.</summary>
    private class Refusing : DispatchProxy
    {
        private object _target = null!;
        private Func<MethodInfo, object?[], Exception?>? _refuse;

        internal static T Wrap<T>(T target, Func<MethodInfo, object?[], Exception?>? refuse)
            where T : class
        {
            var proxy = Create<T, Refusing>();
            (((Refusing)(object)proxy)._target, ((Refusing)(object)proxy)._refuse) = (target, refuse);
            return proxy;
        }

        /// <inheritdoc/>
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => _refuse?.Invoke(targetMethod!, args ?? []) is { } refusal ? throw refusal : targetMethod!.Invoke(_target, args);
    }
}
