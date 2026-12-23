using System.Collections.Concurrent;
using System.Reflection;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Hosting;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using CoreExecutionContext = FlowOrchestrator.Core.Execution.ExecutionContext;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// Seeded, single-threaded interleaving explorer for the engine: every store call, dispatch and handler is a yield
/// point, and a seeded random picks which of the suspended workers continues. One seed is one interleaving, so a
/// failure is replayed exactly by running its seed again.
/// </summary>
/// <remarks>
/// Several replicas, each an engine holding its own manifest version, share one in-memory store and one durable
/// queue. Nothing sleeps and nothing runs on another thread.
/// </remarks>
internal sealed class InterleavingSim
{
    private readonly Random _random;
    private readonly List<TaskCompletionSource> _suspended = [];
    private readonly List<Task> _tasks = [];
    private readonly List<IStepInstance> _queue = [];
    private readonly Dictionary<int, (FlowOrchestratorEngine Engine, IFlowDefinition Flow)> _replicas = [];
    private readonly Dictionary<string, int> _attempts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _executing = new(StringComparer.Ordinal);
    private readonly IFlowRunStore _runStore;
    private readonly IFlowRunRuntimeStore _runtimeStore;
    private readonly IFlowRunControlStore _controlStore;
    private readonly IOutputsRepository _outputs;
    private readonly IStepDispatcher _dispatcher;
    private readonly bool _yield;
    private int _busyWorkers;

    /// <summary>Creates the shared stores and queue.</summary>
    /// <param name="seed">Seed of the interleaving.</param>
    /// <param name="yieldInStores">Whether store calls are yield points; off for deterministic single-step tests.</param>
    public InterleavingSim(int seed, bool yieldInStores = true)
    {
        _random = new Random(seed);
        _yield = yieldInStores;
        _runStore = YieldingProxy.Wrap<IFlowRunStore>(Store, this);
        _runtimeStore = YieldingProxy.Wrap<IFlowRunRuntimeStore>(Store, this);
        _controlStore = YieldingProxy.Wrap<IFlowRunControlStore>(Store, this);
        _outputs = YieldingProxy.Wrap<IOutputsRepository>(new InMemoryOutputsRepository(), this);
        _dispatcher = new QueueDispatcher(this);
    }

    /// <summary>The undecorated run, runtime and control store.</summary>
    public InMemoryFlowRunStore Store { get; } = new();

    /// <summary>Flow store the replicas sync their manifest to.</summary>
    public InMemoryFlowStore FlowStore { get; } = new();

    /// <summary>Calls per store method.</summary>
    public ConcurrentDictionary<string, long> Calls { get; } = new(StringComparer.Ordinal);

    /// <summary>Status rows returned per store method.</summary>
    public ConcurrentDictionary<string, long> Rows { get; } = new(StringComparer.Ordinal);

    /// <summary>Every handler invocation in order.</summary>
    public List<(int Replica, string Key)> Executions { get; } = [];

    /// <summary>Every dispatch in order.</summary>
    public List<string> Dispatches { get; } = [];

    /// <summary>When set, every store call with its worker, arguments and answer.</summary>
    public List<string>? Trace { get; set; }

    /// <summary>The worker whose code runs now, for <see cref="Trace"/>.</summary>
    internal static readonly AsyncLocal<string?> Worker = new();

    /// <summary>Violations noticed while running.</summary>
    public List<string> Violations { get; } = [];

    /// <summary>Decides the outcome of a <c>Work</c> step from its key and 1-based execution number.</summary>
    public Func<string, int, StepStatus> Outcome { get; set; } = static (_, _) => StepStatus.Succeeded;

    /// <summary>Delay a succeeding step asks for, by key.</summary>
    public Func<string, TimeSpan?> DelayAfter { get; set; } = static _ => null;

    /// <summary>Every dispatch with the delay it was given.</summary>
    public List<(string Key, TimeSpan? Delay)> Delays { get; } = [];

    /// <summary>Called after each scheduler step with the queued and executing keys.</summary>
    public Action<InterleavingSim>? Observe { get; set; }

    /// <summary>Keys queued or executing right now.</summary>
    public IEnumerable<string> ActiveKeys => _queue.Select(static s => s.Key).Concat(_executing);

