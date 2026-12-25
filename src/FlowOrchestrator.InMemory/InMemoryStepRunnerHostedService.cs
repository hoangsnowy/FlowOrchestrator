using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.InMemory;

/// <summary>
/// Background service that drains the in-process step channel and executes each step
/// by calling <see cref="IFlowOrchestrator.RunStepAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// This service is the in-memory equivalent of a Hangfire worker thread.
/// Steps dispatched by <see cref="InMemoryStepDispatcher"/> are consumed here one at a time.
/// For parallelism, configure the channel with a bounded capacity and increase
/// the degree of parallelism via the <see cref="MaxConcurrency"/> property (default: 1).
/// </para>
/// <para>
/// On shutdown the service stops taking new steps, signals the stopping token to the steps already
/// running (as Hangfire signals its shutdown token to running jobs), and then waits for them to return
/// before <see cref="BackgroundService.ExecuteTask"/> completes — so their final status writes, claim
/// releases and reschedules finish before the host disposes the services they use. The wait is bounded by
/// the host's shutdown timeout (<c>HostOptions.ShutdownTimeout</c>), after which the host stops waiting.
/// </para>
/// <para>
/// A message whose handling throws is delivered again, as Hangfire and Service Bus do: a step is lost otherwise when the store of the runs is away for a moment. A
/// handler that throws does not come here, the engine records its step as failed.
/// </para>
/// </remarks>
internal sealed partial class InMemoryStepRunnerHostedService : BackgroundService
{
    private readonly ChannelReader<InMemoryStepEnvelope> _reader;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<InMemoryStepRunnerHostedService> _logger;
    private readonly ChannelWriter<InMemoryStepEnvelope>? _writer;

    // Steps started and not yet returned. Keyed by the step's task and removed by its own continuation, so
    // the map holds at most MaxConcurrency entries: O(1) bookkeeping per step.
    private readonly ConcurrentDictionary<Task, byte> _inFlight = new();
    private SemaphoreSlim? _semaphore;

    /// <summary>How often a message is delivered before it is given up; as many times as Hangfire does by default.</summary>
    internal const int MaxDeliveries = 11;

    // Set for good once a message was given up. From then on the engine must not take a late message of a step for one that another message makes
    // superfluous: messages carry no id any more.
    private volatile bool _anyLost;

    /// <summary>Maximum number of steps processed concurrently. Default is 1 (sequential).</summary>
    public int MaxConcurrency { get; init; } = 1;

