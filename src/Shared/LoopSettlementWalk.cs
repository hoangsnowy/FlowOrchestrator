using System.Globalization;

namespace FlowOrchestrator.Storage.Internal;

/// <summary>
/// The low-water-mark walk behind every built-in store's <c>CountSettledIterationsAsync</c> (#302): starting at
/// the loop's persisted settled prefix <c>W</c>, it visits iterations in index order and stops at the first one
/// that has not started.
/// </summary>
/// <remarks>
/// <para>
/// This file is compiled into each store assembly (a linked source file, never a cross-package internal), so
/// the three backends share one definition of "settled", "started" and "conclusive".
/// </para>
/// <para>
/// <b>Why stopping at the first unstarted iteration is exact.</b> Admission only ever hands out the lowest
/// unstarted indices, so started iterations form a prefix <c>[0, A)</c> (see the remarks of the engine's
/// <c>AdvanceLoopAsync</c>). A settled iteration is started, so nothing at or above the first unstarted index
/// can be settled. If that invariant is ever broken by a gap, the count comes out low; the engine then admits
/// the gap (admission dispatches every iteration in its window that has no entry row), so the gap heals
/// itself instead of being skipped. The loop is never settled on this count alone: a store re-verifies with
/// the exact range count before it reports every iteration settled.
/// </para>
/// <para>
/// <b>Complexity per call:</b> O(|body| · (A − W)) lookups, at most <see cref="KeyBudget"/> keys. In steady
/// state <c>A − W</c> is about the loop's concurrency limit, so a settle costs O(limit · |body|) whatever the
/// loop's length, where the former range count cost O(rows of the loop). Past the budget (a straggler far
/// behind a fast window, or an unbounded loop counted at its end) the store falls back to the exact range
/// count, so a call is never asymptotically worse than before.
/// </para>
/// </remarks>
internal struct LoopSettlementWalk
{
    /// <summary>Most status keys one call may probe before the store falls back to the exact range count.</summary>
    /// <remarks>Well under SQL Server's 2 100-parameter limit, and the keys travel as one JSON or array parameter anyway.</remarks>
    internal const int KeyBudget = 512;

    private readonly int _iterations;
    private readonly int _end;
    private bool _gap;

    /// <summary>Starts a walk at the persisted settled prefix.</summary>
    /// <param name="settledPrefix">The stored low-water mark: every iteration below it is settled.</param>
    /// <param name="iterations">The loop's iteration count.</param>
    /// <param name="bodyCount">Number of distinct direct body children.</param>
    internal LoopSettlementWalk(int settledPrefix, int iterations, int bodyCount)
    {
        _iterations = Math.Max(0, iterations);
        SettledPrefix = Math.Clamp(settledPrefix, 0, _iterations);
        Next = SettledPrefix;
        var width = Math.Max(1, KeyBudget / Math.Max(1, bodyCount));
        _end = (int)Math.Min(_iterations, (long)Next + width);
    }

    /// <summary>The new low-water mark: the first index at or above the starting one that is not settled.</summary>
    internal int SettledPrefix { get; private set; }

    /// <summary>Settled iterations above <see cref="SettledPrefix"/> (out-of-order settles inside the window).</summary>
    internal int SettledAbove { get; private set; }

    /// <summary>The next iteration index to visit.</summary>
    internal int Next { get; private set; }

    /// <summary>Whether the walk met an iteration that has not started, which ends it.</summary>
    internal bool Stopped { get; private set; }

    /// <summary>Whether another iteration may be visited within the key budget.</summary>
    internal readonly bool CanVisit => !Stopped && Next < _end;

    /// <summary>How many more iterations the budget allows.</summary>
    internal readonly int RemainingIterations => Stopped ? 0 : _end - Next;

    /// <summary>
    /// Whether <see cref="Settled"/> is the loop's whole answer: the walk reached an unstarted iteration or the
    /// end of the loop. When <see langword="false"/> the budget ran out first and the store must count exactly.
    /// </summary>
    internal readonly bool IsConclusive => Stopped || Next >= _iterations;

    /// <summary>The settled-iteration count the walk established.</summary>
    internal readonly int Settled => SettledPrefix + SettledAbove;

    /// <summary>Records the iteration at <see cref="Next"/> and moves past it.</summary>
    /// <param name="started">Whether any body child of the iteration has a status row or a dispatch-ledger row.</param>
    /// <param name="settled">Whether every body child of the iteration has a terminal status row.</param>
    internal void Visit(bool started, bool settled)
    {
        if (!started)
        {
            Stopped = true;
            return;
        }

        if (settled)
        {
            if (_gap)
            {
                SettledAbove++;
            }
            else
            {
                SettledPrefix = Next + 1;
            }
        }
        else
        {
            _gap = true;
        }

        Next++;
    }

    /// <summary>
    /// Returns whether <paramref name="status"/> is open (Running or Pending); every other status is terminal —
    /// the verdict the stores' status parsing reaches, which reads an unrecognised status as Failed.
    /// </summary>
    /// <param name="status">A stored step status.</param>
    /// <returns><see langword="true"/> for Running and Pending, compared case-insensitively.</returns>
    internal static bool IsOpenStatus(string? status)
        => string.Equals(status, "Running", StringComparison.OrdinalIgnoreCase)
           || string.Equals(status, "Pending", StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns the key prefix <c>{loop}.{index}.</c> of one iteration.</summary>
    /// <param name="loopStepKey">Runtime key of the loop step.</param>
    /// <param name="index">Iteration index, written in its canonical decimal form.</param>
    /// <returns>The prefix a body child's key is appended to.</returns>
    internal static string IterationPrefix(string loopStepKey, int index)
        => string.Concat(loopStepKey, ".", index.ToString(CultureInfo.InvariantCulture), ".");

    /// <summary>
    /// Returns a process-independent signature of the body set, stored next to the low-water mark so that a
    /// manifest whose loop body changed mid-run (latest-wins) cannot reuse a mark computed for another body.
    /// </summary>
    /// <param name="body">The distinct body child keys.</param>
    /// <returns>A 32-bit FNV-1a hash of the keys in ordinal order; never <see cref="string.GetHashCode()"/>, which is randomised per process.</returns>
    internal static int BodySignature(string[] body)
    {
        var sorted = (string[])body.Clone();
        Array.Sort(sorted, StringComparer.Ordinal);
        var hash = 2166136261u;
        foreach (var key in sorted)
        {
            foreach (var c in key)
            {
                hash = (hash ^ c) * 16777619u;
            }

            // A separator no key contains, so {"ab"} and {"a", "b"} differ.
            hash = (hash ^ '\n') * 16777619u;
        }

        return unchecked((int)hash);
    }
}
