using System.Collections.Concurrent;
using System.Reflection;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Hosting;
using FlowOrchestrator.Core.Hosting.Internal;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using Microsoft.Extensions.Logging;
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
    /// <summary>
    /// One for all simulations: each instance registers an activity source and a meter with the process for good, and tens of
    /// thousands of them slow every later test down.
    /// </summary>
    internal static readonly FlowOrchestratorTelemetry Telemetry = new();

    private readonly Random _random;
    private readonly string? _tracePath;
    private readonly List<TaskCompletionSource> _suspended = [];
    private readonly List<Task> _tasks = [];
    private readonly List<(IStepInstance Step, string MessageId)> _queue = [];
    private readonly Dictionary<string, (IStepInstance Step, string MessageId)> _lastMessage = new(StringComparer.Ordinal);
    private readonly List<(StepInstance Step, string MessageId)> _inProgress = [];
    private readonly List<(StepInstance Step, string MessageId)> _delivered = [];
    private int _messages;
    private readonly Dictionary<int, (FlowOrchestratorEngine Engine, IFlowDefinition Flow)> _replicas = [];
    private readonly Dictionary<string, int> _attempts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _executing = new(StringComparer.Ordinal);
    private readonly IFlowRunStore _runStore;
    private readonly IFlowRunRuntimeStore _runtimeStore;
    private readonly IFlowRunControlStore _controlStore;
    private readonly IFlowManifestPinStore _pinStore;
    private readonly Dictionary<int, PinnedManifests> _manifests = [];
    private readonly IOutputsRepository _outputs;
    private readonly IStepDispatcher _dispatcher;
    private readonly bool _yield;
    private readonly double _faultRate;
    private readonly ManualClock _clock = new();
    private readonly StepLeaseKeeper? _keeper;
    private IFlowSignalStore? _signalStore;
    private readonly Dictionary<string, int> _away = new(StringComparer.Ordinal);
    private bool _faultsEnd;
    private int _busyWorkers;

    /// <summary>Creates the shared stores and queue.</summary>
    /// <param name="seed">Seed of the interleaving.</param>
    /// <param name="yieldInStores">Whether store calls are yield points; off for deterministic single-step tests.</param>
    /// <param name="faultRate">
    /// Share of store and dispatcher calls that fail, half of them after they took effect. The step's message is then queued
    /// again, as a broker does, and steps run under execution leases, as in a host.
    /// </param>
    public InterleavingSim(int seed, bool yieldInStores = true, double faultRate = 0)
    {
        _faultRate = faultRate;
        _keeper = faultRate > 0 ? new StepLeaseKeeper(new FlowRunControlOptions()) : null;
        Store.Clock = _clock;
        _random = new Random(seed);
        _tracePath = Environment.GetEnvironmentVariable("FO_TRACE") is { Length: > 0 } path ? $"{path}.{seed}" : null;
        Trace = _tracePath is null ? null : [];
        _yield = yieldInStores;
        _runStore = YieldingProxy.Wrap<IFlowRunStore>(Store, this);
        _runtimeStore = YieldingProxy.Wrap<IFlowRunRuntimeStore>(Store, this);
        _controlStore = YieldingProxy.Wrap<IFlowRunControlStore>(Store, this);
        _pinStore = YieldingProxy.Wrap<IFlowManifestPinStore>(Store, this);
        _outputs = YieldingProxy.Wrap<IOutputsRepository>(new InMemoryOutputsRepository(), this);
        _dispatcher = new QueueDispatcher(this);
        Signals = new InMemoryFlowSignalStore(Store);
    }

    private IFlowSignalStore SignalStore => _signalStore ??= SignalsAreRemote ? YieldingProxy.Wrap<IFlowSignalStore>(Signals, this) : Signals;

    /// <summary>The undecorated run, runtime and control store.</summary>
    public InMemoryFlowRunStore Store { get; } = new();

    /// <summary>The undecorated store of the signals that steps of the type <c>WaitForSignal</c> wait for, each for <c>go</c>.</summary>
    public InMemoryFlowSignalStore Signals { get; }

    /// <summary>The clock of those waits.</summary>
    public ManualClock SignalClock { get; } = new();

    /// <summary>How many seconds they wait; <see langword="null"/> for ever.</summary>
    public int? SignalTimeoutSeconds { get; init; } = 5;

    /// <summary>Whether calls to the signal store are yield points and can fail, too.</summary>
    public bool SignalsAreRemote { get; init; }

    /// <summary>
    /// Whether a message that was scheduled for more than an hour from now is never delivered. Otherwise the simulation, which knows no delays, delivers it at any time, and the
    /// daily look at a step that waits for a signal hides that nobody has woken it.
    /// </summary>
    public bool HoldsLateMessages { get; init; }

    /// <summary>Flow store the replicas sync their manifest to.</summary>
    public InMemoryFlowStore FlowStore { get; } = new();

    /// <summary>Whether the calls that an engine makes to <see cref="FlowStore"/> can fail as well; set it before a replica starts.</summary>
    public bool FlowStoreIsRemote { get; set; }

    /// <summary>
    /// Whether reads and writes of step outputs and trigger data are yield points and can fail, too, and one failure in three is followed by more of the same worker. Finds more, and takes several times as long.
    /// </summary>
    public bool OutputsAreRemote { get; init; }

    /// <summary>
    /// Whether a replica takes messages before it has synced its manifest, as a host does: the sync is one more concurrent operation then.
    /// </summary>
    /// <remarks>
    /// Calls to the flow store are no yield points: several workers would wait for one write, and the runtime resumes all but one of them on another thread, where nothing
    /// can be repeated. <c>ManifestRegistrationTests</c> covers that.
    /// </remarks>
    public bool WorksBeforeItsSync { get; init; }

    /// <summary>What the replicas do about pinned runs. They do not honour them unless this turns it on.</summary>
    public ManifestPinningOptions Pinning { get; init; } = new();

    /// <summary>The step types a replica has no handler for.</summary>
    public Dictionary<int, string[]> MissingTypes { get; } = [];

    /// <summary>What a replica does about pins, where that is not <see cref="Pinning"/>.</summary>
    public Dictionary<int, ManifestPinningOptions> PinningOf { get; } = [];

    /// <summary>Whether the queue lives in the process, as with the in-memory runtime, and is lost when that ends.</summary>
    public bool LosesQueue { get; set; }

    /// <summary>Whether the engines count; set before a replica starts. The instruments are shared by every simulation of the process.</summary>
    public bool EmitsMetrics { get; set; }

    /// <summary>Called with the name of every store call before it is made, for a test that lets something happen just then.</summary>
    public Action<string>? OnCall { get; set; }

    /// <summary>
    /// Decides whether a store call is to time out: asked with its name before the call, and with <see langword="true"/> once it has taken effect. The
    /// message that made it is delivered again, if the simulation has a fault rate at all.
    /// </summary>
    public Func<string, bool, bool>? ShouldFail { get; set; }

    /// <summary>Where the engines log to; set it before a replica starts.</summary>
    public ILogger<FlowOrchestratorEngine> EngineLogger { get; set; } = NullLogger<FlowOrchestratorEngine>.Instance;

    /// <summary>What a call that <see cref="ShouldFail"/> picks ends with; an outage unless a test says otherwise.</summary>
    public Func<string, Exception> FailureOf { get; set; } = static call => new SimulatedOutage(call);

    /// <summary>Called by every handler with its step, before it answers.</summary>
    public Action<IStepInstance>? OnExecute { get; set; }

    /// <summary>The flow object every handler was given.</summary>
    public List<IFlowDefinition> Flows { get; } = [];

    /// <summary>The principal every handler was given.</summary>
    public List<string?> Principals { get; } = [];

    /// <summary>The input <c>v</c> of every handler invocation, for a test that tells versions apart by it.</summary>
    public List<(string Key, object? Version)> InputVersions { get; } = [];

    /// <summary>Calls per store method.</summary>
    public ConcurrentDictionary<string, long> Calls { get; } = new(StringComparer.Ordinal);

    /// <summary>Status rows returned per store method.</summary>
    public ConcurrentDictionary<string, long> Rows { get; } = new(StringComparer.Ordinal);

    /// <summary>Every handler invocation in order.</summary>
    public List<(int Replica, string Key)> Executions { get; } = [];

    /// <summary>Every dispatch in order.</summary>
    public List<string> Dispatches { get; } = [];

    /// <summary>
    /// When set, every store call with its worker, arguments and answer. <c>FO_TRACE</c> sets it and names the files it is written
    /// to, one per seed: <c>{FO_TRACE}.{seed}</c>.
    /// </summary>
    public List<string>? Trace { get; set; }

    /// <summary>Added to the name of the trace file, for a theory that runs a seed once per row.</summary>
    public string TraceSuffix { get; init; } = string.Empty;

    /// <summary>The worker whose code runs now, for <see cref="Trace"/>.</summary>
    internal static readonly AsyncLocal<string?> Worker = new();

    /// <summary>Steps during whose handling a call failed: their handler may run once more per failure.</summary>
    public Dictionary<string, int> Faults { get; } = new(StringComparer.Ordinal);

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
    public IEnumerable<string> ActiveKeys => _queue.Select(static m => m.Step.Key).Concat(_executing);

    /// <summary>Keys queued right now, in queue order.</summary>
    public IReadOnlyList<string> QueuedKeys => _queue.ConvertAll(static m => m.Step.Key);

    /// <summary>
    /// The steps for which a check is scheduled, once for each such message. Not those of a park: of any number of them, one can start the step.
    /// </summary>
    public IEnumerable<string> WaitingSteps => _queue.Where(m => m.Step.Inputs.ContainsKey("__recheck") && !m.Step.Inputs.ContainsKey("__park")).Select(m => m.Step.Key);

    /// <summary>
    /// Messages that a sweep sent because a worker took more than a minute between handing a step to the queue and noting that down. The step then has two.
    /// </summary>
    public int Resent { get; set; }

    /// <summary>Whether no call fails.</summary>
    public bool IsFaultless => _faultRate <= 1e-6;

    /// <summary>Whether a worker or an operation is still suspended.</summary>
    public bool HasSuspended => _suspended.Count > 0;

    /// <summary>The seeded random, for the test's own choices.</summary>
    public Random Random => _random;

    /// <summary>Starts a replica: syncs its manifest and, when asked, runs startup recovery as one more concurrent operation.</summary>
    public async Task StartReplicaAsync(int replica, IFlowDefinition flow, bool recover)
    {
        var registry = new FlowRegistry([flow]);
        var registration = new ManifestRegistration(registry, FlowStore, new FlowGraphPlanner());
        _replicas[replica] = (CreateEngine(replica, registry, registration), flow);
        var sync = new FlowSyncHostedService(
            registry, FlowStore, Substitute.For<IRecurringTriggerSync>(), new FlowGraphPlanner(), NullLogger<FlowSyncHostedService>.Instance, registration);
        await sync.StartingAsync(CancellationToken.None);
        if (WorksBeforeItsSync)
        {
            Start(async () =>
            {
                // What the runtime does before the sync gets its turn, such as creating the entities of the broker.
                for (var i = _random.Next(0, 150); i >= 0; i--)
                {
                    await YieldAsync();
                }

                await sync.StartAsync(CancellationToken.None);
            });
        }
        else
        {
            await sync.StartAsync(CancellationToken.None);
        }

        if (recover)
        {
            Start(() => new FlowRunRecoveryHostedService(
                _runStore, [_runtimeStore], registry, new FlowGraphPlanner(), _dispatcher, _outputs,
                NullLogger<FlowRunRecoveryHostedService>.Instance, manifests: new RunManifestResolver(registry, _manifests[replica], _pinStore), pinStore: _pinStore, registration: registration)
            {
                Pause = length =>
                {
                    WaitedInRecovery.Add(length);
                    return Task.CompletedTask;
                }
            }.StartAsync(CancellationToken.None));
        }
    }

    /// <summary>Stops a replica: it takes no new step. Steps it is executing finish.</summary>
    public void StopReplica(int replica) => _replicas.Remove(replica);

    /// <summary>Triggers a run and drives the trigger alone to its end.</summary>
    public Guid Trigger(int replica, string? principalId = null)
    {
        var ctx = new TriggerContext { RunId = Guid.NewGuid(), PrincipalId = principalId, Flow = _replicas[replica].Flow, Trigger = new Trigger("manual", "Manual", new { order = 1 }) };
        Start(() => _replicas[replica].Engine.TriggerAsync(ctx).AsTask());
        while (_suspended.Count > 0)
        {
            ResumeAt(_random.Next(_suspended.Count));
        }

        return ctx.RunId;
    }

    /// <summary>Triggers a run and waits for the answer.</summary>
    public async Task<FlowTriggerResult> TriggerDirectlyAsync(int replica, Guid runId, string? idempotencyKey = null)
    {
        var headers = idempotencyKey is null ? null : new Dictionary<string, string> { [new FlowRunControlOptions().IdempotencyHeaderName] = idempotencyKey };
        var ctx = new TriggerContext { RunId = runId, Flow = _replicas[replica].Flow, Trigger = new Trigger("manual", "Manual", new { order = 1 }, headers) };
        return await TriggerDirectlyAsync(replica, ctx);
    }

    /// <summary>The flow that a replica runs.</summary>
    public IFlowDefinition Flow(int replica) => _replicas[replica].Flow;

    /// <summary>How long the engines would have waited between two tries.</summary>
    public List<TimeSpan> Waited { get; } = [];

    /// <summary>How long the starts of the hosts would have waited between two tries.</summary>
    public List<TimeSpan> WaitedInRecovery { get; } = [];

    /// <summary>Triggers a run with a context of the test, and waits for the answer.</summary>
    public async Task<FlowTriggerResult> TriggerDirectlyAsync(int replica, TriggerContext context)
        => (FlowTriggerResult)(await _replicas[replica].Engine.TriggerAsync(context))!;

    /// <summary>Starts an operator action (retry, cancel) as one more concurrent operation.</summary>
    public void Start(Func<Task> operation)
    {
        var task = operation();
        _tasks.Add(task);
    }

    /// <summary>Starts a retry of a failed step. Its calls fail now and then too; the exception then goes to the operator.</summary>
    public void Retry(int replica, Guid runId, string stepKey)
    {
        var previous = Worker.Value;
        Worker.Value = $"operator:{stepKey}#{_tasks.Count}";
        Start(() => _replicas[replica].Engine.RetryStepAsync(_replicas[replica].Flow.Id, runId, stepKey).AsTask());
        Worker.Value = previous;
    }

    /// <summary>
    /// Somebody sends the signal <c>go</c> to a run, and again until there is an answer: the call can fail, or the step may not wait yet.
    /// </summary>
    public void Signal(int replica, Guid runId)
    {
        var previous = Worker.Value;
        Worker.Value = $"sender:go#{_tasks.Count}";
        var signals = new FlowSignalDispatcher(SignalStore, _runStore, new FlowRegistry([_replicas[replica].Flow]), _dispatcher, _outputs, [_runtimeStore]);
        Start(async () =>
        {
            for (var attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    if ((await signals.DispatchAsync(runId, "go", "{}")).Status != SignalDeliveryStatus.NotFound)
                    {
                        return;
                    }
                }
                catch (SimulatedOutage)
                {
                    // Sent again.
                }

                await YieldAsync();
            }
        });
        Worker.Value = previous;
    }

    /// <summary>The queue, as the engines see it.</summary>
    public IStepDispatcher Dispatcher => _dispatcher;

    /// <summary>The outputs, as the engines see them.</summary>
    public IOutputsRepository Outputs => _outputs;

    /// <summary>Lets time pass for the store. The engine reads the system clock.</summary>
    public void Advance(TimeSpan time) => _clock.Now += time;

    /// <summary>Loses the messages queued for a step, as a broker that is reset does.</summary>
    public void DropMessage(string key) => _queue.RemoveAll(m => m.Step.Key == key);

    /// <summary>Makes every host read manifest versions from the store again, as if it had just started.</summary>
    public void ForgetVersions()
    {
        foreach (var manifests in _manifests.Values)
        {
            Clear(manifests, "_versions");
        }
    }

    /// <summary>Empties a dictionary that belongs to a process, for a process that has ended.</summary>
    private static void Clear(object? owner, string field)
    {
        if (owner is not null)
        {
            ((System.Collections.IDictionary)owner.GetType().GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(owner)!).Clear();
        }
    }

    /// <summary>The messages queued for a step.</summary>
    public IReadOnlyList<IStepInstance> MessagesFor(string key) => [.. _queue.Where(m => m.Step.Key == key).Select(m => m.Step)];

    /// <summary>Retries a step and waits for the answer.</summary>
    public async Task<StepRetryResult> RetryDirectlyAsync(int replica, Guid runId, string stepKey)
        => (StepRetryResult)(await _replicas[replica].Engine.RetryStepAsync(_replicas[replica].Flow.Id, runId, stepKey))!;

    /// <summary>Starts one pass of the periodic timeout and cancel sweep.</summary>
    public void Sweep(int replica) => Start(() => _replicas[replica].Engine.EnforceDueTimeoutsAsync(CancellationToken.None));

    /// <summary>Starts one pass of the sweep of parked steps.</summary>
    public void SweepParks(IFlowDefinition flow)
    {
        var registry = new FlowRegistry([flow]);
        Start(() => new ParkedStepRecoverer(Store, Store, registry, _dispatcher, _outputs, NoopFlowEventNotifier.Instance, Pinning, NullLogger.Instance).RecoverAsync(CancellationToken.None));
    }

    /// <summary>
    /// Queues a step once more: another message for it, as a signal or a sweep sends one, or the last message sent for it again.
    /// </summary>
    public void Redeliver(Guid runId, string key, bool sameMessage = false)
        => _queue.Add(sameMessage ? (Copy(_lastMessage[key].Step), _lastMessage[key].MessageId) : (new StepInstance(key, "Work") { RunId = runId }, NextMessageId()));

    /// <summary>What a queue keeps of a step: the engine changes the inputs of the one it is handed.</summary>
    private static StepInstance Copy(IStepInstance step)
        => new(step.Key, step.Type) { RunId = step.RunId, PrincipalId = step.PrincipalId, Inputs = new Dictionary<string, object?>(step.Inputs) };

    private string NextMessageId() => $"m{++_messages}";

    /// <summary>Another worker has claimed the step and is executing it; an earlier attempt left <paramref name="outputJson"/>.</summary>
    public async Task HoldOnAnotherWorkerAsync(Guid runId, string key, string? outputJson)
    {
        Assert.True(await Store.TryClaimStepAsync(runId, key));
        await Store.RecordStepStartAsync(runId, key, "Work", null, null);
        if (outputJson is not null)
        {
            var step = new StepInstance(key, "Work") { RunId = runId };
            using var output = System.Text.Json.JsonDocument.Parse(outputJson);
            await _outputs.SaveStepOutputAsync(
                new CoreExecutionContext { RunId = runId }, _replicas.Values.First().Flow, step, new StepResult { Key = key, Result = output.RootElement.Clone() });
        }
    }

    /// <summary>Runs one queued step to its end, alone.</summary>
    public void RunAlone(int replica, string key)
    {
        var index = _queue.FindIndex(m => m.Step.Key == key);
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

        if (_tracePath is not null)
        {
            File.WriteAllLines(_tracePath + TraceSuffix, Trace!);
        }

        Violations.AddRange(_tasks
            .Where(static task => !task.IsCompletedSuccessfully)
            .Select(static task => $"operation {task.Status}: {task.Exception?.GetBaseException()}"));
    }

    /// <summary>
    /// The store has recovered: no call fails any more, and the two sweeps every host runs do so until nothing is left to do.
    /// </summary>
    public void RecoverWithoutRestart(int replica, int workers)
    {
        _faultsEnd = true;
        var registry = new FlowRegistry([_replicas[replica].Flow]);
        for (var round = 0; round < 3; round++)
        {
            Drain(workers);
            _clock.Now += TimeSpan.FromHours(1);
            Start(() => new UnsentDispatchRecoverer(Store, registry, _dispatcher, _outputs, NullLogger.Instance).RecoverAsync(TimeSpan.FromMinutes(1), CancellationToken.None));
            Start(() => new ExpiredStepLeaseRecoverer(Store, registry, _dispatcher, _outputs, NullLogger.Instance).RecoverAsync(TimeSpan.FromMinutes(1), CancellationToken.None));
            SweepParks(_replicas[replica].Flow);
        }

        Drain(workers);
    }

    /// <summary>The runtime gives up every message it holds.</summary>
    public void DropMessages() => _queue.Clear();

    /// <summary>One pass of the sweep for unsent steps, an hour from now.</summary>
    /// <param name="replica">The host whose sweep it is.</param>
    public Task SweepUnsentAsync(int replica)
    {
        _clock.Now += TimeSpan.FromHours(1);
        return new UnsentDispatchRecoverer(Store, new FlowRegistry([_replicas[replica].Flow]), _dispatcher, _outputs, NullLogger.Instance).RecoverAsync(TimeSpan.FromMinutes(1), CancellationToken.None);
    }

    /// <summary>Fails the current call when the seed says so.</summary>
    /// <param name="call">The method called.</param>
    /// <param name="afterEffect">Whether the call has taken effect.</param>
    internal void MaybeFail(string call, bool afterEffect)
    {
        if (!afterEffect)
        {
            OnCall?.Invoke(call);
        }

        if (ShouldFail?.Invoke(call, afterEffect) == true)
        {
            throw FailureOf(call);
        }

        if (_faultRate <= 0 || _faultsEnd || Worker.Value is not { } worker)
        {
            return;
        }

        if (_away.GetValueOrDefault(worker) is > 0 and var calls)
        {
            _away[worker] = calls - 1;
        }
        else if (_random.NextDouble() >= _faultRate / 2)
        {
            return;
        }
        else if (OutputsAreRemote && _random.Next(3) == 0)
        {
            // Long enough to outlast the calls that are repeated.
            _away[worker] = 8;
        }

        var key = worker[(worker.IndexOf(':') + 1)..worker.IndexOf('#')];
        Faults[key] = Faults.GetValueOrDefault(key) + 1;
        Trace?.Add($"{worker} FAULT {(afterEffect ? "after" : "before")} {call}");
        throw new SimulatedOutage(call);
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
        var (step, messageId) = _queue[index];
        _queue.RemoveAt(index);
        var (engine, flow) = _replicas[replica];
        _busyWorkers++;
        var previous = Worker.Value;
        Worker.Value = $"r{replica}:{step.Key}#{_tasks.Count}";
        Trace?.Add($"{Worker.Value} START");
        Start(() => RunAsync(engine, flow, step, messageId));
        Worker.Value = previous;
    }

    private async Task RunAsync(FlowOrchestratorEngine engine, IFlowDefinition flow, IStepInstance step, string messageId)
    {
        var message = Copy(step);
        var progress = (message, messageId);
        _inProgress.Add(progress);
        _delivered.Add(progress);
        try
        {
            await engine.RunStepAsync(new CoreExecutionContext { RunId = step.RunId, PrincipalId = step.PrincipalId, JobId = messageId }, flow, step);
        }
        catch (SimulatedOutage) when (_faultRate > 0)
        {
            _queue.Add((message, messageId));
        }
        finally
        {
            _inProgress.Remove(progress);
            _busyWorkers--;
        }
    }

    /// <summary>
    /// Every process ends where it is. A durable queue delivers the messages that were being handled again; one that lives in the process is gone.
    /// </summary>
    public void KillAll()
    {
        Trace?.Add("KILL");
        _suspended.Clear();
        _tasks.Clear();
        _executing.Clear();
        _busyWorkers = 0;
        if (LosesQueue)
        {
            _queue.Clear();
        }
        else
        {
            foreach (var m in _inProgress)
            {
                _queue.Add((Copy(m.Step), m.MessageId));
            }
        }

        _inProgress.Clear();
        Clear(_keeper, "_held");
    }

    /// <summary>A broker delivers a message once more, however long ago it was.</summary>
    public void DeliverAnyMessageAgain()
    {
        if (_delivered.Count > 0)
        {
            var (step, messageId) = _delivered[_random.Next(_delivered.Count)];
            _queue.Add((Copy(step), messageId));
        }
    }

    private FlowOrchestratorEngine CreateEngine(int replica, FlowRegistry registry, ManifestRegistration registration)
    {
        var missing = MissingTypes.GetValueOrDefault(replica, []);
        IStepHandlerMetadata[] handlers = [.. new[] { "Work", "Gate", "Extra" }.Except(missing).Select(type => new WorkHandler(type, this, replica)), new LoopHandler(), new SignalHandler(this, replica)];
        var manifests = _manifests[replica] = new PinnedManifests(PinningOf.GetValueOrDefault(replica, Pinning), NullLogger<PinnedManifests>.Instance);
        var executor = new DefaultStepExecutor(handlers, Substitute.For<IServiceProvider>(), _outputs, _runStore) { Pause = static _ => Task.CompletedTask };
        return new FlowOrchestratorEngine(
            _dispatcher, new FlowGraphPlanner(), executor, FlowStoreIsRemote ? YieldingProxy.Wrap<IFlowStore>(FlowStore, this) : FlowStore, _runStore, _outputs, Substitute.For<IExecutionContextAccessor>(), registry,
            [_runtimeStore], [_controlStore], new FlowRunControlOptions(), new FlowObservabilityOptions { EnableOpenTelemetry = EmitsMetrics },
            Telemetry, EngineLogger, NoopFlowEventNotifier.Instance,
            signalStore: SignalStore, leaseKeeper: _keeper, pinStore: _pinStore, manifests: manifests, registration: registration)
        {
            Pause = length =>
            {
                Waited.Add(length);
                return Task.CompletedTask;
            }
        };
    }

    private sealed class LoopHandler : IStepHandlerMetadata
    {
        public string Type => "ForEach";

        public async ValueTask<IStepResult> ExecuteAsync(IServiceProvider sp, IExecutionContext ctx, IFlowDefinition flow, IStepInstance step)
            => (IStepResult)(await new ForEachStepHandler().ExecuteAsync(ctx, flow, step))!;
    }

    private sealed class SignalHandler(InterleavingSim owner, int replica) : IStepHandlerMetadata
    {
        public string Type => WaitForSignalHandler.StepTypeName;

        public async ValueTask<IStepResult> ExecuteAsync(IServiceProvider sp, IExecutionContext ctx, IFlowDefinition flow, IStepInstance step)
        {
            owner.Executions.Add((replica, step.Key));
            var typed = new TypedSignalStep(step, new WaitForSignalInput { SignalName = "go", TimeoutSeconds = owner.SignalTimeoutSeconds });
            try
            {
                return (IStepResult)(await new WaitForSignalHandler(owner.SignalStore, owner.SignalClock).ExecuteAsync(ctx, flow, typed))!;
            }
            catch (SimulatedOutage ex)
            {
                // As DefaultStepExecutor does for the registered handler.
                throw new StepNotRunException(ex);
            }
        }
    }

    private sealed class WorkHandler(string type, InterleavingSim owner, int replica) : IStepHandlerMetadata
    {
        public string Type { get; } = type;

        public async ValueTask<IStepResult> ExecuteAsync(IServiceProvider sp, IExecutionContext ctx, IFlowDefinition flow, IStepInstance step)
        {
            owner.Executions.Add((replica, step.Key));
            owner.Flows.Add(flow);
            owner.Principals.Add(step.PrincipalId);
            owner.InputVersions.Add((step.Key, step.Inputs.TryGetValue("v", out var version) ? version : null));
            if (!owner._executing.Add(step.Key))
            {
                owner.Violations.Add($"{step.Key} executes twice at the same time");
            }

            await owner.YieldAsync().ConfigureAwait(false);
            owner._executing.Remove(step.Key);
            owner.OnExecute?.Invoke(step);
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
        public bool LosesQueuedStepsOnRestart => owner.LosesQueue;

        public ValueTask<string?> EnqueueStepAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step, CancellationToken ct = default)
            => AddAsync(step, delay: null);

        private async ValueTask<string?> AddAsync(IStepInstance step, TimeSpan? delay)
        {
            owner.Delays.Add((step.Key, delay));
            await owner.YieldAsync().ConfigureAwait(false);
            owner.MaybeFail("Enqueue", afterEffect: false);
            owner.Trace?.Add($"{Worker.Value} QUEUE {step.Key}");
            var messageId = owner.NextMessageId();
            owner._lastMessage[step.Key] = (Copy(step), messageId);
            if (!owner.HoldsLateMessages || !(delay > TimeSpan.FromHours(1)))
            {
                owner._queue.Add((Copy(step), messageId));
            }

            owner.Dispatches.Add(step.Key);
            owner.MaybeFail("Enqueue", afterEffect: true);
            return messageId;
        }

        public ValueTask<string?> ScheduleStepAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step, TimeSpan delay, CancellationToken ct = default)
            => AddAsync(step, delay);
    }
}

