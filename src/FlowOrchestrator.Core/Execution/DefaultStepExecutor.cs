using System.Collections.Frozen;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Expressions;
using FlowOrchestrator.Core.Storage;

namespace FlowOrchestrator.Core.Execution;

/// <summary>
/// Default implementation of <see cref="IStepExecutor"/> that resolves the matching
/// <see cref="IStepHandlerMetadata"/> by type name, evaluates <c>@triggerBody()</c>,
/// <c>@triggerHeaders()</c>, and <c>@steps()</c> input expressions in a single
/// <see cref="InputResolutionPipeline"/> walk,
/// injects the enclosing ForEach iteration context via <see cref="LoopScopeInputs"/>,
/// and delegates execution to the registered handler.
/// </summary>
internal sealed class DefaultStepExecutor : IStepExecutor, IStepHandlerLookup
{
    private readonly FrozenDictionary<string, IStepHandlerMetadata> _handlersByType;
    private readonly IServiceProvider _serviceProvider;
    private readonly IOutputsRepository _outputsRepository;
    private readonly IFlowRunStore _runStore;

    /// <summary>
    /// Constructs the executor with the registered step handler metadata, service provider,
    /// outputs repository, and run store.
    /// </summary>
    /// <param name="handlerMetadata">
    /// Every registered handler. Indexed by step type once here rather than scanned per execution:
    /// the lookup used to be a <c>FirstOrDefault</c> with a closure, i.e. O(registered handlers)
    /// plus an allocation on every step the engine runs. The registry is fixed for the lifetime of
    /// the executor, which is exactly the case <see cref="FrozenDictionary{TKey, TValue}"/> exists
    /// for — build once, read forever, faster reads than <see cref="Dictionary{TKey, TValue}"/>.
    /// </param>
    /// <param name="serviceProvider">Used to resolve the handler instance for the matched type.</param>
    /// <param name="outputsRepository">Persists resolved step inputs and outputs.</param>
    /// <param name="runStore">Run/step bookkeeping.</param>
    /// <remarks>
    /// Duplicate registrations for the same type keep the FIRST entry, matching the previous
    /// <c>FirstOrDefault</c> behaviour. Matching stays ordinal case-insensitive.
    /// </remarks>
    public DefaultStepExecutor(
        IEnumerable<IStepHandlerMetadata> handlerMetadata,
        IServiceProvider serviceProvider,
        IOutputsRepository outputsRepository,
        IFlowRunStore runStore)
    {
        // Runs once per executor at construction, so the LINQ filter costs nothing at steady state
        // and keeps the loop body to the single thing it does.
        var byType = new Dictionary<string, IStepHandlerMetadata>(StringComparer.OrdinalIgnoreCase);
        foreach (var handler in handlerMetadata.Where(h => h.Type is not null))
        {
            byType.TryAdd(handler.Type!, handler);
        }

        _handlersByType = byType.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        _serviceProvider = serviceProvider;
        _outputsRepository = outputsRepository;
        _runStore = runStore;
    }

    /// <summary>Waits before a storage call is repeated; a test does not wait.</summary>
    internal Func<TimeSpan, Task> Pause { get; init; } = Task.Delay;

    /// <inheritdoc/>
    public bool HasHandler(string stepType) => _handlersByType.ContainsKey(stepType);