    /// <summary>Keys queued right now, in queue order.</summary>
    public IReadOnlyList<string> QueuedKeys => _queue.ConvertAll(static s => s.Key);

    /// <summary>Whether a worker or an operation is still suspended.</summary>
    public bool HasSuspended => _suspended.Count > 0;

    /// <summary>The seeded random, for the test's own choices.</summary>
    public Random Random => _random;

    /// <summary>Starts a replica: syncs its manifest and, when asked, runs startup recovery as one more concurrent operation.</summary>
    public async Task StartReplicaAsync(int replica, IFlowDefinition flow, bool recover)
    {
        var registry = new FlowRegistry([flow]);
        _replicas[replica] = (CreateEngine(replica, registry), flow);
        var sync = new FlowSyncHostedService(
            registry, FlowStore, Substitute.For<IRecurringTriggerSync>(), new FlowGraphPlanner(), NullLogger<FlowSyncHostedService>.Instance);
        await sync.StartAsync(CancellationToken.None);
        if (recover)
        {
            Start(() => new FlowRunRecoveryHostedService(
                _runStore, [_runtimeStore], registry, new FlowGraphPlanner(), _dispatcher, _outputs,
                NullLogger<FlowRunRecoveryHostedService>.Instance).StartAsync(CancellationToken.None));
        }
    }

    /// <summary>Stops a replica: it takes no new step. Steps it is executing finish.</summary>
    public void StopReplica(int replica) => _replicas.Remove(replica);

    /// <summary>Triggers a run and drives the trigger alone to its end.</summary>
    public Guid Trigger(int replica)
    {
        var ctx = new TriggerContext { RunId = Guid.NewGuid(), Flow = _replicas[replica].Flow, Trigger = new Trigger("manual", "Manual", new { order = 1 }) };
        Start(() => _replicas[replica].Engine.TriggerAsync(ctx).AsTask());
        while (_suspended.Count > 0)
        {
            ResumeAt(_random.Next(_suspended.Count));
        }

        return ctx.RunId;
    }

    /// <summary>Starts an operator action (retry, cancel) as one more concurrent operation.</summary>
    public void Start(Func<Task> operation)
    {
        var task = operation();
        _tasks.Add(task);
    }

    /// <summary>Starts a retry of a failed step.</summary>
    public void Retry(int replica, Guid runId, string stepKey)
        => Start(() => _replicas[replica].Engine.RetryStepAsync(_replicas[replica].Flow.Id, runId, stepKey).AsTask());

    /// <summary>Starts one pass of the periodic timeout and cancel sweep.</summary>
    public void Sweep(int replica) => Start(() => _replicas[replica].Engine.EnforceDueTimeoutsAsync(CancellationToken.None));

    /// <summary>Runs one queued step to its end, alone.</summary>
    public void RunAlone(int replica, string key)
    {
        var index = _queue.FindIndex(s => s.Key == key);
        Assert.True(index >= 0, $"'{key}' is not queued: [{string.Join(", ", QueuedKeys)}]");
        RunIndexAlone(replica, index);
    }

    /// <summary>Runs the queued step at <paramref name="index"/> to its end, alone.</summary>
    public void RunIndexAlone(int replica, int index)
    {
        Execute(replica, index);
        while (_suspended.Count > 0)
        {
            ResumeAt(0);
        }

        Observe?.Invoke(this);
    }

    /// <summary>
    /// Takes one random scheduler step: starts a queued step on a free worker or resumes one suspended worker.
    /// Returns <see langword="false"/> when nothing is queued and nothing is suspended.
    /// </summary>
    /// <param name="workers">Maximum number of steps in progress.</param>
    /// <param name="fifo">Take the oldest queued step instead of a random one.</param>
    public bool Step(int workers, bool fifo = false)
    {
        var canStart = _queue.Count > 0 && _busyWorkers < workers && _replicas.Count > 0;
        if (!canStart && _suspended.Count == 0)
        {
            return false;
        }

        if (canStart && (_suspended.Count == 0 || _random.Next(_suspended.Count + 1) == 0))
        {
            var replica = _replicas.Keys.ElementAt(_random.Next(_replicas.Count));
            Execute(replica, fifo ? 0 : _random.Next(_queue.Count));
        }
        else
        {
            ResumeAt(_random.Next(_suspended.Count));
        }

        Observe?.Invoke(this);
        return true;
    }

