using System.Collections.Concurrent;
using System.Diagnostics;
using FlowOrchestrator.Core.Notifications;

namespace FlowOrchestrator.StressHarness.Instrumentation;

/// <summary>
/// <see cref="IFlowEventNotifier"/> that turns <see cref="RunCompletedEvent"/> into a per-run
/// <see cref="TaskCompletionSource{TResult}"/>, so the harness waits on the logical "run is terminal"
/// event instead of polling the store. Also counts completions per run: the engine promises exactly
/// one <c>run.completed</c> per run, and a second one is an invariant violation.
/// </summary>
internal sealed class RunCompletionTracker : IFlowEventNotifier
{
    private readonly ConcurrentDictionary<Guid, RunWatch> _runs = new();
    private long _runStartedEvents;

    /// <summary>Gets (creating if needed) the watch for <paramref name="runId"/>. Safe to call before or after the run completes.</summary>
    /// <param name="runId">The run.</param>
    /// <returns>The watch.</returns>
    public RunWatch Watch(Guid runId) => _runs.GetOrAdd(runId, static _ => new RunWatch());

    /// <summary>Every run the tracker has heard of (started or completed).</summary>
    public ICollection<Guid> KnownRuns => _runs.Keys;

    /// <summary>Number of <see cref="RunStartedEvent"/>s observed.</summary>
    public long RunStartedEvents => Interlocked.Read(ref _runStartedEvents);

    /// <summary>Runs whose <c>run.completed</c> fired more than once.</summary>
    /// <returns>Run id and completion count.</returns>
    public IReadOnlyList<(Guid RunId, int Count)> DuplicateCompletions()
    {
        var list = new List<(Guid, int)>();
        foreach (var (id, w) in _runs)
        {
            if (w.CompletedEvents > 1)
            {
                list.Add((id, w.CompletedEvents));
            }
        }

        return list;
    }

    /// <summary>Forgets every run (between measurements that share a host).</summary>
    public void Reset()
    {
        _runs.Clear();
        Interlocked.Exchange(ref _runStartedEvents, 0);
    }

    /// <inheritdoc/>
    public ValueTask PublishAsync(FlowLifecycleEvent evt, CancellationToken ct = default)
    {
        switch (evt)
        {
            case RunStartedEvent started:
                Interlocked.Increment(ref _runStartedEvents);
                Watch(started.RunId).MarkStarted();
                break;
            case RunCompletedEvent completed:
                Watch(completed.RunId).MarkCompleted(completed.Status);
                break;
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>Completion state of one run.</summary>
internal sealed class RunWatch
{
    private readonly TaskCompletionSource<string> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _completedEvents;

    /// <summary>Completes with the terminal status the first time the run completes.</summary>
    public Task<string> Completion => _tcs.Task;

    /// <summary>Number of <c>run.completed</c> events seen for this run (must end at exactly 1).</summary>
    public int CompletedEvents => Volatile.Read(ref _completedEvents);

    /// <summary><see cref="Stopwatch.GetTimestamp"/> at the first <c>run.started</c>, or 0.</summary>
    public long StartedTimestamp { get; private set; }

    /// <summary><see cref="Stopwatch.GetTimestamp"/> at the first <c>run.completed</c>, or 0.</summary>
    public long CompletedTimestamp { get; private set; }

    /// <summary>Records <c>run.started</c>.</summary>
    public void MarkStarted()
    {
        if (StartedTimestamp == 0)
        {
            StartedTimestamp = Stopwatch.GetTimestamp();
        }
    }

    /// <summary>Records <c>run.completed</c>.</summary>
    /// <param name="status">Terminal status reported by the engine.</param>
    public void MarkCompleted(string status)
    {
        if (Interlocked.Increment(ref _completedEvents) == 1)
        {
            CompletedTimestamp = Stopwatch.GetTimestamp();
        }

        _tcs.TrySetResult(status);
    }
}
