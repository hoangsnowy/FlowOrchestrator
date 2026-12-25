using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Hosting.Internal;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Core.Hosting;

/// <summary>Sends parked steps again, every five seconds.</summary>
/// <remarks>
/// On every host whose store supports parks, also without <c>UseManifestPinning()</c>: after pinning was turned off, the steps that are parked still have to go on. Every
/// replica runs it; the store gives each due step to one.
/// </remarks>
internal sealed class FlowParkedStepHostedService : BackgroundService
{
    /// <summary>The time between two passes.</summary>
    internal static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The interval on a host that does not honour pins. It parks nothing, and only looks after steps that were left behind when pinning was turned off too early.
    /// </summary>
    internal static readonly TimeSpan SweepIntervalWithoutPinning = TimeSpan.FromMinutes(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ManifestPinningOptions _options;
    private readonly ILogger<FlowParkedStepHostedService> _logger;

    /// <summary>Creates the service.</summary>
    /// <param name="scopeFactory">Creates the scope each pass resolves the store and dispatcher from.</param>
    /// <param name="options">When steps are tried again, reported and given up.</param>
    /// <param name="logger">Logger.</param>
    public FlowParkedStepHostedService(IServiceScopeFactory scopeFactory, ManifestPinningOptions options, ILogger<FlowParkedStepHostedService> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options;
        _logger = logger;
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            if (scope.ServiceProvider.GetService<IFlowManifestPinStore>() is null)
            {
                return;
            }
        }

        using var timer = new PeriodicTimer(_options.Enabled ? SweepInterval : SweepIntervalWithoutPinning);
        do
        {
            await SweepOnceAsync(stoppingToken).ConfigureAwait(false);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    /// <summary>Runs one pass in a fresh scope; any failure is logged and the next pass tries again.</summary>
    /// <param name="stoppingToken">The host's stopping token.</param>
    /// <returns>The number of messages sent, or 0 when the pass failed.</returns>
    internal async Task<int> SweepOnceAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var recoverer = new ParkedStepRecoverer(
                services.GetRequiredService<IFlowManifestPinStore>(),
                services.GetServices<IFlowRunControlStore>().FirstOrDefault(),
                services.GetRequiredService<FlowRegistry>(),
                services.GetRequiredService<IStepDispatcher>(),
                services.GetRequiredService<IOutputsRepository>(),
                services.GetRequiredService<IFlowEventNotifier>(),
                _options,
                _logger);
            return await recoverer.RecoverAsync(stoppingToken).ConfigureAwait(false);
        }
        // Only the stopping token's own cancellation ends the loop; see FlowUnsentDispatchRecoveryHostedService.
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            PinningLog.ParkSweepFailed(_logger, ex);
            return 0;
        }
    }
}
