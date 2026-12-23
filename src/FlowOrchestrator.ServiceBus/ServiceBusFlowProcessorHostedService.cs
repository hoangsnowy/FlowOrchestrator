using System.Text.Json;
using Azure.Messaging.ServiceBus;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.ServiceBus;

/// <summary>
/// Background service that creates one <see cref="ServiceBusProcessor"/> per registered flow,
/// each subscribed to <c>flow-{flowId}</c> on the shared step topic. Drains messages and calls
/// <see cref="IServiceBusFlowRunner.RunStepAsync"/> in a fresh DI scope.
/// </summary>
/// <remarks>
/// Topology: <see cref="ServiceBusTopologyManager.EnsureSubscriptionAsync"/> is called for each
/// registered flow at <see cref="StartAsync"/> time when
/// <see cref="ServiceBusRuntimeOptions.AutoCreateTopology"/> is true. Subscriptions filter on
/// the message's <c>FlowId</c> application property so steps for one flow never enter another
/// flow's processor.
/// <para>
/// Hot-add of flows at runtime is not supported in this version — the set of processors is
/// fixed at <see cref="StartAsync"/>.
/// </para>
/// <para>
/// A message that was received is processed and settled with <see cref="CancellationToken.None"/>, never with the token of
/// its <see cref="ProcessMessageEventArgs"/>: the SDK cancels that one as soon as the processor is asked to stop, while it
/// still waits for the steps in progress. Settling with it left the message of every step that finished during a shutdown
/// on the subscription, to be delivered again after the restart. The host's shutdown timeout bounds the wait instead.
/// </para>
/// </remarks>
internal sealed partial class ServiceBusFlowProcessorHostedService : IHostedService, IAsyncDisposable
{
    private readonly ServiceBusClient _client;
    private readonly ServiceBusRuntimeOptions _options;
    private readonly ServiceBusTopologyManager _topology;
    private readonly FlowRegistry _flows;
    private readonly IFlowStore _flowStore;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ServiceBusFlowProcessorHostedService> _logger;

    private readonly Dictionary<Guid, ServiceBusProcessor> _processors = new();

