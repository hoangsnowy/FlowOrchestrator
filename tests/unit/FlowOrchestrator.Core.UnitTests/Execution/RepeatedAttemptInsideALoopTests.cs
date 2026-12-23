using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Hosting;
using FlowOrchestrator.Core.Hosting.Internal;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;
using CoreExecutionContext = FlowOrchestrator.Core.Execution.ExecutionContext;

namespace FlowOrchestrator.Core.Tests.Execution;

/// <summary>
/// A step of a loop runs a second time: its worker died, an operator retried it, or its message came back. The loop keeps its
/// limit, goes on while other iterations wait, and what the first attempt left half done is finished.
/// </summary>
public sealed class RepeatedAttemptInsideALoopTests
{
    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000bf");

    private static LoopStepMetadata Items(int count, LoopStepMetadata loop)
    {
        loop.ForEach = Enumerable.Range(0, count).Cast<object?>().ToList();
        return loop;
    }

    private static IFlowDefinition LoopFlow(string version, int count, int limit, StepCollection body)
        => Flow(FlowId, version, new StepCollection { ["each"] = Items(count, Loop(limit, body)), ["z"] = Work("each") });

    /// <summary>How the step of the iteration under way comes to run after the deploy.</summary>
    public enum How
    {
        /// <summary>Its worker died, and the lease sweep sends it again.</summary>
        WorkerDied,

        /// <summary>It is polled again by a message that 2.0.2 scheduled, which has no mark.</summary>
        PollOfOldPackage,

        /// <summary>It is polled again.</summary>
        PollOfThisPackage,

        /// <summary>For the first time.</summary>
        NormalFirstDelivery,

        /// <summary>The in-memory runtime over a durable store restarts, and startup recovery sends it again.</summary>
        InMemoryRestart
    }

