using System.Diagnostics;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.Testing.Internal;

/// <summary>
/// Polls <see cref="IFlowRunStore"/> at a fixed cadence until a run reaches a terminal status
/// or the supplied timeout elapses.
/// </summary>
internal static class RunPoller
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(25);

    public static async Task WaitForStepAsync(IFlowRunStore runStore, Guid runId, string stepKey, StepStatus status, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var run = await runStore.GetRunDetailAsync(runId).ConfigureAwait(false);
            if (run?.Steps?.Any(step => step.StepKey == stepKey && step.Status == status.ToString()) == true)
            {
                return;
            }

            if (sw.Elapsed >= timeout)
            {
                var steps = string.Join(", ", run?.Steps?.Select(step => $"{step.StepKey}={step.Status}") ?? []);
                throw new TimeoutException($"Step '{stepKey}' of run {runId} was not {status} within {timeout}. The run is {run?.Status ?? "not there"}; its steps: {(steps.Length > 0 ? steps : "none")}.");
            }

            await Task.Delay(PollInterval).ConfigureAwait(false);
        }
    }

    public static async Task<FlowTestRunResult> WaitForTerminalAsync(
        IFlowRunStore runStore,
        Guid runId,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var deadline = sw.Elapsed + timeout;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var run = await runStore.GetRunDetailAsync(runId).ConfigureAwait(false);
            if (run is not null && ResultMapper.IsTerminal(run.Status))
            {
                return ResultMapper.Map(run, sw.Elapsed, timedOut: false);
            }

            if (sw.Elapsed >= deadline)
            {
                var snapshot = run ?? new FlowRunRecord
                {
                    Id = runId,
                    Status = "Running",
                    StartedAt = DateTimeOffset.UtcNow
                };
                return ResultMapper.Map(snapshot, sw.Elapsed, timedOut: true);
            }

            try
            {
                await Task.Delay(PollInterval, ct).ConfigureAwait(false);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                // Delay was cancelled by the deadline-driven token; loop will exit on next iteration.
            }
        }
    }
}