    /// <summary>Runs until nothing is left to do, or reports a violation after <paramref name="budget"/> steps.</summary>
    public void Drain(int workers, int budget = 200_000, bool fifo = false)
    {
        while (Step(workers, fifo))
        {
            if (--budget == 0)
            {
                Violations.Add($"no quiescence; queued [{string.Join(", ", QueuedKeys.Take(10))}]");
                return;
            }
        }

        foreach (var task in _tasks)
        {
            if (!task.IsCompletedSuccessfully)
            {
                Violations.Add($"operation {task.Status}: {task.Exception?.GetBaseException()}");
            }
        }
    }

    /// <summary>The run's status.</summary>
    public string RunStatus(Guid runId) => Store.GetRunStatusAsync(runId).Result!;

    /// <summary>Status rows of the run.</summary>
    public IReadOnlyDictionary<string, StepStatus> Statuses(Guid runId) => Store.GetStepStatusesAsync(runId).Result;

    /// <summary>Suspends the caller until the scheduler picks it.</summary>
    internal Task YieldAsync()
    {
        if (!_yield)
        {
            return Task.CompletedTask;
        }

        // Continuations run inline on the scheduler's thread, so one resume runs exactly to the next yield.
        var source = new TaskCompletionSource();
        _suspended.Add(source);
        return source.Task;
    }

    private void ResumeAt(int index)
    {
        var source = _suspended[index];
        _suspended.RemoveAt(index);
        source.SetResult();
    }

    private void Execute(int replica, int index)
    {
        var step = _queue[index];
        _queue.RemoveAt(index);
        var (engine, flow) = _replicas[replica];
        _busyWorkers++;
        var previous = Worker.Value;
        Worker.Value = $"r{replica}:{step.Key}#{_tasks.Count}";
        Trace?.Add($"{Worker.Value} START");
        Start(() => RunAsync(engine, flow, step));
        Worker.Value = previous;
    }

    private async Task RunAsync(FlowOrchestratorEngine engine, IFlowDefinition flow, IStepInstance step)
    {
        try
        {
            await engine.RunStepAsync(new CoreExecutionContext { RunId = step.RunId }, flow, step);
        }
        finally
        {
            _busyWorkers--;
        }
    }

    private FlowOrchestratorEngine CreateEngine(int replica, FlowRegistry registry)
    {
        var handlers = new IStepHandlerMetadata[] { new WorkHandler("Work", this, replica), new WorkHandler("Gate", this, replica), new LoopHandler() };
        var executor = new DefaultStepExecutor(handlers, Substitute.For<IServiceProvider>(), _outputs, _runStore);
        return new FlowOrchestratorEngine(
            _dispatcher, new FlowGraphPlanner(), executor, FlowStore, _runStore, _outputs, Substitute.For<IExecutionContextAccessor>(), registry,
            [_runtimeStore], [_controlStore], new FlowRunControlOptions(), new FlowObservabilityOptions { EnableOpenTelemetry = false },
            new FlowOrchestratorTelemetry(), NullLogger<FlowOrchestratorEngine>.Instance, NoopFlowEventNotifier.Instance);
    }

    private sealed class LoopHandler : IStepHandlerMetadata
    {
        public string Type => "ForEach";

        public async ValueTask<IStepResult> ExecuteAsync(IServiceProvider sp, IExecutionContext ctx, IFlowDefinition flow, IStepInstance step)
            => (IStepResult)(await new ForEachStepHandler().ExecuteAsync(ctx, flow, step))!;
    }

    private sealed class WorkHandler(string type, InterleavingSim owner, int replica) : IStepHandlerMetadata
    {
        public string Type { get; } = type;

        public async ValueTask<IStepResult> ExecuteAsync(IServiceProvider sp, IExecutionContext ctx, IFlowDefinition flow, IStepInstance step)
        {
            owner.Executions.Add((replica, step.Key));
            if (!owner._executing.Add(step.Key))
            {
                owner.Violations.Add($"{step.Key} executes twice at the same time");
            }

            await owner.YieldAsync().ConfigureAwait(false);
            owner._executing.Remove(step.Key);
            var number = owner._attempts[step.Key] = owner._attempts.GetValueOrDefault(step.Key) + 1;
            var status = owner.Outcome(step.Key, number);
            return new StepResult
            {
                Key = step.Key,
                Status = status,
                Result = new { number },
                FailedReason = status == StepStatus.Failed ? "planned" : null,
                DelayNextStep = status == StepStatus.Pending ? TimeSpan.FromSeconds(1) : owner.DelayAfter(step.Key)
            };
        }
    }