    /// <summary>ConcurrencyLimit 1; a deploy adds step c to the body while iteration 1 is at step a.</summary>
    [Theory]
    [InlineData(How.WorkerDied)]
    [InlineData(How.PollOfOldPackage)]
    [InlineData(How.InMemoryRestart)]
    [InlineData(How.PollOfThisPackage)]
    [InlineData(How.NormalFirstDelivery)]
    public async Task ChangedBody_LimitOne_NeverTwoIterationsAtOnce(How how)
    {
        // Arrange
        var rig = new Rig { Outcome = (key, n) => key == "each.1.a" && n == 1 && how is How.PollOfOldPackage or How.PollOfThisPackage or How.InMemoryRestart ? StepStatus.Pending : StepStatus.Succeeded };
        await rig.DeployAsync(LoopFlow("1", 4, 1, new StepCollection { ["a"] = Work(), ["b"] = Work("a") }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        await rig.RunAsync("each.0.a");
        await rig.RunAsync("each.0.b");
        Assert.Equal(["each.1.a"], rig.Keys);
        if (how == How.WorkerDied)
        {
            await rig.DieInHandlerAsync(runId, "each.1.a");
        }
        else if (how != How.NormalFirstDelivery)
        {
            await rig.RunAsync("each.1.a");
            if (how == How.PollOfOldPackage)
            {
                Assert.True(rig.Queue.Single().Inputs.Remove("__recheck"));
            }
        }

        // Act
        await rig.DeployAsync(LoopFlow("2", 4, 1, new StepCollection { ["a"] = Work(), ["b"] = Work("a"), ["c"] = how == How.InMemoryRestart ? Work("a") : Work() }));
        if (how == How.WorkerDied)
        {
            await rig.SweepAsync();
        }
        else if (how == How.InMemoryRestart)
        {
            await rig.RestartInMemoryAsync();
        }

        var log = new List<string>();
        var most = 0;
        for (var i = 0; i < 100 && rig.Queue.Count > 0; i++)
        {
            log.Add($"[{string.Join(",", rig.Keys)}]");
            most = Math.Max(most, rig.Keys.Where(k => k.StartsWith("each.", StringComparison.Ordinal)).Select(k => k.Split('.')[1]).Distinct().Count());
            await rig.RunAsync(rig.Queue[0].Key);
        }

        // Assert
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(runId));
        Assert.True(most == 1, $"{most} iterations at once: {string.Join(" ", log)}");
    }

    /// <summary>The same limit when the message of iteration 1's step is delivered again because its continuation failed.</summary>
    [Fact]
    public async Task ChangedBody_LimitOne_MessageDeliveredAgain_ItsOwnIterationGoesOnFirst()
    {
        // Arrange
        var rig = new Rig();
        await rig.DeployAsync(LoopFlow("1", 4, 1, new StepCollection { ["a"] = Work(), ["b"] = Work("a") }));
        _ = await rig.TriggerAsync();
        await rig.RunAsync("each");
        await rig.RunAsync("each.0.a");
        await rig.RunAsync("each.0.b");
        await rig.DeployAsync(LoopFlow("2", 4, 1, new StepCollection { ["a"] = Work(), ["b"] = Work("a"), ["c"] = Work("a") }));
        rig.OnSend = step =>
        {
            rig.OnSend = null;
            rig.Queue.Remove(step);
            throw new TimeoutException("The queue is throttled.");
        };

        // Act
        await rig.RunAsync("each.1.a");
        await rig.RunAsync("each.1.a");

        // Assert
        Assert.True(rig.Keys.Select(k => k.Split('.')[1]).Distinct().Count() == 1, $"at once: {string.Join(",", rig.Keys)}");
    }

    /// <summary>ConcurrencyLimit 2; iteration 1 waits for something from outside; iteration 2 is taken over from a dead worker.</summary>
    [Theory]
    [InlineData(How.WorkerDied)]
    [InlineData(How.PollOfOldPackage)]
    [InlineData(How.InMemoryRestart)]
    [InlineData(How.NormalFirstDelivery)]
    public async Task ChangedBody_LimitTwo_OneIterationWaits_TheOthersGoOn(How how)
    {
        // Arrange
        var open = false;
        var rig = new Rig { Outcome = (key, n) => (key == "each.1.a" && !open) || (key == "each.2.a" && n == 1 && how is How.PollOfOldPackage or How.InMemoryRestart) ? StepStatus.Pending : StepStatus.Succeeded };
        await rig.DeployAsync(LoopFlow("1", 6, 2, new StepCollection { ["a"] = Work() }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        await rig.RunAsync("each.1.a");
        await rig.RunAsync("each.0.a");
        Assert.Equal(["each.1.a", "each.2.a"], rig.Keys.Order());
        if (how == How.WorkerDied)
        {
            await rig.DieInHandlerAsync(runId, "each.2.a");
        }
        else if (how == How.InMemoryRestart)
        {
            await rig.RunAsync("each.2.a");
        }
        else if (how == How.PollOfOldPackage)
        {
            await rig.RunAsync("each.2.a");
            rig.Queue.Single(s => s.Key == "each.2.a").Inputs.Remove("__recheck");
        }

        // Act - everything but the waiting iteration runs.
        await rig.DeployAsync(LoopFlow("2", 6, 2, new StepCollection { ["a"] = Work(), ["c"] = Work() }));
        if (how == How.WorkerDied)
        {
            await rig.SweepAsync();
        }
        else if (how == How.InMemoryRestart)
        {
            await rig.RestartInMemoryAsync();
        }

        for (var i = 0; i < 100 && rig.Keys.Any(k => k != "each.1.a"); i++)
        {
            await rig.RunAsync(rig.Keys.First(k => k != "each.1.a"));
        }

        var rows = string.Join(" ", (await rig.Store.GetStepStatusesAsync(runId)).OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}={s.Value}"));
        var waiting = rig.Executed.Distinct().Count(k => k.StartsWith("each.", StringComparison.Ordinal));

        open = true;
        for (var i = 0; i < 100 && rig.Queue.Count > 0; i++)
        {
            await rig.RunAsync(rig.Queue[0].Key);
        }

        // Assert - 6 iterations of 2 steps, less the waiting one's a (which has polled) and its c.
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(runId));
        Assert.True(waiting >= 11, $"while iteration 1 waited, only {waiting} body steps ran: {rows}");
    }

    /// <summary>
    /// Iteration 2 was started half way: it has w and misses x. The signal step of iteration 0 is retried by an operator, waits
    /// again, and is woken by its signal.
    /// </summary>
    [Fact]
    public async Task RetriedSignalStep_WokenByItsSignal_StillFinishesWhatTheFirstAttemptLeft()
    {
        // Arrange
        var rig = new Rig();
        var wait = new StepMetadata { Type = WaitForSignalHandler.StepTypeName, Inputs = new Dictionary<string, object?> { ["signalName"] = "go", ["timeoutSeconds"] = 60 } };
        await rig.DeployAsync(LoopFlow("1", 5, 2, new StepCollection { ["w"] = wait, ["x"] = Work() }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        await rig.RunAsync("each.0.x");
        await rig.RunAsync("each.1.x");
        await rig.RunAsync("each.0.w");
        await rig.RunAsync("each.1.w");
        await rig.HalfDoneStartAsync(runId, failing: "each.0.w", other: "each.1.w", missing: "each.2.x");
        await rig.SettleAsync(runId, except: "each.0.w");

        // Act - the operator is faster than the broker's redelivery of the failed message.
        await rig.RetryAsync(runId, "each.0.w");
        await rig.RunAsync("each.0.w", last: true);
        await rig.SettleAsync(runId);

        // Assert
        var rows = string.Join(" ", (await rig.Store.GetStepStatusesAsync(runId)).OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}={s.Value}"));
        Assert.True(await rig.Store.GetRunStatusAsync(runId) != "Running", $"stuck, queue [{string.Join(",", rig.Keys)}]: {rows}");
    }

    /// <summary>As above with a polling step whose own message, delivered again, wins the retried step before the retry's message.</summary>
    [Fact]
    public async Task RetriedPollStep_WonByTheRedeliveredPollMessage_StillFinishesWhatTheFirstAttemptLeft()
    {
        // Arrange - each.N.w polls once; each.0.w then fails, and succeeds when it is retried.
        var rig = new Rig { Outcome = static (key, n) => key.EndsWith(".w", StringComparison.Ordinal) && n == 1 ? StepStatus.Pending : key == "each.0.w" && n == 2 ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(LoopFlow("1", 5, 2, new StepCollection { ["w"] = Work(), ["x"] = Work() }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        await rig.RunAsync("each.0.x");
        await rig.RunAsync("each.1.x");
        await rig.RunAsync("each.0.w");
        await rig.RunAsync("each.1.w");
        await rig.HalfDoneStartAsync(runId, failing: "each.0.w", other: "each.1.w", missing: "each.2.x");
        await rig.SettleAsync(runId, except: "each.0.w");

        // Act - the redelivered poll message starts first; the retry's message arrives while its handler runs.
        await rig.RetryAsync(runId, "each.0.w");
        rig.InHandler = async key =>
        {
            if (key == "each.0.w")
            {
                rig.InHandler = null;
                await rig.RunAsync("each.0.w", last: true);
            }
        };
        await rig.RunAsync("each.0.w");
        await rig.SettleAsync(runId);

        // Assert
        var rows = string.Join(" ", (await rig.Store.GetStepStatusesAsync(runId)).OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}={s.Value}"));
        Assert.True(await rig.Store.GetRunStatusAsync(runId) != "Running", $"stuck, queue [{string.Join(",", rig.Keys)}]: {rows}");
    }

    /// <summary>As above, with a step that does not wait: its own first message, delivered again, wins the retried step.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetriedStep_WonByItsRedeliveredFirstMessage_StillFinishesWhatTheFirstAttemptLeft(bool leases)
    {
        // Arrange
        var rig = new Rig(leases) { Outcome = static (key, n) => key == "each.0.w" && n == 1 ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.DeployAsync(LoopFlow("1", 5, 2, new StepCollection { ["w"] = Work(), ["x"] = Work() }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync("each");
        await rig.RunAsync("each.0.x");
        await rig.RunAsync("each.1.x");
        await rig.HalfDoneStartAsync(runId, failing: "each.0.w", other: "each.1.w", missing: "each.2.x");
        await rig.SettleAsync(runId, except: "each.0.w");

        // Act
        await rig.RetryAsync(runId, "each.0.w");
        rig.InHandler = async key =>
        {
            if (key == "each.0.w")
            {
                rig.InHandler = null;
                await rig.RunAsync("each.0.w", last: true);
            }
        };
        await rig.RunAsync("each.0.w");
        await rig.SettleAsync(runId);

        // Assert
        var rows = string.Join(" ", (await rig.Store.GetStepStatusesAsync(runId)).OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}={s.Value}"));
        Assert.True(await rig.Store.GetRunStatusAsync(runId) != "Running", $"stuck, queue [{string.Join(",", rig.Keys)}]: {rows}");
    }

    /// <summary>A deploy removes a loop and another step. That other step's message is repeated while an old replica executes an iteration.</summary>
    [Fact]
    public async Task RemovedLoop_WithAnIterationAtWorkOnAnOldReplica_IsNotClosedByTheRepeatedMessageOfAnotherRemovedStep()
    {
        // Arrange
        var rig = new Rig();
        await rig.DeployAsync(Flow(FlowId, "1", new StepCollection { ["s"] = Work(), ["each"] = Items(3, Loop(1, new StepCollection { ["a"] = Work() })), ["z"] = Work("each") }));
        var runId = await rig.TriggerAsync();
        rig.Queue.Add(new StepInstance("s", "Work") { RunId = runId });
        await rig.RunAsync("s");
        await rig.RunAsync("each");
        string? loop = null;
        rig.InHandler = async key =>
        {
            if (key == "each.0.a")
            {
                rig.InHandler = null;
                var old = rig.Current;
                await rig.DeployAsync(Flow(FlowId, "2", new StepCollection { ["y"] = Work(), ["z"] = Work("y") }));
                await rig.RunAsync("s");
                loop = (await rig.Store.GetStepStatusesAsync(runId))["each"].ToString();
                rig.Current = old;
            }
        };

        // Act
        await rig.RunAsync("each.0.a");
        for (var i = 0; i < 100 && rig.Queue.Count > 0; i++)
        {
            await rig.RunAsync(rig.Queue[0].Key);
        }

        // Assert
        var rows = string.Join(" ", (await rig.Store.GetStepStatusesAsync(runId)).OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}={s.Value}"));
        Assert.True(loop == "Running", $"loop {loop} while each.0.a ran; ran [{string.Join(",", rig.Executed)}], run {await rig.Store.GetRunStatusAsync(runId)}: {rows}");
    }

    private sealed class Rig
    {
        private readonly FlowRunControlOptions _options = new();
        private readonly Dictionary<string, int> _attempts = [];
        private readonly ManualClock _clock = new();
        private readonly InMemoryFlowStore _flowStore = new();
        private readonly InMemoryOutputsRepository _outputs = new();
        private readonly InMemoryFlowSignalStore _signals;
        private readonly QueueDispatcher _dispatcher;
        private readonly Dictionary<IStepInstance, (string Id, Dictionary<string, object?> Inputs)> _sent = new(ReferenceEqualityComparer.Instance);
        private FlowOrchestratorEngine _engine = null!;
        private FlowRegistry _registry = null!;
        private IFlowDefinition _flow = null!;

        public (FlowOrchestratorEngine Engine, FlowRegistry Registry, IFlowDefinition Flow) Current
        {
            get => (_engine, _registry, _flow);
            set => (_engine, _registry, _flow) = value;
        }

        public Rig(bool leases = true)
        {
            if (!leases)
            {
                _options.StepLeaseDuration = null;
            }

            Store.Clock = _clock;
            _signals = new InMemoryFlowSignalStore(_clock);
            _dispatcher = new QueueDispatcher(this);
        }

        public InMemoryFlowRunStore Store { get; } = new();
        public List<IStepInstance> Queue { get; } = [];
        public List<string> Keys => Queue.ConvertAll(s => s.Key);
        public List<string> Executed { get; } = [];
        public Func<string, int, StepStatus> Outcome { get; init; } = static (_, _) => StepStatus.Succeeded;
        public Func<IStepInstance, Task>? OnSend { get; set; }
        public Func<string, Task>? InHandler { get; set; }

        public async Task DeployAsync(IFlowDefinition flow)
        {
            _flow = flow;
            _registry = new FlowRegistry([flow]);
            await new FlowSyncHostedService(_registry, _flowStore, Substitute.For<IRecurringTriggerSync>(), new FlowGraphPlanner(), NullLogger<FlowSyncHostedService>.Instance)
                .StartAsync(CancellationToken.None);
            _engine = new FlowOrchestratorEngine(
                _dispatcher, new FlowGraphPlanner(),
                new DefaultStepExecutor([new WorkHandler(this), new LoopHandler(), new SignalHandler(new WaitForSignalHandler(_signals, _clock))], Substitute.For<IServiceProvider>(), _outputs, Store),
                _flowStore, Store, _outputs, Substitute.For<IExecutionContextAccessor>(), _registry, [Store], [Store], _options,
                new FlowObservabilityOptions { EnableOpenTelemetry = false }, InterleavingSim.Telemetry, NullLogger<FlowOrchestratorEngine>.Instance,
                NoopFlowEventNotifier.Instance, _signals, new StepLeaseKeeper(_options));
        }

        public async Task<Guid> TriggerAsync()
        {
            var runId = Guid.NewGuid();
            await _engine.TriggerAsync(new TriggerContext { RunId = runId, Flow = _flow, Trigger = new Trigger("manual", "Manual", null) });
            return runId;
        }

        public async Task RetryAsync(Guid runId, string key) => await _engine.RetryStepAsync(_flow.Id, runId, key);

        /// <summary>A worker claims the step, records its start, and is never heard of again; so is its message.</summary>
        public async Task DieInHandlerAsync(Guid runId, string key)
        {
            Queue.RemoveAll(s => s.Key == key);
            Assert.NotNull(await Store.TryAcquireStepLeaseAsync(runId, key, "dead", TimeSpan.FromMinutes(1)));
            await Store.RecordStepStartAsync(runId, key, "Work", null, "dead-message");
        }

        /// <summary>The process of the in-memory runtime over a durable store starts again: its queue is gone, startup recovery runs.</summary>
        public async Task RestartInMemoryAsync()
        {
            Queue.Clear();
            await new FlowRunRecoveryHostedService(Store, [Store], _registry, new FlowGraphPlanner(), _dispatcher, _outputs, NullLogger<FlowRunRecoveryHostedService>.Instance)
                .StartAsync(CancellationToken.None);
        }

        public async Task SweepAsync()
        {
            _clock.Now += TimeSpan.FromHours(1);
            await new UnsentDispatchRecoverer(Store, _registry, _dispatcher, _outputs, NullLogger.Instance).RecoverAsync(TimeSpan.FromMinutes(1), CancellationToken.None);
            await new ExpiredStepLeaseRecoverer(Store, _registry, _dispatcher, _outputs, NullLogger.Instance).RecoverAsync(TimeSpan.FromMinutes(1), CancellationToken.None);
        }

        /// <summary>
        /// The step <paramref name="failing"/> fails (its wait times out); while its worker starts the next iteration, whose second
        /// send is rejected, the worker of <paramref name="other"/> ends its own iteration and starts the one after.
        /// </summary>
        public async Task HalfDoneStartAsync(Guid runId, string failing, string other, string missing)
        {
            if (await _signals.GetWaiterAsync(runId, other) is not null)
            {
                // The other iteration's signal has come; its nudge is what is delivered below.
                await SignalAsync(runId, other);
            }

            _clock.Now += TimeSpan.FromMinutes(2);
            var rejected = false;
            OnSend = async step =>
            {
                if (step.Key == missing && !rejected)
                {
                    rejected = true;
                    Queue.Remove(step);
                    await RunAsync(other, last: true);
                    throw new TimeoutException("The queue is throttled.");
                }
            };
            await RunAsync(failing);
            Assert.True(rejected);
            OnSend = null;
            Assert.Equal(StepStatus.Failed, (await Store.GetStepStatusesAsync(runId))[failing]);
            Assert.DoesNotContain(missing, Keys);
            Assert.Contains(failing, Keys);
        }

        public async Task SignalAsync(Guid runId, string key)
        {
            // The built-in dispatcher addresses a waiter by run and name; every iteration here waits for "go", so give the other waiters another name for the moment.
            var waiter = (await _signals.GetWaiterAsync(runId, key))!;
            await _signals.RemoveWaiterAsync(runId, key);
            await _signals.RegisterWaiterAsync(runId, key, "only-" + key, waiter.ExpiresAt);
            var result = await new FlowSignalDispatcher(_signals, Store, _registry, _dispatcher, _outputs, [Store]).DispatchAsync(runId, "only-" + key, "{}");
            Assert.Equal(SignalDeliveryStatus.Delivered, result.Status);
        }

        /// <summary>A healthy host: delivers everything, signals every waiting step, and sweeps.</summary>
        public async Task SettleAsync(Guid runId, string? except = null)
        {
            for (var round = 0; round < 12; round++)
            {
                foreach (var (key, status) in await Store.GetStepStatusesAsync(runId))
                {
                    if (key != except && status == StepStatus.Pending && await _signals.GetWaiterAsync(runId, key) is { DeliveredAt: null })
                    {
                        await SignalAsync(runId, key);
                    }
                }

                // Nudges are the newest messages: deliver those first, the timeouts last.
                for (var i = 0; i < 100 && Queue.Exists(s => s.Key != except); i++)
                {
                    var step = Queue.FindLast(s => s.Key != except)!;
                    if (await _signals.GetWaiterAsync(runId, step.Key) is null && step.Type == WaitForSignalHandler.StepTypeName)
                    {
                        await RunAsync(step.Key, last: true);
                        await SignalAsync(runId, step.Key);
                        continue;
                    }

                    await RunAsync(step.Key, last: true);
                }
            }

            if (except is not null)
            {
                return;
            }

            await SweepAsync();
            for (var i = 0; i < 100 && Queue.Count > 0; i++)
            {
                await RunAsync(Queue[0].Key);
            }
        }

        /// <summary>Delivers the oldest (or newest) message of a step. Every message has an id, which it keeps when delivered again.</summary>
        public async Task RunAsync(string key, bool last = false)
        {
            var index = last ? Queue.FindLastIndex(s => s.Key == key) : Queue.FindIndex(s => s.Key == key);
            Assert.True(index >= 0, $"{key} is not queued: {string.Join(",", Keys)}");
            var step = Queue[index];
            Queue.RemoveAt(index);
            var (id, inputs) = _sent.TryGetValue(step, out var sent) ? sent : (Guid.NewGuid().ToString("N"), new Dictionary<string, object?>(step.Inputs));
            var delivery = new StepInstance(step.Key, step.Type) { RunId = step.RunId, ScheduledTime = step.ScheduledTime, Inputs = new Dictionary<string, object?>(inputs) };
            _sent[step] = (id, inputs);
            try
            {
                await _engine.RunStepAsync(new CoreExecutionContext { RunId = step.RunId, JobId = id }, _flow, delivery);
            }
            catch (TimeoutException)
            {
                var again = new StepInstance(step.Key, step.Type) { RunId = step.RunId, ScheduledTime = step.ScheduledTime, Inputs = new Dictionary<string, object?>(inputs) };
                _sent[again] = (id, inputs);
                Queue.Insert(0, again);
            }
        }

        private sealed class WorkHandler(Rig owner) : IStepHandlerMetadata
        {
            public string Type => "Work";

            public async ValueTask<IStepResult> ExecuteAsync(IServiceProvider sp, IExecutionContext ctx, IFlowDefinition flow, IStepInstance step)
            {
                owner.Executed.Add(step.Key);
                if (owner.InHandler is { } inHandler)
                {
                    await inHandler(step.Key);
                }

                var number = owner._attempts[step.Key] = owner._attempts.GetValueOrDefault(step.Key) + 1;
                var status = owner.Outcome(step.Key, number);
                return new StepResult { Key = step.Key, Status = status, DelayNextStep = status == StepStatus.Pending ? TimeSpan.FromMinutes(5) : null };
            }
        }

        private sealed class SignalHandler(WaitForSignalHandler inner) : IStepHandlerMetadata
        {
            public string Type => WaitForSignalHandler.StepTypeName;

            public async ValueTask<IStepResult> ExecuteAsync(IServiceProvider sp, IExecutionContext ctx, IFlowDefinition flow, IStepInstance step)
                => (IStepResult)(await inner.ExecuteAsync(ctx, flow, new Typed(step)))!;

            private sealed class Typed(IStepInstance inner) : IStepInstance<WaitForSignalInput>
            {
                public Guid RunId { get => inner.RunId; set => inner.RunId = value; }
                public string? PrincipalId { get => inner.PrincipalId; set => inner.PrincipalId = value; }
                public object? TriggerData { get => inner.TriggerData; set => inner.TriggerData = value; }
                public IReadOnlyDictionary<string, string>? TriggerHeaders { get => inner.TriggerHeaders; set => inner.TriggerHeaders = value; }
                public string? JobId { get => inner.JobId; set => inner.JobId = value; }
                public DateTimeOffset ScheduledTime { get => inner.ScheduledTime; set => inner.ScheduledTime = value; }
                public string Type { get => inner.Type; set => inner.Type = value; }
                public string Key => inner.Key;
                public WaitForSignalInput Inputs { get; set; } = new() { SignalName = "go", TimeoutSeconds = 60 };
                public int Index { get => inner.Index; set => inner.Index = value; }
            }
        }

        private sealed class LoopHandler : IStepHandlerMetadata
        {
            public string Type => "ForEach";

            public async ValueTask<IStepResult> ExecuteAsync(IServiceProvider sp, IExecutionContext ctx, IFlowDefinition flow, IStepInstance step)
                => (IStepResult)(await new ForEachStepHandler().ExecuteAsync(ctx, flow, step))!;
        }

        private sealed class QueueDispatcher(Rig owner) : IStepDispatcher
        {
            public bool LosesQueuedStepsOnRestart => true;

            public async ValueTask<string?> EnqueueStepAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step, CancellationToken ct = default)
            {
                // A message, not the caller's object.
                var message = new StepInstance(step.Key, step.Type) { RunId = step.RunId, ScheduledTime = step.ScheduledTime, Inputs = new Dictionary<string, object?>(step.Inputs) };
                owner.Queue.Add(message);
                if (owner.OnSend is { } onSend)
                {
                    await onSend(message);
                }

                return "job";
            }

            public ValueTask<string?> ScheduleStepAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step, TimeSpan delay, CancellationToken ct = default)
                => EnqueueStepAsync(context, flow, step, ct);
        }
    }
}
