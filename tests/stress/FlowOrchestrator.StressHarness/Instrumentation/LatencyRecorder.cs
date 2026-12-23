using System.Diagnostics;
using System.Text.Json.Serialization;

namespace FlowOrchestrator.StressHarness.Instrumentation;

/// <summary>
/// Thread-safe sample collector. Samples are kept exactly (no histogram bucketing) because the
/// tails are the point: p99 / p99.9 of a few hundred thousand doubles sorts in milliseconds.
/// </summary>
internal sealed class LatencyRecorder
{
    private readonly Lock _gate = new();
    private List<double> _samples = new(capacity: 1024);

    /// <summary>Adds one sample, in whatever unit the caller reports (the summary keeps the unit).</summary>
    /// <param name="value">The sample.</param>
    public void Add(double value)
    {
        lock (_gate)
        {
            _samples.Add(value);
        }
    }

    /// <summary>Adds the elapsed time since <paramref name="startTimestamp"/> in milliseconds.</summary>
    /// <param name="startTimestamp">A <see cref="Stopwatch.GetTimestamp"/> value.</param>
    public void AddElapsedMs(long startTimestamp) => Add(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);

    /// <summary>Number of samples recorded so far.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _samples.Count;
            }
        }
    }

    /// <summary>Discards every sample (used after warm-up).</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _samples = new List<double>(capacity: 1024);
        }
    }

    /// <summary>Summarises the samples recorded so far.</summary>
    /// <param name="unit">Unit label written next to the numbers.</param>
    /// <returns>Count, mean and percentiles; all zero when there is no sample.</returns>
    public Distribution Summarize(string unit)
    {
        double[] copy;
        lock (_gate)
        {
            copy = _samples.ToArray();
        }

        return Distribution.From(copy, unit);
    }
}

/// <summary>Percentile summary of a sample set. Percentiles use linear interpolation between closest ranks.</summary>
/// <param name="Unit">Unit of every value below (ms, µs, …).</param>
/// <param name="Count">Number of samples.</param>
/// <param name="Mean">Arithmetic mean.</param>
/// <param name="Min">Smallest sample.</param>
/// <param name="P50">Median.</param>
/// <param name="P90">90th percentile.</param>
/// <param name="P95">95th percentile.</param>
/// <param name="P99">99th percentile.</param>
/// <param name="P999">99.9th percentile.</param>
/// <param name="Max">Largest sample.</param>
internal sealed record Distribution(
    string Unit, int Count, double Mean, double Min, double P50, double P90, double P95, double P99,
    [property: JsonPropertyName("p99_9")] double P999, double Max)
{
    /// <summary>Builds a summary from raw samples (the array is sorted in place).</summary>
    /// <param name="samples">Samples; sorted in place.</param>
    /// <param name="unit">Unit label.</param>
    /// <returns>The summary.</returns>
    public static Distribution From(double[] samples, string unit)
    {
        if (samples.Length == 0)
        {
            return new Distribution(unit, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        }

        Array.Sort(samples);
        var sum = 0d;
        foreach (var s in samples)
        {
            sum += s;
        }

        return new Distribution(
            unit, samples.Length, sum / samples.Length, samples[0],
            Percentile(samples, 0.50), Percentile(samples, 0.90), Percentile(samples, 0.95),
            Percentile(samples, 0.99), Percentile(samples, 0.999), samples[^1]);
    }

    /// <summary>Linear-interpolated percentile of an already-sorted array.</summary>
    /// <param name="sorted">Ascending samples.</param>
    /// <param name="q">Quantile in [0, 1].</param>
    /// <returns>The interpolated value.</returns>
    public static double Percentile(double[] sorted, double q)
    {
        if (sorted.Length == 1)
        {
            return sorted[0];
        }

        var rank = q * (sorted.Length - 1);
        var lo = (int)Math.Floor(rank);
        var hi = Math.Min(lo + 1, sorted.Length - 1);
        return sorted[lo] + ((sorted[hi] - sorted[lo]) * (rank - lo));
    }

    /// <summary>One-line rendering for Markdown tables: <c>p50 / p95 / p99 / max</c>.</summary>
    /// <returns>The rendered text.</returns>
    public string Brief() => Count == 0
        ? "n/a"
        : $"{P50:0.###} / {P95:0.###} / {P99:0.###} / {Max:0.###} {Unit}";
}