    private sealed class QueueDispatcher(InterleavingSim owner) : IStepDispatcher
    {
        public ValueTask<string?> EnqueueStepAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step, CancellationToken ct = default)
            => AddAsync(step, delay: null);

        private async ValueTask<string?> AddAsync(IStepInstance step, TimeSpan? delay)
        {
            owner.Delays.Add((step.Key, delay));
            await owner.YieldAsync().ConfigureAwait(false);
            owner.Trace?.Add($"{Worker.Value} QUEUE {step.Key}");
            owner._queue.Add(step);
            owner.Dispatches.Add(step.Key);
            return "job";
        }

        public ValueTask<string?> ScheduleStepAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step, TimeSpan delay, CancellationToken ct = default)
            => AddAsync(step, delay);
    }
}

/// <summary>Decorates a store so every call yields to the simulator first, and counts calls and returned rows.</summary>
public class YieldingProxy : DispatchProxy
{
    private static readonly MethodInfo Generic = typeof(YieldingProxy).GetMethod(nameof(InvokeAsync), BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly ConcurrentDictionary<Type, MethodInfo> Closed = new();

    private object _target = null!;
    private InterleavingSim _sim = null!;

    internal static T Wrap<T>(T target, InterleavingSim sim)
        where T : class
    {
        var proxy = Create<T, YieldingProxy>();
        ((YieldingProxy)(object)proxy)._target = target;
        ((YieldingProxy)(object)proxy)._sim = sim;
        return proxy;
    }

    /// <inheritdoc/>
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var method = targetMethod!;
        var name = method.Name + (method.Name == "GetStepStatusesAsync" && args!.Length == 1 ? "(full)" : string.Empty);
        _sim.Calls.AddOrUpdate(name, 1, static (_, n) => n + 1);
        var type = method.ReturnType;
        if (type == typeof(Task))
        {
            return InvokePlainAsync(method, args);
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
        {
            return Closed.GetOrAdd(type.GetGenericArguments()[0], static t => Generic.MakeGenericMethod(t)).Invoke(this, [method, args, name]);
        }

        if (type == typeof(ValueTask))
        {
            return new ValueTask(InvokePlainAsync(method, args));
        }

        return method.Invoke(_target, args);
    }

    private async Task InvokePlainAsync(MethodInfo method, object?[]? args)
    {
        await _sim.YieldAsync().ConfigureAwait(false);
        _sim.Trace?.Add($"{InterleavingSim.Worker.Value} {method.Name}({Text(args)})");
        var result = method.Invoke(_target, args);
        await (result is ValueTask valueTask ? valueTask.AsTask() : (Task)result!).ConfigureAwait(false);
    }

    private static string Text(object?[]? args) => string.Join(", ", (args ?? []).Where(a => a is not Guid and not CancellationToken).Select(a => a switch
    {
        IReadOnlyDictionary<string, StepStatus> d => "{" + string.Join(" ", d.Select(p => $"{p.Key}={p.Value}")) + "}",
        string s => s,
        IEnumerable<string> list => "[" + string.Join(" ", list) + "]",
        IStepInstance i => i.Key,
        IExecutionContext or IFlowDefinition => "_",
        null => "null",
        _ => a.ToString()
    }));

    private async Task<T> InvokeAsync<T>(MethodInfo method, object?[]? args, string name)
    {
        await _sim.YieldAsync().ConfigureAwait(false);
        var result = await ((Task<T>)method.Invoke(_target, args)!).ConfigureAwait(false);
        _sim.Trace?.Add($"{InterleavingSim.Worker.Value} {name}({Text(args)}) -> {Text([result])}");
        if (result is IReadOnlyDictionary<string, StepStatus> statuses)
        {
            _sim.Rows.AddOrUpdate(name, statuses.Count, (_, n) => n + statuses.Count);
        }

        return result;
    }
}
