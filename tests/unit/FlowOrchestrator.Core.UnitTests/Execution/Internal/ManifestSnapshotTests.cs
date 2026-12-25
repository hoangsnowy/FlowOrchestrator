using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution.Internal;

namespace FlowOrchestrator.Core.Tests.Execution.Internal;

/// <summary>
/// The stored form of a manifest: the same bytes in every process and on every framework, nothing lost, and a clear refusal of what
/// cannot be stored.
/// </summary>
public sealed class ManifestSnapshotTests
{
    [Fact]
    public void Golden_TextAndHashNeverChange()
    {
        // Arrange
        const string expected = """
            {"format":"fo-manifest/1","steps":[
            {"key":"first","type":"Work","inputs":{"Zebra":"caf\u00E9 \u003Cb\u003E \u0026 \u0027\u0022\u002B\u007F\n\uD83D\uDE80","a":[1,2.5,null,true,"@triggerBody()?.id"],"b":{"x":19.9,"y":12345678901234567890}}},
            {"key":"each","type":"ForEach","runAfter":[{"key":"first","statuses":["Succeeded","Skipped"],"when":"@steps(\u0027first\u0027).output.n \u003E 1"}],"forEach":[{"id":1},{"id":2}],"concurrencyLimit":4,"steps":[
            {"key":"zz","type":"Work"},
            {"key":"aa","type":"Work","runAfter":[{"key":"zz"}]}]}]}
            """;

        // Act
        var snapshot = Snapshot(Sample());

        // Assert
        Assert.Equal(expected.ReplaceLineEndings(string.Empty), snapshot.Json);
        Assert.Equal("0cac87d19ddfe862906499b085c7f2750c7d9e809f98f83a10f863a9372c1231", snapshot.Hash);
    }

    [Fact]
    public void ReadBack_HasEveryStepWithEveryProperty()
    {
        // Arrange
        var steps = Sample();

        // Act
        var read = ManifestSnapshot.Read(Snapshot(steps).Json);

        // Assert
        Assert.Equal(["first", "each"], read.Keys);
        var loop = Assert.IsType<LoopStepMetadata>(read["each"]);
        Assert.Equal(("ForEach", 4), (loop.Type, loop.ConcurrencyLimit));
        Assert.Equal(["zz", "aa"], loop.Steps.Keys);
        Assert.Equal([StepStatus.Succeeded, StepStatus.Skipped], loop.RunAfter["first"].Statuses!);
        Assert.Equal("@steps('first').output.n > 1", loop.RunAfter["first"].When);
        Assert.Null(loop.Steps["aa"].RunAfter["zz"].Statuses);
        Assert.Equal(2L, Assert.IsType<Dictionary<string, object?>>(Assert.IsType<List<object?>>(loop.ForEach)[1])["id"]);
        Assert.Equal("café <b> & '\"+\u007F\n🚀", read["first"].Inputs["Zebra"]);
        Assert.IsType<StepMetadata>(read["first"]);
    }

    [Fact]
    public void ReadBack_MeansTheSameToTheEngine()
    {
        // Arrange
        var steps = Sample();
        var read = Snapshot(steps).Steps;

        // Act
        var before = LoopBodyVersion.Of(((LoopStepMetadata)steps["each"]).Steps);
        var after = LoopBodyVersion.Of(((LoopStepMetadata)read["each"]).Steps);

        // Assert — otherwise a loop would look changed when its run is unpinned without any change.
        Assert.Equal(before, after);
    }

    [Theory]
    [MemberData(nameof(Numbers))]
    public void Number_HasOneForm(object value, string expected, object handed)
    {
        // Arrange
        var steps = With(value);

        // Act
        var snapshot = Snapshot(steps);

        // Assert
        Assert.Contains($"\"v\":{expected}}}", snapshot.Json, StringComparison.Ordinal);
        Assert.Equal(handed, snapshot.Steps["s"].Inputs["v"]);
        Assert.Equal(handed.GetType(), snapshot.Steps["s"].Inputs["v"]!.GetType());
    }