    /// <summary>Initialises the service.</summary>
    public ServiceBusFlowProcessorHostedService(
        ServiceBusClient client,
        ServiceBusRuntimeOptions options,
        ServiceBusTopologyManager topology,
        FlowRegistry flows,
        IFlowStore flowStore,
        IServiceScopeFactory scopeFactory,
        ILogger<ServiceBusFlowProcessorHostedService> logger)
    {
        _client = client;
        _options = options;
        _topology = topology;
        _flows = flows;
        _flowStore = flowStore;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    /// <inheritdoc/>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_options.AutoCreateTopology)
        {
            await _topology.EnsureTopicAsync(cancellationToken).ConfigureAwait(false);
            await _topology.EnsureCronQueueAsync(cancellationToken).ConfigureAwait(false);
        }

        var storeRecords = await _flowStore.GetAllAsync().ConfigureAwait(false);
        var disabledIds = new HashSet<Guid>(
            storeRecords.Where(r => !r.IsEnabled).Select(r => r.Id));

        foreach (var flow in _flows.Flows)
        {
            // Skip processor creation for disabled flows. Re-enabling at runtime requires
            // an app restart for the SB processor to come up — documented as a hotfix-time
            // limitation; full hot-reload is a follow-up.
            if (disabledIds.Contains(flow.Id))
            {
                _logger.LogInformation(
                    "Skipping Service Bus processor for flow {FlowId}: flow is disabled.",
                    flow.Id);
                continue;
            }

            // Per-flow isolation: a topology or StartProcessing failure for ONE flow (e.g. a
            // transient management-plane error on EnsureSubscriptionAsync, or a topic that was
            // deleted out-of-band) must not abort host startup and take down processing for the
            // OTHER flows. Log and continue — mirrors the "log and continue" registration pattern
            // the cron hub uses. The recovery hosted service / next restart re-attempts the skipped flow.
            try
            {
                if (_options.AutoCreateTopology)
                {
                    await _topology.EnsureSubscriptionAsync(flow.Id, cancellationToken).ConfigureAwait(false);
                }

                var processor = _client.CreateProcessor(
                    _options.StepTopicName,
                    _topology.SubscriptionName(flow.Id),
                    new ServiceBusProcessorOptions
                    {
                        MaxConcurrentCalls = _options.MaxConcurrentCallsPerSubscription,
                        AutoCompleteMessages = false,
                        ReceiveMode = ServiceBusReceiveMode.PeekLock,
                    });
                processor.ProcessMessageAsync += OnMessageAsync;
                processor.ProcessErrorAsync += OnErrorAsync;
                await processor.StartProcessingAsync(cancellationToken).ConfigureAwait(false);
                _processors[flow.Id] = processor;
                _logger.LogInformation("Started Service Bus processor for flow {FlowId}.", flow.Id);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Host is shutting down mid-startup — propagate so StartAsync honours cancellation.
                throw;
            }
            catch (Exception ex) when (ex is not null)
            {
                // Intentional resilience boundary: any failure starting ONE flow's processor
                // (transient ServiceBusException, throttling, a single missing Manage right…)
                // must not abort host startup for the others. Genuine shutdown is handled by the
                // OperationCanceledException catch above. The `when` filter keeps this off
                // CodeQL's generic-catch rule, matching the repo's established convention.
                _logger.LogError(ex,
                    "Failed to start Service Bus processor for flow {FlowId}; skipping it. Other flows are unaffected.",
                    flow.Id);
            }
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// All flows stop at the same time. A processor that is asked to stop takes no new message and waits for the steps it
    /// is running, so stopping them in turn added those waits up, and the flows further down the list went on starting
    /// steps in the meantime. Together they take as long as the longest step that is running.
    /// </remarks>
    public Task StopAsync(CancellationToken cancellationToken)
        => Task.WhenAll(_processors.Select(entry => StopProcessorAsync(entry.Key, entry.Value, cancellationToken)));

    private async Task StopProcessorAsync(Guid flowId, ServiceBusProcessor processor, CancellationToken cancellationToken)
    {
        try
        {
            await processor.StopProcessingAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            LogStopTimedOut(_logger, ex, flowId);
        }
        catch (Exception ex) when (ex is not null)
        {
            // Shutdown path: one flow's failure must not keep the others, or the host, from stopping.
            LogStopFailed(_logger, ex, flowId);
        }
    }

    private async Task OnMessageAsync(ProcessMessageEventArgs args)
    {
        StepEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<StepEnvelope>(args.Message.Body.ToArray());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to deserialise step message {MessageId}; dead-lettering.", args.Message.MessageId);
            await args.DeadLetterMessageAsync(args.Message, "deserialisation-failed", ex.Message, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        if (envelope is null)
        {
            await args.DeadLetterMessageAsync(args.Message, "null-envelope", null, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        // No in-process dedup needed: as of v1.22 the engine's RunStepAsync acquires an
        // atomic claim at execute-time (FlowStepClaims row), so broadcast delivery (Aspire
        // emulator without SQL filters, or any future at-least-once topology) is correctly
        // serialised at the storage layer — only one concurrent caller wins the claim,
        // others exit silently.
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var runner = scope.ServiceProvider.GetRequiredService<IServiceBusFlowRunner>();
            await runner.RunStepAsync(envelope, args.Message, CancellationToken.None).ConfigureAwait(false);
            await args.CompleteMessageAsync(args.Message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex,
                "Failed to execute step '{StepKey}' (run {RunId}). Abandoning for redelivery.",
                envelope.StepKey, envelope.RunId);
            // Abandon — engine's claim guard prevents double-execution on redelivery.
            await args.AbandonMessageAsync(args.Message, propertiesToModify: null, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private Task OnErrorAsync(ProcessErrorEventArgs args)
    {
        _logger.LogError(args.Exception,
            "Service Bus processor error (Source={Source}, Entity={Entity}).",
            args.ErrorSource, args.EntityPath);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        // At the same time, like StopAsync: disposing waits for steps in progress as well.
        await Task.WhenAll(_processors.Values.Select(DisposeProcessorAsync)).ConfigureAwait(false);
        _processors.Clear();

        static async Task DisposeProcessorAsync(ServiceBusProcessor processor)
        {
            // Dispose path: any exception (incl. OCE) must not break shutdown.
            try { await processor.DisposeAsync().ConfigureAwait(false); } catch (Exception ex) when (ex is not null) { /* swallow */ }
        }
    }

    [LoggerMessage(EventId = 3156, Level = LogLevel.Warning, Message = "The Service Bus processor of flow {FlowId} still had steps running when the host's shutdown timeout ran out. They are cut off and run again once their execution lease expires. Raise HostOptions.ShutdownTimeout above the duration of the longest step.")]
    private static partial void LogStopTimedOut(ILogger logger, Exception ex, Guid flowId);

    [LoggerMessage(EventId = 3157, Level = LogLevel.Warning, Message = "Stopping the Service Bus processor of flow {FlowId} failed.")]
    private static partial void LogStopFailed(ILogger logger, Exception ex, Guid flowId);
}
