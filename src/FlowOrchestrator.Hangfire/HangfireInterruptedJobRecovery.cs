using Hangfire;
using Hangfire.States;
using Hangfire.Storage;
using Hangfire.Storage.Monitoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Hangfire;

/// <summary>
/// Puts FlowOrchestrator jobs back on their queue that Hangfire gave up on without running them, or without retrying them,
/// because its storage was unavailable for some seconds.
/// </summary>
/// <remarks>
/// <para>
/// Before a worker performs a job, and after, it writes the job's new state. When that fails ten times in a row, which takes
/// some seconds, Hangfire moves the job to <c>Failed</c> as soon as it can write again, and applies no filter to that change,
/// so <see cref="AutomaticRetryAttribute"/> does not see it. A step job that was just fetched when the database failed over
/// was therefore never performed. The step has a dispatch-ledger row, so the engine and every recovery pass take it for
/// queued, and its run stayed <c>Running</c> for ever, across restarts.
/// </para>
/// <para>
/// Hangfire names the cause in the state's reason (<see cref="InterruptedReason"/>), which tells these jobs from the ones
/// that failed on their own. A job that could not be moved to <c>Succeeded</c> has done its work and is left alone. Repeating
/// one of the others is safe: a step is claimed before it runs, and a scheduled run has an idempotency key. The requeue is
/// conditional on the job still being <c>Failed</c>, so of several replicas one wins.
/// </para>
/// <para>
/// Looks once a minute, and reads the failed jobs only when their number has changed since the last look, or every
/// <see cref="FullLookInterval"/> looks. A storage without a monitoring API is left alone.
/// </para>
/// </remarks>
internal sealed partial class HangfireInterruptedJobRecovery : BackgroundService
{
    /// <summary>How the reason of a state change that Hangfire gave up on begins; pinned by an integration test.</summary>
    internal const string InterruptedReason = "Failed to change state to a '";

    /// <summary>Looks after which the failed jobs are read although their number is the same.</summary>
    internal const int FullLookInterval = 10;

    private const int PageSize = 100;
    private const int MaxJobsPerLook = 2_000;
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly IServiceProvider _services;
    private readonly ILogger<HangfireInterruptedJobRecovery> _logger;
    private long _lastCount;
    private int _looksSinceRead;

    /// <summary>Creates the service.</summary>
    /// <param name="services">Root provider; <see cref="JobStorage"/> is optional in it.</param>
    /// <param name="logger">Receives a warning per requeued job.</param>
    public HangfireInterruptedJobRecovery(IServiceProvider services, ILogger<HangfireInterruptedJobRecovery> logger)
    {
        _services = services;
        _logger = logger;
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            do
            {
                Look();
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    /// <summary>Requeues every interrupted job there is now; a failure is logged and the next look tries again.</summary>
    /// <returns>The number of jobs put back on their queue by this call.</returns>
    internal int Look()
    {
        try
        {
            // Resolved per look: AddHangfire's registration runs the user's configuration callback, which can fail while the
            // storage is unavailable.
            if (_services.GetService<JobStorage>() is not { } storage)
            {
                return 0;
            }

            var api = storage.GetMonitoringApi();
            var count = api.FailedCount();
            if (count == 0 || (count == _lastCount && ++_looksSinceRead < FullLookInterval))
            {
                _lastCount = count;
                return 0;
            }

            var client = _services.GetService<IBackgroundJobClient>() ?? new BackgroundJobClient(storage);
            var requeued = 0;
            foreach (var (id, reason) in FindInterrupted(api))
            {
                if (client.ChangeState(id, new EnqueuedState { Reason = "Requeued by FlowOrchestrator: " + reason }, FailedState.StateName))
                {
                    requeued++;
                    LogRequeued(id, reason);
                }
            }

            _looksSinceRead = 0;
            _lastCount = count - requeued;
            return requeued;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogLookFailed(ex);
            return 0;
        }
    }

    private static List<(string Id, string Reason)> FindInterrupted(IMonitoringApi api)
    {
        // Collected first: requeuing while paging would shift the pages.
        var found = new List<(string, string)>();
        for (var from = 0; from < MaxJobsPerLook; from += PageSize)
        {
            var page = api.FailedJobs(from, PageSize);
            foreach (var (id, job) in page)
            {
                if (job is not null && IsInterrupted(job))
                {
                    found.Add((id, job.Reason));
                }
            }

            if (page.Count < PageSize)
            {
                break;
            }
        }

        return found;
    }

    /// <summary>Whether Hangfire gave up on <paramref name="job"/>, one of ours, before it was performed or before its retry was scheduled.</summary>
    /// <param name="job">A failed job as the monitoring API reports it.</param>
    /// <returns><see langword="true"/> to requeue it.</returns>
    internal static bool IsInterrupted(FailedJobDto job)
    {
        if (job.Reason is not { } reason
            || !reason.StartsWith(InterruptedReason, StringComparison.Ordinal)
            || reason.AsSpan(InterruptedReason.Length).StartsWith(SucceededState.StateName, StringComparison.Ordinal))
        {
            return false;
        }

        // A trigger that is not scheduled carries no key of its own; it is repeated only when it was not performed.
        var type = job.Job?.Type;
        return type == typeof(IHangfireStepRunner)
            || (type == typeof(IHangfireFlowTrigger)
                && (job.Job!.Method.Name == nameof(IHangfireFlowTrigger.TriggerByScheduleAsync)
                    || reason.AsSpan(InterruptedReason.Length).StartsWith(ProcessingState.StateName, StringComparison.Ordinal)));
    }

    [LoggerMessage(EventId = 3162, Level = LogLevel.Warning,
        Message = "Hangfire had given up on job {JobId} because its storage was unavailable ({Reason}); put it back on its queue.")]
    private partial void LogRequeued(string jobId, string reason);

    [LoggerMessage(EventId = 3163, Level = LogLevel.Debug,
        Message = "Could not look for jobs that Hangfire gave up on while its storage was unavailable; the next look is in a minute.")]
    private partial void LogLookFailed(Exception exception);
}
