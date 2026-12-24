using System.Text.Json;
using System.Text.Json.Nodes;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Execution.Internal;
using NSubstitute;

namespace FlowOrchestrator.Core.Tests.Execution.Internal;

/// <summary>
/// A handler owns the <c>__loopItem</c> it receives: changing it changes neither the manifest, which every later run reads, nor the
/// item of another step of the same iteration.
/// </summary>
public sealed class LoopItemIsolationTests
{
    [Fact]
    public async Task FanOut_HandlerChangesItsItem_TheNextRunGetsTheOriginal()
    {
        // Arrange
        var flow = LoopOver(new List<object?> { Order(1) }, "a");
        var first = ItemOf((await FanOutAsync(flow)).Single());

        // Act
        first["id"] = 99L;
        ((List<object?>)first["lines"]!).Clear();
        var second = ItemOf((await FanOutAsync(flow)).Single());

        // Assert
        Assert.Equal(1L, second["id"]);
        Assert.Equal(["x", "y"], (List<object?>)second["lines"]!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FanOut_TwoEntryStepsInOneIteration_DoNotShareTheItem(bool literal)
    {
        // Arrange
        object source = literal ? new List<object?> { Order(1) } : JsonSerializer.SerializeToElement(new[] { Order(1) });
        var children = await FanOutAsync(LoopOver(source, "a", "b"));

        // Act
        ItemOf(children[0])["id"] = 99L;

        // Assert
        Assert.Equal(1L, ItemOf(children[1])["id"]);
    }

    [Fact]
    public void LaterStepOfAnIteration_ChangesItsItem_TheManifestIsUntouched()
    {
        // Arrange
        var source = new List<object?> { Order(1) };
        Assert.True(ForEachSourceResolver.TryGetItemAt(source, 0, out var item));

        // Act
        ((Dictionary<string, object?>)item!)["id"] = 99L;
        ((List<object?>)((Dictionary<string, object?>)item)["lines"]!).Add("z");

        // Assert
        Assert.True(ForEachSourceResolver.TryGetItemAt(source, 0, out var again));
        Assert.Equal(1L, ((Dictionary<string, object?>)again!)["id"]);
        Assert.Equal(["x", "y"], (List<object?>)((Dictionary<string, object?>)again)["lines"]!);
    }

    [Fact]
    public void Copy_KeepsTypesComparerAndValues()
    {
        // Arrange
        var poco = new Version(1, 2);
        var original = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["numbers"] = new[] { 1, 2 },
            ["mixed"] = new object?[] { "a", null, new List<object?> { 1.5m } },
            ["node"] = new JsonObject { ["k"] = 1 },
            ["poco"] = poco,
            ["text"] = "t"
        };

        // Act
        var copy = (Dictionary<string, object?>)ForEachSourceResolver.CopyContainers(original)!;

        // Assert
        Assert.NotSame(original, copy);
        Assert.Equal("t", copy["TEXT"]);
        Assert.Equal([1, 2], Assert.IsType<int[]>(copy["numbers"]));
        Assert.NotSame(original["numbers"], copy["numbers"]);
        var mixed = Assert.IsType<object?[]>(copy["mixed"]);
        Assert.Equal(1.5m, Assert.IsType<List<object?>>(mixed[2])[0]);
        Assert.NotSame(((object?[])original["mixed"]!)[2], mixed[2]);
        Assert.NotSame(original["node"], copy["node"]);
        Assert.Equal(1, (int)Assert.IsType<JsonObject>(copy["node"])["k"]!);
        Assert.Same(poco, copy["poco"]);
    }

    private static Dictionary<string, object?> Order(long id)
        => new() { ["id"] = id, ["lines"] = new List<object?> { "x", "y" } };

    private static Dictionary<string, object?> ItemOf(StepDispatchRequest child)
        => Assert.IsType<Dictionary<string, object?>>(child.Inputs["__loopItem"]);

    private static async Task<IReadOnlyList<StepDispatchRequest>> FanOutAsync(IFlowDefinition flow)
    {
        var step = new StepInstance("each", "ForEach") { RunId = Guid.NewGuid() };
        var result = await new ForEachStepHandler().ExecuteAsync(new Core.Execution.ExecutionContext { RunId = step.RunId }, flow, step);
        return Assert.IsType<StepResult>(result).DispatchHint!.Spawn;
    }

    private static IFlowDefinition LoopOver(object source, params string[] entrySteps)
    {
        var body = new StepCollection();
        foreach (var key in entrySteps)
        {
            body[key] = new StepMetadata { Type = "Work" };
        }

        var flow = Substitute.For<IFlowDefinition>();
        flow.Manifest.Returns(new FlowManifest { Steps = new StepCollection { ["each"] = new LoopStepMetadata { Type = "ForEach", ForEach = source, Steps = body } } });
        return flow;
    }
}
