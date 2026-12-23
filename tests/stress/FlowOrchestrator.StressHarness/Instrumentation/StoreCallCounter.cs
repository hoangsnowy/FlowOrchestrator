using System.Collections.Concurrent;
using System.Diagnostics;

namespace FlowOrchestrator.StressHarness.Instrumentation;

/// <summary>
/// Counts storage round trips per interface method, the time spent inside them, and — for the
/// methods that return a run-sized collection — the number of rows they returned.
/// </summary>
/// <remarks>
/// Row counts are the noise-free O(n²) detector: on InMemory a status-map copy is too cheap to show
/// up in wall time at a few hundred iterations, but "rows read per step" doubling when the run
/// doubles is unambiguous on any machine. Per call the counter costs one dictionary lookup on a
/// constant string plus two <see cref="Interlocked"/> adds.
/// </remarks>
internal sealed class StoreCallCounter
{
    private readonly ConcurrentDictionary<string, OpStats> _ops = new(StringComparer.Ordinal);
    private readonly Lock _watchGate = new();
    private readonly List<(string Op, long Target, TaskCompletionSource Tcs)> _watches = [];
    private volatile int _watchCount;

    /// <summary>Captures the start timestamp of a store call.</summary>
    /// <returns>A <see cref="Stopwatch.GetTimestamp"/> value.</returns>
    public static long Begin() => Stopwatch.GetTimestamp();

    /// <summary>Records one completed call to <paramref name="op"/>.</summary>
    /// <param name="op">Stable operation name, <c>Interface.Method</c>.</param>
    /// <param name="startTimestamp">Value returned by <see cref="Begin"/>.</param>
    /// <param name="rows">Rows (collection elements) the call returned, when it returns a collection.</param>
    public void End(string op, long startTimestamp, int rows = 0)
    {
        var elapsed = Stopwatch.GetTimestamp() - startTimestamp;
        var stats = _ops.GetOrAdd(op, static _ => new OpStats());
        var calls = Interlocked.Increment(ref stats.Calls);
        Interlocked.Add(ref stats.Ticks, elapsed);
        if (rows > 0)
        {
            Interlocked.Add(ref stats.Rows, rows);
        }

        if (_watchCount > 0)
        {
            CheckWatches(op, calls);
        }
    }

    /// <summary>
    /// Returns a task that completes once <paramref name="op"/> has been called
    /// <paramref name="target"/> times in total — a logical event to wait on instead of polling.
    /// </summary>
    /// <param name="op">Operation name.</param>
    /// <param name="target">Total call count to wait for.</param>
    /// <returns>The task.</returns>
    public Task WhenCalls(string op, long target)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_watchGate)
        {
            if (_ops.TryGetValue(op, out var s) && Interlocked.Read(ref s.Calls) >= target)
            {
                return Task.CompletedTask;
            }

            _watches.Add((op, target, tcs));
            _watchCount = _watches.Count;

            Interlocked.MemoryBarrier();

            // Re-check after publishing the watch: an End() that incremented to the target before it
            // could see _watchCount > 0 would otherwise never complete this task (lost wakeup).
            if (_ops.TryGetValue(op, out s) && Interlocked.Read(ref s.Calls) >= target)
            {
                _watches.RemoveAt(_watches.Count - 1);
                _watchCount = _watches.Count;
                return Task.CompletedTask;
            }
        }

        return tcs.Task;
    }

    /// <summary>Total calls to <paramref name="op"/> so far.</summary>
    /// <param name="op">Operation name.</param>
    /// <returns>The count.</returns>
    public long Calls(string op) => _ops.TryGetValue(op, out var s) ? Interlocked.Read(ref s.Calls) : 0;

    /// <summary>Clears every counter (after warm-up).</summary>
    public void Reset() => _ops.Clear();

    /// <summary>Snapshot of every operation seen, ordered by call count descending.</summary>
    /// <returns>The snapshot.</returns>
    public IReadOnlyList<StoreOpSnapshot> Snapshot()
    {
        var list = new List<StoreOpSnapshot>(_ops.Count);
        foreach (var (op, s) in _ops)
        {
            var calls = Interlocked.Read(ref s.Calls);
            var ticks = Interlocked.Read(ref s.Ticks);
            list.Add(new StoreOpSnapshot(
                op, calls, Interlocked.Read(ref s.Rows),
                ticks * 1000d / Stopwatch.Frequency,
                calls == 0 ? 0 : ticks * 1_000_000d / Stopwatch.Frequency / calls));
        }

        list.Sort((a, b) => b.Calls.CompareTo(a.Calls));
        return list;
    }

    private void CheckWatches(string op, long calls)
    {
        lock (_watchGate)
        {
            for (var i = _watches.Count - 1; i >= 0; i--)
            {
                var (watchOp, target, tcs) = _watches[i];
                if (calls >= target && string.Equals(watchOp, op, StringComparison.Ordinal))
                {
                    tcs.TrySetResult();
                    _watches.RemoveAt(i);
                }
            }

            _watchCount = _watches.Count;
        }
    }

    private sealed class OpStats
    {
        public long Calls;
        public long Ticks;
        public long Rows;
    }
}

/// <summary>Counter values for one store operation.</summary>
/// <param name="Op">Operation name, <c>Interface.Method</c>.</param>
/// <param name="Calls">Number of calls.</param>
/// <param name="Rows">Collection elements returned in total (0 for scalar results).</param>
/// <param name="TotalMs">Wall time spent inside the call, summed over calls.</param>
/// <param name="MeanMicros">Mean wall time per call, in microseconds.</param>
internal sealed record StoreOpSnapshot(string Op, long Calls, long Rows, double TotalMs, double MeanMicros);