    /// <summary>
    /// Resolves inputs (trigger and step-output expressions), saves them to the output store,
    /// then invokes the handler registered for <paramref name="step"/>'s type.
    /// Returns <see cref="StepStatus.Skipped"/> if the step metadata cannot be found, and <see cref="StepStatus.Failed"/> if no handler is registered for its type.
    /// </summary>
    /// <exception cref="StepNotRunException">The storage failed for the moment, and the step has done nothing yet.</exception>
    /// <param name="context">The execution context for the current run.</param>
    /// <param name="flow">The flow definition that owns this step.</param>
    /// <param name="step">The step instance with pre-resolved inputs.</param>
    public async ValueTask<IStepResult> ExecuteAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step)
    {
        var metadata = flow.Manifest.Steps.FindStep(step.Key);
        if (metadata is null)
        {
            return new StepResult
            {
                Key = step.Key,
                Status = StepStatus.Skipped,
                FailedReason = "Step metadata not found."
            };
        }

        var inputs = step.Inputs;
        try
        {
            await ResolveInputsAsync(context, flow, step, metadata).ConfigureAwait(false);
        }
        catch (Exception ex) when (StorageOutage.IsTransient(ex))
        {
            var away = await StorageRetry.RepeatAsync(
                () =>
                {
                    // From the start: a value that has been resolved is data, and must not be read as an expression.
                    step.Inputs = inputs;
                    return ResolveInputsAsync(context, flow, step, metadata);
                },
                () => _outputsRepository.GetStepOutputAsync(context.RunId, StorageRetry.ProbeKey),
                Pause).ConfigureAwait(false);
            if (away is not null)
            {
                throw new StepNotRunException(away);
            }
        }

        _handlersByType.TryGetValue(metadata.Type, out var handler);
        if (handler is null)
        {
            return new StepResult
            {
                Key = step.Key,
                // Not skipped: the work was not done, and once the handler is there the step can be retried.
                Status = StepStatus.Failed,
                FailedReason = $"No handler registered for type '{metadata.Type}'. Register it with AddStepHandler<T>(\"{metadata.Type}\") on every host that runs steps, then retry the step."
            };
        }

        try
        {
            return await handler.ExecuteAsync(_serviceProvider, context, flow, step).ConfigureAwait(false);
        }
        catch (Exception ex) when (handler is StepHandlerMetadata<WaitForSignalHandler> && StorageOutage.IsTransient(ex))
        {
            // Only reads its waiter, or registers it, which it does not do twice. A handler of the user may have done anything before its own database failed.
            throw new StepNotRunException(ex);
        }
    }

    /// <summary>Evaluates the input expressions, adds what the step gets from the loop around it, and stores the result.</summary>
    private async ValueTask ResolveInputsAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step, StepMetadata metadata)
    {
        // Resolve @triggerBody(), @triggerHeaders() and @steps('key').output|status|error in ONE
        // walk. Each leaf is classified once from the manifest's own text; a substituted value is
        // data and is never scanned again — neither a trigger value that reads like @steps(), nor a
        // step output that reads like @triggerBody(), nor (via metadata.Inputs) an already-resolved
        // value carried into a later attempt by the Pending re-poll path. O(input leaves).
        // step.Key is the runtime key, so the resolver can rewrite a bare sibling reference
        // (e.g. @steps('wait_signal')) to the current loop scope when this step runs inside a ForEach.
        var resolver = new StepOutputResolver(_outputsRepository, _runStore, context.RunId, flow.Manifest.Steps, step.Key);
        step.Inputs = await InputResolutionPipeline.ResolveAsync(
                step.Inputs,
                metadata.Inputs,
                context.TriggerData,
                context.TriggerHeaders,
                resolver)
            .ConfigureAwait(false);

        // Inject the enclosing ForEach iteration context. Only the loop's ENTRY children
        // get __loopItem / __loopIndex baked in at fan-out; every other loop child is dispatched
        // from the loop's template metadata by the DAG continuation, signal resume, retry, or crash
        // recovery, and would otherwise see both keys missing. Deliberately runs AFTER expression
        // resolution so a loop item that happens to be a string starting with '@' is never
        // mistaken for an expression.
        // The key is parsed once and the resolved scope drives both the input injection and
        // IStepInstance.Index, which documents itself as the iteration index of the enclosing
        // scope but which no dispatch site ever assigned — every iteration read 0.
        if (LoopScopeInputs.TryResolveScope(step.Key, flow.Manifest.Steps, out var scope))
        {
            step.Inputs = LoopScopeInputs.Apply(
                step.Inputs,
                scope,
                context.TriggerData,
                context.TriggerHeaders);

            step.Index = scope.Index;
        }

        await _outputsRepository.SaveStepInputAsync(context, flow, step).ConfigureAwait(false);
    }
}
