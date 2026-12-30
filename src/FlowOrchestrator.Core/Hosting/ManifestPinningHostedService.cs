using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Expressions;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Core.Hosting;

/// <summary>
/// Checks the flows of this host before anything starts, those that it pins in full, and stores the versions of these once everything has.
/// </summary>
/// <remarks>
/// The checks need no store and run in <see cref="StartingAsync"/>, which the host completes before it starts any service: a host that cannot pin
/// a flow as configured does not take work first.
/// </remarks>
internal sealed class ManifestPinningHostedService : IHostedLifecycleService
{
    private readonly PinnedManifests _manifests;
    private readonly FlowRegistry _flows;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ManifestPinningHostedService> _logger;

    /// <summary>Creates the service.</summary>
    /// <param name="manifests">The versions this process holds, and the options.</param>
    /// <param name="flows">The registered flows.</param>
    /// <param name="scopeFactory">For the store and the step handlers, which may be scoped.</param>
    /// <param name="logger">Logger.</param>
    public ManifestPinningHostedService(PinnedManifests manifests, FlowRegistry flows, IServiceScopeFactory scopeFactory, ILogger<ManifestPinningHostedService> logger)
    {
        _manifests = manifests;
        _flows = flows;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    /// <summary>Checks that everything pinned here can be pinned.</summary>
    /// <param name="cancellationToken">Not used: nothing here waits.</param>
    /// <exception cref="InvalidOperationException">A flow cannot be pinned, or nothing can. The message says what to change.</exception>
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        var options = _manifests.Options;
        await using var scope = _scopeFactory.CreateAsyncScope();
        var handled = scope.ServiceProvider.GetServices<IStepHandlerMetadata>().Select(handler => handler.Type).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Not an error: a host that only shows the dashboard registers the flows without their handlers. On any other, the steps fail.
        foreach (var flow in _flows.Flows.Where(flow => !options.Enabled || !options.IsPinned(flow)))
        {
            var missing = StepTypes(flow.Manifest.Steps).Where(type => !handled.Contains(type)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (missing.Count > 0)
            {
                HostingLog.HandlersMissing(_logger, flow.DisplayName(), flow.Id, string.Join(", ", missing));
            }
        }

        foreach (var flow in _flows.Flows)
        {
            ReportUnreadableClauses(flow, flow.Manifest.Steps, StepKeys(flow.Manifest.Steps).ToHashSet(StringComparer.Ordinal));
        }

        if (!options.Enabled)
        {
            return;
        }

        if (scope.ServiceProvider.GetService<IFlowManifestPinStore>() is null)
        {
            throw new InvalidOperationException(
                "UseManifestPinning() needs a storage backend that stores manifest versions, and none is registered. The SQL Server, PostgreSQL and in-memory backends do; "
                + $"a custom one has to implement {nameof(IFlowManifestPinStore)} and register it.");
        }

        if (options.NotRegistered(_flows.Flows).ToList() is { Count: > 0 } unknown)
        {
            throw new InvalidOperationException(
                $"UseManifestPinning() names flows that are not registered: {string.Join(", ", unknown.Select(type => type.Name))}. Add them with AddFlow<T>(), or do not name them.");
        }

        foreach (var flow in _flows.Flows.Where(options.IsPinned))
        {
            var current = _manifests.GetCurrent(flow);
            var missing = StepTypes(current.View.Manifest.Steps).Where(type => !handled.Contains(type)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (missing.Count > 0)
            {
                if (options.RequireStepHandlers)
                {
                    throw new InvalidOperationException(
                        $"Flow '{flow.DisplayName()}' ({flow.Id}) is pinned, and no step handler is registered for: {string.Join(", ", missing)}. Its runs would be parked at these steps. "
                        + $"Register the handlers, or set {nameof(ManifestPinningOptions)}.{nameof(ManifestPinningOptions.RequireStepHandlers)} to false if this host only starts runs.");
                }

                PinningLog.HandlersMissing(_logger, flow.DisplayName(), flow.Id, string.Join(", ", missing));
            }

            PinningLog.FlowPinned(_logger, flow.DisplayName(), flow.Id, current.View.Version, current.View.ManifestHash[..12]);
        }
    }

    /// <summary>Stores the current versions, so that they are listed before the first run starts.</summary>
    /// <param name="cancellationToken">Cancels the writes.</param>
    /// <remarks>A failure is only logged: the first trigger of each flow stores its version if this has not.</remarks>
    public async Task StartedAsync(CancellationToken cancellationToken)
    {
        foreach (var flow in _flows.Flows.Where(_manifests.Options.IsPinned))
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                await _manifests.GetCurrent(flow).EnsureSavedAsync(scope.ServiceProvider.GetRequiredService<IFlowManifestPinStore>(), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                PinningLog.VersionNotSavedYet(_logger, ex, flow.DisplayName(), flow.Id);
            }
        }
    }

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc/>
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc/>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc/>
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static IEnumerable<string> StepKeys(StepCollection steps)
        => steps.SelectMany(static step => step.Value is LoopStepMetadata loop ? StepKeys(loop.Steps).Prepend(step.Key) : [step.Key]);

    // A warning and no error: such a flow has always started, and its other steps run.
    private void ReportUnreadableClauses(IFlowDefinition flow, StepCollection steps, HashSet<string> keys)
    {
        foreach (var (key, step) in steps)
        {
            var problems = step.RunAfter.Values
                .Select(condition => condition?.When)
                .Where(when => !string.IsNullOrWhiteSpace(when))
                .Select(when => BooleanExpressionEvaluator.FindError(when!, name => name.Contains('.', StringComparison.Ordinal) || keys.Contains(name)))
                .OfType<string>();
            foreach (var problem in problems)
            {
                HostingLog.WhenClauseUnreadable(_logger, key, flow.DisplayName(), flow.Id, problem);
            }

            if (step is LoopStepMetadata loop)
            {
                ReportUnreadableClauses(flow, loop.Steps, keys);
            }
        }
    }

    private static IEnumerable<string> StepTypes(StepCollection steps)
        => steps.Values.SelectMany(step => step is IScopedStep scoped ? StepTypes(scoped.Steps).Prepend(step.Type) : [step.Type]);
}
