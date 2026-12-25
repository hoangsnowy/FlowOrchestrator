using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.Testing.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace FlowOrchestrator.Testing;

/// <summary>
/// Running test host for a single flow type. Created by <see cref="FlowTestHostBuilder{TFlow}.BuildAsync"/>
/// and disposed by the test (preferably via <c>await using</c>).
/// </summary>
/// <typeparam name="TFlow">The flow under test.</typeparam>
public sealed class FlowTestHost<TFlow> : IAsyncDisposable where TFlow : class, IFlowDefinition, new()
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private readonly IHost _host;
    private readonly Internal.FrozenTimeProvider? _frozenTimeProvider;
    private bool _disposed;

    internal FlowTestHost(IHost host, Internal.FrozenTimeProvider? frozenTimeProvider)
    {
        _host = host;
        _frozenTimeProvider = frozenTimeProvider;
    }

    /// <summary>The host's root service provider — escape hatch for advanced assertions.</summary>
    public IServiceProvider Services => _host.Services;

    /// <summary>
    /// Starts a new run for the configured flow and waits for it to reach a terminal state
    /// (or for <paramref name="timeout"/> to elapse).
    /// </summary>
    /// <param name="triggerKey">Manifest trigger key (defaults to <c>"manual"</c>).</param>
    /// <param name="body">Trigger body — accessible via <c>@triggerBody()</c> expressions.</param>
    /// <param name="headers">Trigger headers — accessible via <c>@triggerHeaders()</c> expressions.</param>
    /// <param name="timeout">Maximum wall-clock time to wait. Defaults to 30 seconds.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <returns>A <see cref="FlowTestRunResult"/> snapshot at the time the wait ended.</returns>
    public Task<FlowTestRunResult> TriggerAsync(
        string triggerKey = "manual",
        object? body = null,
        IDictionary<string, string>? headers = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        TriggerInternalAsync(triggerKey, triggerType: "Manual", body, headers, timeout, cancellationToken);

    /// <summary>
    /// Convenience wrapper around <see cref="TriggerAsync"/> for webhook-typed triggers.
    /// Sends the trigger with type <c>"Webhook"</c> and trigger key <paramref name="slug"/>.
    /// </summary>
    /// <param name="slug">Manifest trigger key of the webhook trigger.</param>
    /// <param name="body">Trigger body — accessible via <c>@triggerBody()</c> expressions.</param>
    /// <param name="headers">
    /// Request headers. Like the dashboard webhook endpoint, credential and transport headers
    /// (<c>Authorization</c>, <c>Cookie</c>, <c>X-Webhook-Key</c>, … — see <see cref="TriggerHeaderPolicy"/>) are
    /// dropped, so <c>@triggerHeaders()</c> sees exactly what a production run would.
    /// </param>
    /// <param name="timeout">Maximum wall-clock time to wait. Defaults to 30 seconds.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <returns>A <see cref="FlowTestRunResult"/> snapshot at the time the wait ended.</returns>
    public Task<FlowTestRunResult> TriggerWebhookAsync(
        string slug,
        object? body = null,
        IDictionary<string, string>? headers = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        TriggerInternalAsync(slug, triggerType: "Webhook", body, WithoutExcludedHeaders(headers), timeout, cancellationToken);

    /// <summary>Starts a new run and returns at once, for a test that does something while the run is in flight.</summary>
    /// <param name="triggerKey">Manifest trigger key (defaults to <c>"manual"</c>).</param>
    /// <param name="body">Trigger body — accessible via <c>@triggerBody()</c> expressions.</param>
    /// <param name="headers">Trigger headers — accessible via <c>@triggerHeaders()</c> expressions.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <returns>The id of the run.</returns>
    public Task<Guid> StartRunAsync(
        string triggerKey = "manual",
        object? body = null,
        IDictionary<string, string>? headers = null,
        CancellationToken cancellationToken = default) =>
        StartRunInternalAsync(triggerKey, triggerType: "Manual", body, headers, cancellationToken);

    /// <summary>Waits until a step of a run has the given status, e.g. <see cref="StepStatus.Pending"/> for a <c>WaitForSignal</c> step.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="stepKey">Runtime key of the step.</param>
    /// <param name="status">The status to wait for.</param>
    /// <param name="timeout">Maximum wall-clock time to wait. Defaults to 30 seconds.</param>
    /// <returns>A task that completes once the step has the status.</returns>
    /// <exception cref="TimeoutException">The step did not get there in time; the message lists the steps of the run.</exception>
    public async Task WaitForStepAsync(Guid runId, string stepKey, StepStatus status, TimeSpan? timeout = null)
    {
        ThrowIfDisposed();
        await RunPoller.WaitForStepAsync(Services.GetRequiredService<IFlowRunStore>(), runId, stepKey, status, timeout ?? DefaultTimeout).ConfigureAwait(false);
    }

    /// <summary>Delivers a signal to a <c>WaitForSignal</c> step of a run.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="signalName">The name the step waits for.</param>
    /// <param name="payload">The payload, serialised to JSON; <see langword="null"/> for an empty object.</param>
    /// <returns>What became of the signal.</returns>
    public async Task<SignalDeliveryResult> SignalAsync(Guid runId, string signalName, object? payload = null)
    {
        ThrowIfDisposed();
        using var scope = Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IFlowSignalDispatcher>()
            .DispatchAsync(runId, signalName, payload is null ? "{}" : JsonSerializer.Serialize(payload), CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Deploys another version of the flow: stops this host, and starts one that registers <typeparamref name="TNext"/> over the same stores. What was queued is
    /// lost and sent again by startup recovery, as when a process with the in-memory runtime restarts.
    /// </summary>
    /// <typeparam name="TNext">The new version. Its <see cref="IFlowDefinition.Id"/> must be that of <typeparamref name="TFlow"/>.</typeparam>
    /// <param name="configure">Configures the new host. Nothing but the stores and a frozen clock is carried over, so register the handlers again. <see cref="FlowTestHostBuilder{TFlow}.WithSystemClock"/> moves that clock on.</param>
    /// <returns>The new host. Dispose both.</returns>
    /// <exception cref="InvalidOperationException">The two flows have different ids, or only the new host has a frozen clock.</exception>
    /// <remarks>
    /// This is how to test what a deploy does to runs that are in flight, with <see cref="FlowOrchestratorBuilder.UseManifestPinning"/> and without:
    /// <code>
    /// await using var before = await FlowTestHost.For&lt;OrderFlowV1&gt;().WithHandler&lt;Charge&gt;("Charge").BuildAsync();
    /// var runId = await before.StartRunAsync();
    /// await before.WaitForStepAsync(runId, "approve", StepStatus.Pending);
    /// await using var after = await before.DeployAsync&lt;OrderFlowV2&gt;(host => host.WithHandler&lt;Charge&gt;("Charge"));
    /// await after.SignalAsync(runId, "approved");
    /// var result = await after.WaitForRunAsync(runId, TimeSpan.FromSeconds(30));
    /// </code>
    /// </remarks>
    public async Task<FlowTestHost<TNext>> DeployAsync<TNext>(Action<FlowTestHostBuilder<TNext>>? configure = null) where TNext : class, IFlowDefinition, new()
    {
        ThrowIfDisposed();
        var (current, next) = (new TFlow().Id, new TNext().Id);
        if (current != next)
        {
            throw new InvalidOperationException(
                $"{typeof(TNext).Name} has the id {next}, and {typeof(TFlow).Name} has {current}. Two versions of one flow have the same id; with another one it is another flow.");
        }

        await _host.StopAsync().ConfigureAwait(false);
        var builder = new FlowTestHostBuilder<TNext>();
        configure?.Invoke(builder);
        return await builder.BuildOverAsync(Services, _frozenTimeProvider).ConfigureAwait(false);
    }

    /// <summary>
    /// Advances the frozen clock supplied via <see cref="FlowTestHostBuilder{TFlow}.WithSystemClock"/>
    /// by <paramref name="duration"/>. No-op if no frozen clock was configured.
    /// </summary>
    public Task FastForwardAsync(TimeSpan duration)
    {
        ThrowIfDisposed();
        _frozenTimeProvider?.Advance(duration);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Polls the run store for an existing run and returns when it reaches a terminal status
    /// or <paramref name="timeout"/> elapses. Useful for waiting on cron-triggered runs.
    /// </summary>
    public Task<FlowTestRunResult> WaitForRunAsync(Guid runId, TimeSpan timeout)
    {
        ThrowIfDisposed();
        var runStore = Services.GetRequiredService<IFlowRunStore>();
        return RunPoller.WaitForTerminalAsync(runStore, runId, timeout, CancellationToken.None);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        // Best-effort shutdown: catch every step so disposal always completes —
        // partner libraries may dispose CTSs idempotently or otherwise.
        try
        {
            if (_host is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                _host.Dispose();
            }
        }
        catch (Exception ex) when (ex is not null)
        {
            // Dispose path: prefer completion over surfacing teardown errors in tests.
        }
    }

    private async Task<FlowTestRunResult> TriggerInternalAsync(
        string triggerKey,
        string triggerType,
        object? body,
        IDictionary<string, string>? headers,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        var runId = await StartRunInternalAsync(triggerKey, triggerType, body, headers, cancellationToken).ConfigureAwait(false);
        return await RunPoller
            .WaitForTerminalAsync(Services.GetRequiredService<IFlowRunStore>(), runId, timeout ?? DefaultTimeout, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<Guid> StartRunInternalAsync(
        string triggerKey,
        string triggerType,
        object? body,
        IDictionary<string, string>? headers,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();

        using var scope = Services.CreateScope();
        var sp = scope.ServiceProvider;

        var orchestrator = sp.GetRequiredService<IFlowOrchestrator>();
        var flow = sp.GetServices<IFlowDefinition>().OfType<TFlow>().FirstOrDefault()
            ?? throw new InvalidOperationException(
                $"Flow {typeof(TFlow).Name} is not registered. Ensure AddFlow<{typeof(TFlow).Name}>() ran in the host configuration.");

        IReadOnlyDictionary<string, string>? triggerHeaders = headers is null
            ? null
            : new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);

        var triggerContext = new TriggerContext
        {
            Flow = flow,
            Trigger = new Trigger(triggerKey, triggerType, body, triggerHeaders),
            RunId = Guid.Empty,
            TriggerData = body,
            TriggerHeaders = triggerHeaders
        };

        await orchestrator.TriggerAsync(triggerContext, cancellationToken).ConfigureAwait(false);

        return triggerContext.RunId;
    }

    /// <summary>Drops the headers an HTTP trigger never captures (<see cref="TriggerHeaderPolicy"/>).</summary>
    private static IDictionary<string, string>? WithoutExcludedHeaders(IDictionary<string, string>? headers)
    {
        if (headers is null)
        {
            return null;
        }

        var kept = new Dictionary<string, string>(headers.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers)
        {
            if (!TriggerHeaderPolicy.IsExcluded(name))
            {
                kept[name] = value;
            }
        }

        return kept;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(FlowTestHost<TFlow>));
    }
}
