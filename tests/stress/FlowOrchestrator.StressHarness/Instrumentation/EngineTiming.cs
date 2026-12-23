using System.Collections.Concurrent;
using System.Diagnostics;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;

namespace FlowOrchestrator.StressHarness.Instrumentation;

/// <summary>
/// Ambient handler-time accumulator. <see cref="TimingFlowOrchestrator"/> installs a fresh box per
/// <c>RunStepAsync</c>; the harness's step handlers add their own elapsed time to it, so the engine's
/// share of the step is <c>RunStepAsync wall time − handler time</c>.
/// </summary>
internal static class HandlerClock
{
    private static readonly AsyncLocal<HandlerTimeBox?> _current = new();

    /// <summary>The box for the step executing on this async flow, if any.</summary>
    public static HandlerTimeBox? Current
    {
        get => _current.Value;
        set => _current.Value = value;
    }

    /// <summary>Adds handler time to the current box (no-op outside a timed step).</summary>
    /// <param name="startTimestamp">A <see cref="Stopwatch.GetTimestamp"/> value taken at handler entry.</param>
    public static void AddSince(long startTimestamp)
    {
        if (_current.Value is { } box)
        {
            box.Ticks += Stopwatch.GetTimestamp() - startTimestamp;
            box.Invocations++;
        }
    }
}

/// <summary>Mutable holder shared between the timing decorator and the handler it wraps.</summary>
internal sealed class HandlerTimeBox
{
    /// <summary>Stopwatch ticks spent inside harness handlers.</summary>
    public long Ticks;

    /// <summary>Number of harness-handler invocations inside this <c>RunStepAsync</c> (0 = claim lost / skipped / built-in handler).</summary>
    public int Invocations;
}

/// <summary>Per step type: engine overhead (handler excluded) and the number of <c>RunStepAsync</c> calls.</summary>
internal sealed class EngineStepTimer
{
    private readonly ConcurrentDictionary<string, LatencyRecorder> _overheadByType = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LatencyRecorder> _noHandlerByType = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, StrongBoxLong> _completedByType = new(StringComparer.Ordinal);
    private readonly Lock _watchGate = new();
    private readonly List<(string Type, long Target, TaskCompletionSource Tcs)> _watches = [];
    private volatile int _watchCount;

    /// <summary>Records one finished <c>RunStepAsync</c>.</summary>
    /// <param name="stepType">The step's manifest type.</param>
    /// <param name="totalTicks">Wall time of <c>RunStepAsync</c>.</param>
    /// <param name="box">Handler time accumulated inside it.</param>
    public void Record(string stepType, long totalTicks, HandlerTimeBox box)
    {
        var overheadMicros = (totalTicks - box.Ticks) * 1_000_000d / Stopwatch.Frequency;

        // A harness handler that was never invoked means the claim was lost, the run was already
        // terminal, or the type is a built-in (ForEach / WaitForSignal) — keep those apart so the
        // headline "engine overhead per step" is measured on steps that really executed.
        var bucket = box.Invocations > 0 ? _overheadByType : _noHandlerByType;
        bucket.GetOrAdd(stepType, static _ => new LatencyRecorder()).Add(overheadMicros);

        var completed = Interlocked.Increment(ref _completedByType.GetOrAdd(stepType, static _ => new StrongBoxLong()).Value);
        if (_watchCount > 0)
        {
            CheckWatches(stepType, completed);
        }
    }

