using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Core.Hosting;

/// <summary>
/// Looks at startup and then every 15 minutes for hosts and runs that do not fit together: a host that does not honour pins although pinned runs are in
/// flight, and what else an operator has to know about them.
/// </summary>
/// <remarks>
/// <para>
/// The store cannot keep a host that ignores pins from executing a pinned run's steps from its own manifest, so the host says so. Repeated, because in the
/// first deploy of a rollout there are no pinned runs to find yet. It only logs: stopping a host would block a rollback in the middle of an incident.
/// </para>
/// <para>Two or three aggregate queries per pass, off every step's path.</para>
/// </remarks>
internal sealed class PinnedRunWatchHostedService : BackgroundService
{
    /// <summary>The time between two passes.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Before the first pass, so that this host and those started with it have written their heartbeats.
    /// </summary>
    internal static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(30);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly PinnedManifests _manifests;
    private readonly FlowRegistry _flows;
    private readonly FlowServerOptions _serverOptions;
    private readonly ILogger<PinnedRunWatchHostedService> _logger;
    private string? _hostsReported;
    private int _otherRunsReported;
    private readonly HashSet<string> _versionsReported = new(StringComparer.Ordinal);

    /// <summary>Creates the service.</summary>
    /// <param name="scopeFactory">Creates the scope each pass resolves the stores from.</param>
    /// <param name="manifests">Which flows this host pins, and whether it honours pins.</param>
    /// <param name="flows">The flows of this host.</param>
    /// <param name="serverOptions">When a server counts as gone.</param>
    /// <param name="logger">Logger.</param>
    public PinnedRunWatchHostedService(
        IServiceScopeFactory scopeFactory, PinnedManifests manifests, FlowRegistry flows, FlowServerOptions serverOptions, ILogger<PinnedRunWatchHostedService> logger)
    {
        _scopeFactory = scopeFactory;
        _manifests = manifests;
        _flows = flows;
        _serverOptions = serverOptions;
        _logger = logger;
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(FirstDelay, stoppingToken).ConfigureAwait(false);
        using var timer = new PeriodicTimer(Interval);
        do
        {
            if (!await LookOnceAsync(stoppingToken).ConfigureAwait(false))
            {
                return;
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    /// <summary>Runs one pass. A failure is logged, and the next pass tries again.</summary>
    /// <param name="stoppingToken">The host's stopping token.</param>
    /// <returns><see langword="false"/> when the storage backend has no pin store, so that there is nothing to look at.</returns>
    internal async Task<bool> LookOnceAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<IFlowManifestPinStore>() is not { } store)
            {
                return false;
            }

            var counts = await store.CountPinnedRunsAsync([.. _flows.Flows.Select(flow => flow.Id)], stoppingToken).ConfigureAwait(false);
            if (!_manifests.Options.Enabled)
            {
                if (counts.OfRegisteredFlows > 0)
                {
                    PinningLog.HostIgnoresPins(_logger, counts.OfRegisteredFlows);
                }

                return true;
            }

            if (counts.OfOtherFlows > 0 && _otherRunsReported == 0)
            {
                PinningLog.PinnedRunsOfUnknownFlows(_logger, counts.OfOtherFlows);
            }

            _otherRunsReported = counts.OfOtherFlows;
            var pinned = _flows.Flows.Where(_manifests.Options.IsPinned).ToList();
            if (pinned.Count > 0)
            {
                await ReportHostsThatIgnorePinsAsync(scope.ServiceProvider.GetService<IFlowServerStore>(), stoppingToken).ConfigureAwait(false);
                foreach (var flow in pinned)
                {
                    await ReportVersionsWithOneNameAsync(store, flow, stoppingToken).ConfigureAwait(false);
                }
            }
        }
        // Only the stopping token's own cancellation ends the loop; see FlowUnsentDispatchRecoveryHostedService.
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            PinningLog.WatchFailed(_logger, ex);
        }

        return true;
    }

    /// <summary>Warns when a live host does not honour pins, once for each set of such hosts.</summary>
    /// <remarks>A warning and no error: the first host of every rollout sees the ones before it.</remarks>
    private async Task ReportHostsThatIgnorePinsAsync(IFlowServerStore? servers, CancellationToken cancellationToken)
    {
        if (servers is null || !_serverOptions.Enabled)
        {
            return;
        }

        var hosts = string.Join(", ", (await servers.GetServersAsync(cancellationToken).ConfigureAwait(false))
            .Where(server => server.HonoursPins != true && (server.ObservedAt ?? DateTimeOffset.UtcNow) - server.LastHeartbeatAt <= _serverOptions.StaleAfter)
            .Select(server => $"{server.ServerId} ({server.Version ?? "unknown version"})")
            .Order(StringComparer.Ordinal));
        if (hosts.Length > 0 && hosts != _hostsReported)
        {
            PinningLog.OtherHostsIgnorePins(_logger, hosts);
        }

        _hostsReported = hosts;
    }

    /// <summary>Warns once when runs are in flight on two versions of a flow that nobody can tell apart by their <c>Version</c>.</summary>
    private async Task ReportVersionsWithOneNameAsync(IFlowManifestPinStore store, IFlowDefinition flow, CancellationToken cancellationToken)
    {
        var usage = await store.GetVersionUsageAsync(flow.Id, cancellationToken).ConfigureAwait(false);
        foreach (var version in usage.Where(version => version.ActiveRuns > 0).GroupBy(version => version.FlowVersion, StringComparer.Ordinal).Where(group => group.Count() > 1))
        {
            var isNew = _versionsReported.Add($"{flow.Id}:{version.Key}");
            if (isNew)
            {
                PinningLog.VersionsWithOneName(_logger, flow.DisplayName(), flow.Id, version.Count(), version.Key);
            }
        }
    }
}