/// <summary>The store's clock: it stands still until the test moves it, so no lease expires under a suspended worker.</summary>
internal sealed class ManualClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>Decorates a store so every call yields to the simulator first, and counts calls and returned rows.</summary>
public class YieldingProxy : DispatchProxy
{
    private static readonly MethodInfo Generic = typeof(YieldingProxy).GetMethod(nameof(InvokeAsync), BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly ConcurrentDictionary<Type, MethodInfo> Closed = new();
    private static readonly MethodInfo GenericValue = typeof(YieldingProxy).GetMethod(nameof(InvokeValueAsync), BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly ConcurrentDictionary<Type, MethodInfo> ClosedValue = new();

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

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueTask<>) && (_sim.OutputsAreRemote || _target is not IOutputsRepository))
        {
            return ClosedValue.GetOrAdd(type.GetGenericArguments()[0], static t => GenericValue.MakeGenericMethod(t)).Invoke(this, [method, args, name]);
        }

        return method.Invoke(_target, args);
    }

    private async ValueTask<T> InvokeValueAsync<T>(MethodInfo method, object?[]? args, string name)
    {
        await _sim.YieldAsync().ConfigureAwait(false);
        _sim.MaybeFail(name, afterEffect: false);
        var result = await ((ValueTask<T>)method.Invoke(_target, args)!).ConfigureAwait(false);
        _sim.Trace?.Add($"{InterleavingSim.Worker.Value} {name}({Text(args)}) -> {Text([result])}");
        _sim.MaybeFail(name, afterEffect: true);
        return result;
    }

    private async Task InvokePlainAsync(MethodInfo method, object?[]? args)
    {
        await _sim.YieldAsync().ConfigureAwait(false);
        _sim.MaybeFail(method.Name, afterEffect: false);
        _sim.Trace?.Add($"{InterleavingSim.Worker.Value} {method.Name}({Text(args)})");
        var result = method.Invoke(_target, args);
        await (result is ValueTask valueTask ? valueTask.AsTask() : (Task)result!).ConfigureAwait(false);
        _sim.MaybeFail(method.Name, afterEffect: true);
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
        if (name != nameof(IFlowManifestPinStore.GetVersionAsync))
        {
            // Several workers wait for one read of a manifest version, and .NET resumes such waiters on other threads.
            await _sim.YieldAsync().ConfigureAwait(false);
        }

        _sim.MaybeFail(name, afterEffect: false);
        var result = await ((Task<T>)method.Invoke(_target, args)!).ConfigureAwait(false);
        _sim.Trace?.Add($"{InterleavingSim.Worker.Value} {name}({Text(args)}) -> {Text([result])}");
        if (result is IReadOnlyDictionary<string, StepStatus> statuses)
        {
            _sim.Rows.AddOrUpdate(name, statuses.Count, (_, n) => n + statuses.Count);
        }

        _sim.MaybeFail(name, afterEffect: true);
        return result;
    }
}