    /// <summary>Completes once <paramref name="target"/> <c>RunStepAsync</c> calls for <paramref name="stepType"/> have returned.</summary>
    /// <param name="stepType">Manifest step type.</param>
    /// <param name="target">Total completed calls to wait for.</param>
    /// <returns>The task.</returns>
    public Task WhenCompleted(string stepType, long target)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_watchGate)
        {
            if (_completedByType.TryGetValue(stepType, out var box) && Interlocked.Read(ref box.Value) >= target)
            {
                return Task.CompletedTask;
            }

            _watches.Add((stepType, target, tcs));
            _watchCount = _watches.Count;

            Interlocked.MemoryBarrier();

            // Re-check after publishing the watch (same lost-wakeup reasoning as StoreCallCounter.WhenCalls).
            if (_completedByType.TryGetValue(stepType, out box) && Interlocked.Read(ref box.Value) >= target)
            {
                _watches.RemoveAt(_watches.Count - 1);
                _watchCount = _watches.Count;
                return Task.CompletedTask;
            }
        }

        return tcs.Task;
    }

    /// <summary>Engine overhead (µs) of steps whose harness handler ran, by step type.</summary>
    /// <returns>Distribution per step type.</returns>
    public IReadOnlyDictionary<string, Distribution> OverheadByType()
        => _overheadByType.ToDictionary(kv => kv.Key, kv => kv.Value.Summarize("µs"), StringComparer.Ordinal);

    /// <summary>Wall time (µs) of <c>RunStepAsync</c> calls in which no harness handler ran, by step type.</summary>
    /// <returns>Distribution per step type.</returns>
    public IReadOnlyDictionary<string, Distribution> NoHandlerByType()
        => _noHandlerByType.ToDictionary(kv => kv.Key, kv => kv.Value.Summarize("µs"), StringComparer.Ordinal);

    /// <summary>All overhead samples of one step type merged, as a single distribution.</summary>
    /// <param name="stepType">Manifest step type.</param>
    /// <returns>The distribution (empty when the type never ran).</returns>
    public Distribution Overhead(string stepType)
        => _overheadByType.TryGetValue(stepType, out var r) ? r.Summarize("µs") : Distribution.From([], "µs");

    /// <summary>Clears every sample and counter (after warm-up).</summary>
    public void Reset()
    {
        _overheadByType.Clear();
        _noHandlerByType.Clear();
        _completedByType.Clear();
    }

    private void CheckWatches(string stepType, long completed)
    {
        lock (_watchGate)
        {
            for (var i = _watches.Count - 1; i >= 0; i--)
            {
                var (type, target, tcs) = _watches[i];
                if (completed >= target && string.Equals(type, stepType, StringComparison.Ordinal))
                {
                    tcs.TrySetResult();
                    _watches.RemoveAt(i);
                }
            }

            _watchCount = _watches.Count;
        }
    }

    private sealed class StrongBoxLong
    {
        public long Value;
    }
}

/// <summary>
/// <see cref="IFlowOrchestrator"/> decorator that times every <c>RunStepAsync</c>. Every runtime
/// (InMemory channel consumer, Hangfire job target, Service Bus processor) resolves the engine
/// through <see cref="IFlowOrchestrator"/>, so this sees every step execution without a seam in
/// library code.
/// </summary>
/// <param name="inner">The real engine.</param>
/// <param name="timer">Where timings go.</param>
internal sealed class TimingFlowOrchestrator(IFlowOrchestrator inner, EngineStepTimer timer) : IFlowOrchestrator
{
    /// <inheritdoc/>
    public ValueTask<object?> TriggerAsync(ITriggerContext context, CancellationToken ct = default)
        => inner.TriggerAsync(context, ct);

    /// <inheritdoc/>
    public ValueTask<object?> TriggerByScheduleAsync(Guid flowId, string triggerKey, string? jobId = null, CancellationToken ct = default)
        => inner.TriggerByScheduleAsync(flowId, triggerKey, jobId, ct);

    /// <inheritdoc/>
    public async ValueTask<object?> RunStepAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step, CancellationToken ct = default)
    {
        var box = new HandlerTimeBox();
        HandlerClock.Current = box;
        var start = Stopwatch.GetTimestamp();
        try
        {
            return await inner.RunStepAsync(context, flow, step, ct).ConfigureAwait(false);
        }
        finally
        {
            timer.Record(step.Type, Stopwatch.GetTimestamp() - start, box);
        }
    }

    /// <inheritdoc/>
    public ValueTask<object?> RetryStepAsync(Guid flowId, Guid runId, string stepKey, CancellationToken ct = default)
        => inner.RetryStepAsync(flowId, runId, stepKey, ct);
}