    /// <summary>The wait before a failed message is delivered again: 1, 2, 4, 8 and 16 seconds, then 30. A test shortens it.</summary>
    internal Func<int, TimeSpan> RedeliveryDelay { get; init; } = static deliveries => TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(deliveries - 1, 5)));

    /// <summary>Initialises the service with required dependencies.</summary>
    public InMemoryStepRunnerHostedService(
        ChannelReader<InMemoryStepEnvelope> reader,
        IServiceScopeFactory scopeFactory,
        ILogger<InMemoryStepRunnerHostedService> logger,
        ChannelWriter<InMemoryStepEnvelope>? writer = null)
    {
        _writer = writer;
        _reader = reader;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    /// <inheritdoc/>
    public override void Dispose()
    {
        _semaphore?.Dispose();
        base.Dispose();
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _semaphore = new SemaphoreSlim(MaxConcurrency, MaxConcurrency);
        var semaphore = _semaphore;

        try
        {
            await foreach (var envelope in _reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                await semaphore.WaitAsync(stoppingToken).ConfigureAwait(false);

                // Run each step in a separate scope so scoped services (e.g. IExecutionContextAccessor) are isolated.
                var running = Task.Run(() => RunEnvelopeAsync(envelope, semaphore, stoppingToken), stoppingToken);
                _inFlight.TryAdd(running, 0);

                // Registered after the add, so a step that has already returned is removed straight away.
                _ = running.ContinueWith(
                    static (task, state) => ((ConcurrentDictionary<Task, byte>)state!).TryRemove(task, out _),
                    _inFlight,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        finally
        {
            await DrainInFlightAsync().ConfigureAwait(false);
        }
    }

    private async Task RunEnvelopeAsync(InMemoryStepEnvelope envelope, SemaphoreSlim semaphore, CancellationToken stoppingToken)
    {
        // Re-establish the parent trace context captured at dispatch time so the
        // step's flow.step span becomes a child of the original caller's trace,
        // not an orphan root. Mirrors TraceContextHangfireFilter for the InMemory runtime.
        using var wrapperActivity = envelope.ParentTraceContext is { } parentCtx
            ? FlowOrchestratorTelemetry.SharedActivitySource.StartActivity(
                "flow.runtime.execute",
                ActivityKind.Consumer,
                parentCtx)
            : null;
        wrapperActivity?.SetTag("messaging.system", "in_memory_channel");
        wrapperActivity?.SetTag("messaging.operation", "process");
        wrapperActivity?.SetTag("messaging.message.id", envelope.EnvelopeId);

        // The engine takes its marks out of the inputs of the step it is handed.
        var again = envelope with { Step = CopyOf(envelope.Step), Deliveries = envelope.Deliveries + 1 };
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var engine = scope.ServiceProvider.GetRequiredService<IFlowOrchestrator>();
            await engine.RunStepAsync(ContextOf(envelope), envelope.Flow, envelope.Step, stoppingToken)
                        .ConfigureAwait(false);
        }
        // A cancellation that the host did not ask for is a client that timed out.
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            if (_writer is null || again.Deliveries >= MaxDeliveries)
            {
                _anyLost = true;
                LogStepFailed(_logger, ex, envelope.Step.Key, envelope.Context.RunId);
            }
            else
            {
                var delay = RedeliveryDelay(again.Deliveries);
                LogStepRedelivered(_logger, ex, envelope.Step.Key, envelope.Context.RunId, delay);
                _ = RedeliverAsync(again, delay, stoppingToken);
            }
        }
        finally
        {
            semaphore.Release();
        }
    }

    /// <summary>Puts a message into the channel again after a while. When the host stops first, startup recovery sends the step.</summary>
    private async Task RedeliverAsync(InMemoryStepEnvelope envelope, TimeSpan delay, CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
            await _writer!.WriteAsync(envelope, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException)
        {
            // The host is stopping.
        }
    }

    private static IStepInstance CopyOf(IStepInstance step) => step is StepInstance instance
        ? new StepInstance(instance.Key, instance.Type)
        {
            RunId = instance.RunId,
            PrincipalId = instance.PrincipalId,
            TriggerData = instance.TriggerData,
            TriggerHeaders = instance.TriggerHeaders,
            JobId = instance.JobId,
            ScheduledTime = instance.ScheduledTime,
            Inputs = new Dictionary<string, object?>(instance.Inputs),
            Index = instance.Index,
        }
        : step;

    /// <summary>
    /// The envelope's context with the envelope's id as job id, by which the engine tells a late message from the one that
    /// executed the step. A copy: the steps a continuation dispatches share one context. Entry steps are sent with the trigger's
    /// context, and a handler can ask it which trigger fired.
    /// </summary>
    private IExecutionContext ContextOf(InMemoryStepEnvelope envelope)
    {
        var jobId = _anyLost ? null : envelope.EnvelopeId;
        var context = envelope.Context;
        return context is ITriggerContext trigger
            ? new TriggerContext
            {
                RunId = context.RunId,
                PrincipalId = context.PrincipalId,
                TriggerData = context.TriggerData,
                TriggerHeaders = context.TriggerHeaders,
                Flow = trigger.Flow,
                Trigger = trigger.Trigger,
                SourceRunId = trigger.SourceRunId,
                JobId = jobId,
            }
            : new Core.Execution.ExecutionContext
            {
                RunId = context.RunId,
                PrincipalId = context.PrincipalId,
                TriggerData = context.TriggerData,
                TriggerHeaders = context.TriggerHeaders,
                JobId = jobId,
            };
    }

    /// <summary>
    /// Waits for every step still running to return. Runs once the channel loop has ended (shutdown); the
    /// host's shutdown timeout bounds how long <c>StopAsync</c> waits on it.
    /// </summary>
    private async Task DrainInFlightAsync()
    {
        if (_inFlight.IsEmpty)
        {
            return;
        }

        var running = _inFlight.Keys.ToArray();
        LogDrainingInFlightSteps(_logger, running.Length);
        try
        {
            await Task.WhenAll(running).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // A step that honoured the stopping token — expected on shutdown.
        }
    }

    [LoggerMessage(EventId = 3132, Level = LogLevel.Warning, Message = "Step '{StepKey}' of run {RunId} could not be handled. It is delivered again in {Delay}.")]
    private static partial void LogStepRedelivered(ILogger logger, Exception ex, string stepKey, Guid runId, TimeSpan delay);

    [LoggerMessage(EventId = 3130, Level = LogLevel.Error, Message = "Step '{StepKey}' of run {RunId} could not be handled, however often it was delivered. It is given up until the host starts again.")]
    private static partial void LogStepFailed(ILogger logger, Exception ex, string stepKey, Guid runId);

    [LoggerMessage(EventId = 3131, Level = LogLevel.Information, Message = "In-memory step runner stopping: waiting for {Count} in-flight step(s) to return.")]
    private static partial void LogDrainingInFlightSteps(ILogger logger, int count);
}
