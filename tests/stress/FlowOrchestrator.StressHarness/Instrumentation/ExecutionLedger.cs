using System.Collections.Concurrent;
using System.Diagnostics;

namespace FlowOrchestrator.StressHarness.Instrumentation;

/// <summary>
/// Idempotency ledger written by every harness step handler: one entry per (run, step key) with
/// the number of times the handler body actually ran. "Execute once" is checked against this, not
/// against the engine's own bookkeeping — a duplicate execution the engine does not know about is
/// exactly the failure the ledger exists to catch.
/// </summary>
/// <remarks>
/// Process-local. The multi-replica / crash scenarios need the same ledger in the shared
/// database so executions on a killed replica are still counted.
/// </remarks>
internal sealed class ExecutionLedger
{
    private readonly ConcurrentDictionary<(Guid RunId, string StepKey), LedgerEntry> _entries = new();

    /// <summary>Records one handler execution.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="stepKey">The runtime step key (e.g. <c>loop.17.c0</c>).</param>
    public void Record(Guid runId, string stepKey)
    {
        var now = Stopwatch.GetTimestamp();
        var entry = _entries.GetOrAdd((runId, stepKey), static (_, ts) => new LedgerEntry(ts), now);
        Interlocked.Increment(ref entry.Executions);
    }

    /// <summary>Number of times the handler for (<paramref name="runId"/>, <paramref name="stepKey"/>) ran.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="stepKey">The runtime step key.</param>
    /// <returns>Execution count (0 when it never ran).</returns>
    public int Executions(Guid runId, string stepKey)
        => _entries.TryGetValue((runId, stepKey), out var e) ? Volatile.Read(ref e.Executions) : 0;

    /// <summary>First-execution timestamp, or <see langword="null"/> when it never ran.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="stepKey">The runtime step key.</param>
    /// <returns>A <see cref="Stopwatch.GetTimestamp"/> value.</returns>
    public long? FirstTimestamp(Guid runId, string stepKey)
        => _entries.TryGetValue((runId, stepKey), out var e) ? e.FirstTimestamp : null;

    /// <summary>Every (run, step) that ran more than once.</summary>
    /// <returns>Offending keys with their execution count.</returns>
    public IReadOnlyList<(Guid RunId, string StepKey, int Executions)> Duplicates()
    {
        var list = new List<(Guid, string, int)>();
        foreach (var (key, e) in _entries)
        {
            var n = Volatile.Read(ref e.Executions);
            if (n > 1)
            {
                list.Add((key.RunId, key.StepKey, n));
            }
        }

        return list;
    }

    /// <summary>Total handler executions recorded.</summary>
    public long TotalExecutions
    {
        get
        {
            long total = 0;
            foreach (var e in _entries.Values)
            {
                total += Volatile.Read(ref e.Executions);
            }

            return total;
        }
    }

    /// <summary>Forgets every entry.</summary>
    public void Reset() => _entries.Clear();

    private sealed class LedgerEntry(long firstTimestamp)
    {
        public readonly long FirstTimestamp = firstTimestamp;
        public int Executions;
    }
}
