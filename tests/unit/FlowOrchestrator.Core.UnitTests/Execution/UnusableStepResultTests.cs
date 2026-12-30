using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>Results of a handler, and texts of a payload, that left the run open for good: the step kept its claim, or nobody went on after it.</summary>
public sealed class UnusableStepResultTests
{
    private sealed class Flow(StepCollection steps) : IFlowDefinition
    {
        public Guid Id { get; } = Guid.NewGuid();

        public string Version => "1";

        public FlowManifest Manifest { get; set; } = new()
        {
            Triggers = new FlowTriggerCollection { ["manual"] = new TriggerMetadata { Type = TriggerType.Manual } },
            Steps = steps
        };
    }

    private static StepResult Succeeded(string key, object? output = null) => new() { Key = key, Status = StepStatus.Succeeded, Result = output };

    private static StepResult Running(string key) => new() { Key = key, Status = StepStatus.Running, Result = new { ticket = 7 } };

    [Fact]
    public async Task Running_FromAHandlerThatIsNoLoop_FailsTheStep()
    {
        // Arrange - only a ForEach may say this: its iterations end it. Nothing would ever end this step.
        var harness = new LoopBarrierEngineHarness(
            new Flow(new StepCollection
            {
                ["a"] = new StepMetadata { Type = "Work" },
                ["after"] = new StepMetadata { Type = "Work", RunAfter = new RunAfterCollection { ["a"] = [StepStatus.Failed] } }
            }),
            key => key == "a" ? Running(key) : Succeeded(key));

        // Act
        var runId = await harness.TriggerAsync();
        await harness.DrainAsync();

        // Assert
        var step = await harness.StepRecordAsync(runId, "a");
        Assert.Equal("Failed", step!.Status);
        Assert.Contains("StepStatus.Running", step.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("7", step.OutputJson, StringComparison.Ordinal);
        Assert.Equal(["a", "after"], harness.Enqueued);
        Assert.NotEqual("Running", await harness.RunStatusAsync(runId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Running_InALoop_IsKeptForTheLoopAndFailsAStepOfItsBody(bool isBodyRunning)
    {
        // Arrange
        var spawn = new[] { new StepDispatchRequest("loop.0.work", "Work", new Dictionary<string, object?>()) };
        var harness = new LoopBarrierEngineHarness(
            new Flow(new StepCollection
            {
                ["loop"] = new LoopStepMetadata { Type = "ForEach", ForEach = new[] { 1 }, Steps = new StepCollection { ["work"] = new StepMetadata { Type = "Work" } } },
                ["done"] = new StepMetadata { Type = "Work", RunAfter = new RunAfterCollection { ["loop"] = [StepStatus.Succeeded] } }
            }),
            key => key switch
            {
                "loop" => new StepResult { Key = key, Status = StepStatus.Running, Result = new { iterations = 1 }, DispatchHint = new StepDispatchHint(spawn) },
                "loop.0.work" when isBodyRunning => Running(key),
                _ => Succeeded(key)
            });

        // Act
        var runId = await harness.TriggerAsync();
        await harness.RunKeyAsync("loop");
        var parked = await harness.StepStatusAsync(runId, "loop");
        await harness.DrainAsync();

        // Assert
        Assert.Equal("Running", parked);
        Assert.Equal(isBodyRunning ? "Failed" : "Succeeded", await harness.StepStatusAsync(runId, "loop.0.work"));
        Assert.Equal("Succeeded", await harness.StepStatusAsync(runId, "loop"));
        Assert.Equal("Succeeded", await harness.StepStatusAsync(runId, "done"));
        Assert.NotEqual("Running", await harness.RunStatusAsync(runId));
    }

    [Fact]
    public async Task LoopWithItsOwnHandler_WhoseOutputHasHalfAnEmojiInAName_StillEnds()
    {
        // Arrange
        var output = JsonDocument.Parse("""{"\ud83d":1,"iterations":1}""").RootElement.Clone();
        var spawn = new[] { new StepDispatchRequest("loop.0.work", "Work", new Dictionary<string, object?>()) };
        var harness = new LoopBarrierEngineHarness(
            new Flow(new StepCollection
            {
                ["loop"] = new LoopStepMetadata { Type = "OwnLoop", ForEach = new[] { 1 }, Steps = new StepCollection { ["work"] = new StepMetadata { Type = "Work" } } }
            }),
            key => key == "loop"
                ? new StepResult { Key = key, Status = StepStatus.Running, Result = output, DispatchHint = new StepDispatchHint(spawn) }
                : Succeeded(key));

        // Act
        var runId = await harness.TriggerAsync();
        await harness.DrainAsync();

        // Assert
        Assert.Equal("Succeeded", await harness.StepStatusAsync(runId, "loop"));
        Assert.Equal("Succeeded", await harness.RunStatusAsync(runId));
    }

    [Theory]
    [InlineData("@triggerBody()?.status == 'open'")]
    [InlineData("@steps('a').output.status == 'open'")]
    public async Task WhenClauseThatReadsHalfAnEmoji_DoesNotLeaveTheRunOpen(string when)
    {
        // Arrange - the payload of a trigger from .NET, and the JSON of somebody else that a handler hands on. The clause threw after the step had been recorded, and nobody went on with the run.
        var odd = JsonDocument.Parse("""{"status":"\ud83d","\ud83d\ud83d\ud83d":1}""").RootElement.Clone();
        var harness = new LoopBarrierEngineHarness(
            new Flow(new StepCollection
            {
                ["a"] = new StepMetadata { Type = "Work" },
                ["b"] = new StepMetadata { Type = "Work", RunAfter = new RunAfterCollection { ["a"] = new RunAfterCondition { Statuses = [StepStatus.Succeeded], When = when } } }
            }),
            key => Succeeded(key, odd));

        // Act
        var runId = await harness.TriggerAsync(odd);
        await harness.DrainAsync();

        // Assert
        Assert.Equal("Skipped", await harness.StepStatusAsync(runId, "b"));
        Assert.NotEqual("Running", await harness.RunStatusAsync(runId));
    }
}