    public static TheoryData<object, string, object> Numbers => new()
    {
        { 5, "5", 5L },
        { (byte)5, "5", 5L },
        { long.MinValue, "-9223372036854775808", long.MinValue },
        { ulong.MaxValue, "18446744073709551615", 18446744073709551615m },
        { 1.0, "1", 1L },
        { -0.0, "0", 0L },
        { 0.1f, "0.1", 0.1 },
        { 0.1 + 0.2, "0.30000000000000004", 0.1 + 0.2 },
        { 1e300, "1E+300", 1e300 },
        { 19.90m, "19.9", 19.9 },
        { 3.00m, "3", 3L },
        { 12345678901234567890.12m, "12345678901234567890.12", 12345678901234567890.12m },
        { 12345678901234567.0m, "12345678901234567", 12345678901234567L },
        { Json("1.0"), "1", 1L },
        { Json("1e3"), "1000", 1000L },
        { Json("-0.0"), "0", 0L },
        { Json("0.12345678901234567890"), "0.12345678901234567890", 0.12345678901234567890m },
    };

    [Fact]
    public void InputsWithTheSameContent_GiveTheSameHash()
    {
        // Arrange
        object[] same =
        [
            new Dictionary<string, object?> { ["b"] = 1, ["a"] = new[] { 1, 2 } },
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["a"] = new List<object?> { 1L, 2.0 }, ["b"] = 1m },
            Json("""{ "a": [1, 2], "b": 1 }"""),
            JsonNode.Parse("""{ "b": 1, "a": [1, 2] }""")!,
        ];

        // Act
        var hashes = same.Select(value => Snapshot(With(value)).Hash).Distinct();

