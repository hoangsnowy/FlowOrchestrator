using System.Text.Json;
using BenchmarkDotNet.Attributes;
using FlowOrchestrator.Core.Execution.Internal;

namespace FlowOrchestrator.Benchmarks;

/// <summary>
/// Cost of turning a JSON <c>ForEach</c> source into loop items, before and after the exact-number fix. It runs once
/// per loop at fan-out and once per item for later loop children.
/// </summary>
[MemoryDiagnoser]
[Config(typeof(InProcessHostRuntimeConfig))]
public class JsonValueMaterializerBenchmarks
{
    private JsonElement _source;

    /// <summary>Shape of the 100 items: whole numbers, fractional numbers, or small order objects.</summary>
    [Params("integers", "fractions", "orders")]
    public string Shape { get; set; } = "integers";

    /// <summary>Builds the source array.</summary>
    [GlobalSetup]
    public void Setup()
    {
        var items = Enumerable.Range(1, 100).Select(i => Shape switch
        {
            "integers" => (object)i,
            "fractions" => i + 0.25,
            _ => new { id = i, sku = "sku-" + i, price = i + 0.99, tags = new[] { "a", "b" } },
        });
        _source = JsonSerializer.SerializeToElement(items);
    }

    /// <summary>The conversion as it was up to 2.0.1: every non-integer becomes a double.</summary>
    [Benchmark(Baseline = true)]
    public int Before() => _source.EnumerateArray().Select(Legacy).ToList().Count;

    /// <summary>The shipped conversion.</summary>
    [Benchmark]
    public int After() => ForEachSourceResolver.ToItemList(_source).Count;

    private static object? Legacy(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.TryGetInt64(out var l) ? l : (object)element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.Object => element.EnumerateObject().ToDictionary(p => p.Name, p => Legacy(p.Value), StringComparer.Ordinal),
        JsonValueKind.Array => element.EnumerateArray().Select(Legacy).ToList(),
        _ => element.GetRawText(),
    };
}