        // Assert
        Assert.Single(hashes);
    }

    [Fact]
    public void WhatChangesTheRun_ChangesTheHash()
    {
        // Arrange
        Action<StepCollection>[] changes =
        [
            s => s["first"].Type = "Other",
            s => s["first"].Inputs["b"] = 1,
            s => s["new"] = new StepMetadata { Type = "Work" },
            s => s["each"].RunAfter["first"].When = "true",
            s => s["each"].RunAfter["first"].Statuses = [StepStatus.Failed],
            s => ((LoopStepMetadata)s["each"]).ConcurrencyLimit = 5,
            s => ((LoopStepMetadata)s["each"]).ForEach = "@triggerBody()",
            s => ((LoopStepMetadata)s["each"]).Steps["zz"].Type = "Other",
        ];
        var original = Snapshot(Sample()).Hash;

        // Act
        var hashes = changes.Select(change =>
        {
            var steps = Sample();
            change(steps);
            return Snapshot(steps).Hash;
        }).ToList();

        // Assert
        Assert.DoesNotContain(original, hashes);
        Assert.Equal(hashes.Count, hashes.Distinct().Count());
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public void ValueThatWouldChange_IsRefused_WithItsPlace(object value, string expected)
    {
        // Arrange
        var steps = new StepCollection
        {
            ["loop"] = new LoopStepMetadata
            {
                Type = "ForEach",
                Steps = { ["s"] = new StepMetadata { Type = "Work", Inputs = { ["order"] = new Dictionary<string, object?> { ["lines"] = new object?[] { "ok", value } } } } }
            }
        };

        // Act
        var snapshot = ManifestSnapshot.TryCreate(steps, out var errors);

        // Assert
        Assert.Null(snapshot);
        var error = Assert.Single(errors);
        Assert.Contains("'loop.s'", error, StringComparison.Ordinal);
        Assert.Contains("inputs.order.lines[1]", error, StringComparison.Ordinal);
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    public static TheoryData<object, string> Refused => new()
    {
        { Guid.Empty, "System.Guid" },
        { DateTimeOffset.UnixEpoch, "System.DateTimeOffset" },
        { TimeSpan.Zero, "System.TimeSpan" },
        { StepStatus.Failed, "StepStatus" },
        { new { id = 1 }, "AnonymousType" },
        { new Uri("https://example.test"), "System.Uri" },
        { new HashSet<string> { "a" }, "HashSet" },
        { new byte[] { 1 }, "System.Byte[]" },
        { 'c', "System.Char" },
        { double.NaN, "NaN" },
        { float.PositiveInfinity, "no number" },
        { "half \uD83D", "surrogate" },
        { new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["a"] = 1 }, "default comparer" },
        { new Dictionary<int, object?> { [1] = 1 }, "Dictionary" },
        { new SortedDictionary<string, object?> { ["a"] = 1 }, "SortedDictionary" },
    };

    [Fact]
    public void ValueThatContainsItself_IsRefused()
    {
        // Arrange
        var list = new List<object?>();
        list.Add(list);

        // Act
        var snapshot = ManifestSnapshot.TryCreate(With(list), out var errors);

        // Assert
        Assert.Null(snapshot);
        Assert.Contains("contains itself", Assert.Single(errors), StringComparison.Ordinal);
    }

    [Fact]
    public void StepOfAnotherClassOrType_IsRefused()
    {
        // Arrange
        var steps = new StepCollection
        {
            ["own"] = new OwnStep { Type = "Work" },
            ["loop"] = new LoopStepMetadata { Type = "Parallel" }
        };

        // Act
        var snapshot = ManifestSnapshot.TryCreate(steps, out var errors);

        // Assert
        Assert.Null(snapshot);
        Assert.Equal(2, errors.Count);
        Assert.Contains(nameof(OwnStep), errors[0], StringComparison.Ordinal);
        Assert.Contains("Parallel", errors[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"format":"fo-manifest/2","steps":[]}""")]
    [InlineData("""{"format":"fo-manifest/1"}""")]
    [InlineData("""{"format":"fo-manifest/1","steps":[{"key":"a"}]}""")]
    [InlineData("""{"format":"fo-manifest/1","steps":[{"key":"a","type":"T","inputs":[]}]}""")]
    public void TextThatIsNoSnapshot_Throws(string json)
    {
        // Arrange
        // Act
        var error = Record.Exception(() => ManifestSnapshot.Read(json));

        // Assert
        Assert.IsAssignableFrom<JsonException>(error);
    }

    [Theory]
    [InlineData(typeof(FlowManifest), "Steps,Triggers")]
    [InlineData(typeof(StepMetadata), "Inputs,RunAfter,Type")]
    [InlineData(typeof(LoopStepMetadata), "ConcurrencyLimit,ForEach,Inputs,RunAfter,Steps,Type")]
    [InlineData(typeof(RunAfterCondition), "Statuses,When")]
    public void ManifestTypes_HaveNoPropertyTheSnapshotDoesNotKnow(Type type, string known)
    {
        // Arrange
        // Act
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite && p.GetIndexParameters().Length == 0)
            .Select(p => p.Name).Order(StringComparer.Ordinal);

        // Assert — a new property: write and read it in ManifestSnapshot, leaving its default out, then add it here.
        Assert.Equal(known, string.Join(',', properties));
    }

    private static StepCollection Sample() => new()
    {
        ["first"] = new StepMetadata
        {
            Type = "Work",
            Inputs =
            {
                ["b"] = new Dictionary<string, object?> { ["y"] = 12345678901234567890m, ["x"] = 19.90m },
                ["a"] = new object?[] { 1, 2.5, null, true, "@triggerBody()?.id" },
                ["Zebra"] = "café <b> & '\"+\u007F\n🚀",
            }
        },
        ["each"] = new LoopStepMetadata
        {
            Type = "ForEach",
            RunAfter = { ["first"] = new RunAfterCondition { Statuses = [StepStatus.Succeeded, StepStatus.Skipped], When = "@steps('first').output.n > 1" } },
            ForEach = new List<object?> { new Dictionary<string, object?> { ["id"] = 1 }, new Dictionary<string, object?> { ["id"] = 2 } },
            ConcurrencyLimit = 4,
            Steps = new StepCollection
            {
                ["zz"] = new StepMetadata { Type = "Work" },
                ["aa"] = new StepMetadata { Type = "Work", RunAfter = { ["zz"] = new RunAfterCondition() } }
            }
        }
    };

    private static StepCollection With(object? value) => new() { ["s"] = new StepMetadata { Type = "Work", Inputs = { ["v"] = value } } };

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static ManifestSnapshot Snapshot(StepCollection steps)
    {
        var snapshot = ManifestSnapshot.TryCreate(steps, out var errors);
        Assert.Empty(errors);
        return snapshot!;
    }

    private sealed class OwnStep : StepMetadata;
}
