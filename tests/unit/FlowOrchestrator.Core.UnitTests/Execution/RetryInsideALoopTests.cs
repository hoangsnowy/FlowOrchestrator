using System.Reflection;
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

/// <summary>An operator retries a step of a loop, or the loop, while a call fails at an unfortunate moment.</summary>
public sealed class RetryInsideALoopTests
{
    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000be");

    private static LoopStepMetadata Items(int count, LoopStepMetadata loop)
    {
        loop.ForEach = Enumerable.Range(0, count).Cast<object?>().ToList();
        return loop;
    }

    /// <summary>
    /// The answer of saving the loop's fan-out is lost, so the loop step is Failed although its iteration count is stored. The
    /// operator retries it, and the queue delivers what the retry queued in another order.
    /// </summary>
    [Fact]
    public async Task LoopStepRetried_AfterItsOutputWasSaved_IsNotOverBeforeItsRetryHasRun()
    {
        // Arrange
        var rig = new Rig();
        await rig.StartAsync(Flow(FlowId, "1", new StepCollection { ["each"] = Items(2, Loop(int.MaxValue, new StepCollection { ["a"] = Work() })), ["z"] = Work("each") }));
        rig.FailOnceAfterEffect = nameof(IOutputsRepository.SaveStepOutputAsync);
        var runId = await rig.TriggerAsync();
        await rig.RunAsync(0);
        Assert.Equal("Failed", await rig.Store.GetRunStatusAsync(runId));

        // Act - the retry's own message is the last one to be delivered.
        await rig.RetryAsync(runId, "each");
        var queuedByRetry = rig.Queue.Select(s => s.Key).ToList();
        while (rig.Queue.FindIndex(s => s.Key != "each") is >= 0 and var next)
        {
            await rig.RunAsync(next);
        }

        var before = await rig.Store.GetRunStatusAsync(runId);
        var executedBefore = rig.Executed.ToList();
        await rig.RunAsync(rig.Queue.FindIndex(s => s.Key == "each"));
        var after = string.Join(" ", (await rig.Store.GetStepStatusesAsync(runId)).Select(s => $"{s.Key}={s.Value}"));

        // Assert
        Assert.True(before == "Running", $"the retry queued [{string.Join(",", queuedByRetry)}]; before the loop step ran again, [{string.Join(",", executedBefore)}] ran and the run was {before}; afterwards {after}, queue [{string.Join(",", rig.Queue.Select(s => s.Key))}]");
    }

    /// <summary>
    /// No deploy, one rejected send. An operator retries iteration 0 while iteration 1 ends. The retry's own look at the loop
    /// reserves iteration 2 just before the worker of iteration 1 wants to start it; the send then fails.
    /// </summary>
    [Fact]
    public async Task SendFailsInTheLoopCheckOfARetry_WhileAWorkerWantsToStartTheSameIteration_TheRunStillEnds()
    {
        // Arrange - limit 1; iteration 0 failed, so iteration 1 is queued.
        var rig = new Rig { Outcome = (key, number) => key == "each.0.a" && number == 1 ? StepStatus.Failed : StepStatus.Succeeded };
        await rig.StartAsync(Flow(FlowId, "1", new StepCollection { ["each"] = Items(3, Loop(1, new StepCollection { ["a"] = Work() })), ["z"] = Work("each") }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync(0);
        await rig.RunAsync(0);
        Assert.Equal("each.1.a", Assert.Single(rig.Queue).Key);
        Task? worker = null;
        var rejected = false;
        var retrying = true;
        rig.OnSend = async step =>
        {
            if (step.Key == "each.0.a" && worker is null)
            {
                // The retried step is picked up at once and succeeds; then iteration 1 ends, and its worker is about to look at the loop.
                await rig.RunAsync(rig.Queue.FindIndex(s => s.Key == "each.0.a"));
                rig.HoldNextOutputReadOf("each");
                worker = rig.RunAsync(rig.Queue.FindIndex(s => s.Key == "each.1.a"));
                Assert.False(worker.IsCompleted);
            }
            else if (step.Key == "each.2.a" && !rejected)
            {
                rejected = true;
                rig.Queue.RemoveAll(s => s.Key == "each.2.a");
                if (retrying)
                {
                    rig.ReleaseOutputRead();
                    await worker!;
                }

                throw new TimeoutException("The queue is throttled.");
            }
        };

        // Act - the retry; then everything a healthy host does.
        await rig.RetryAsync(runId, "each.0.a");
        retrying = false;
        rig.ReleaseOutputRead();
        await worker!;

        for (var round = 0; round < 3; round++)
        {
            while (rig.Queue.Count > 0)
            {
                await rig.RunAsync(0);
            }

            await rig.SweepAsync();
        }

        // Assert
        var rows = string.Join(" ", (await rig.Store.GetStepStatusesAsync(runId)).Select(s => $"{s.Key}={s.Value}"));
        Assert.True(await rig.Store.GetRunStatusAsync(runId) != "Running", $"the run is stuck: {rows}; queue empty, send rejected: {rejected}");
    }

    /// <summary>The engine marks the messages of a retry and of a waiting step; neither a handler nor the step's row may see that.</summary>
    [Fact]
    public async Task RetriedStepThatPolls_ItsInputsCarryNoEngineMarks()
    {
        // Arrange - fails, is retried, polls once, then succeeds.
        var rig = new Rig { Outcome = static (_, number) => number switch { 1 => StepStatus.Failed, 2 => StepStatus.Pending, _ => StepStatus.Succeeded } };
        var step = Work();
        step.Inputs = new Dictionary<string, object?> { ["amount"] = 42 };
        await rig.StartAsync(Flow(FlowId, "1", new StepCollection { ["a"] = step }));
        var runId = await rig.TriggerAsync();
        await rig.RunAsync(0);

        // Act
        await rig.RetryAsync(runId, "a");
        await rig.RunAsync(0);
        await rig.RunAsync(0);

        // Assert
        Assert.Equal(["amount", "amount", "amount"], rig.InputsSeen);
        Assert.Equal("""{"amount":42}""", (await rig.Store.GetStepAsync(runId, "a"))!.InputJson);
        Assert.Equal("Succeeded", await rig.Store.GetRunStatusAsync(runId));
    }

    private sealed class Rig
    {
        private readonly FlowRunControlOptions _options = new();
        private readonly Dictionary<string, int> _attempts = [];
        private FlowOrchestratorEngine _engine = null!;
        private IFlowDefinition _flow = null!;

        public InMemoryFlowRunStore Store { get; } = new();
        public List<IStepInstance> Queue { get; } = [];
        public List<string> Executed { get; } = [];

        /// <summary>The names of the inputs of every execution, joined.</summary>
        public List<string> InputsSeen { get; } = [];
        public Func<string, int, StepStatus> Outcome { get; init; } = static (_, _) => StepStatus.Succeeded;
        public string? FailOnceAfterEffect { get; set; }

        /// <summary>Runs after a message was queued; throw from it to fail the send.</summary>
        public Func<IStepInstance, Task>? OnSend { get; set; }

        private readonly ManualClock _clock = new();
        private readonly TaskCompletionSource _read = new();
        private FlowRegistry _registry = null!;
        private IStepDispatcher _dispatcher = null!;
        private IOutputsRepository _outputs = null!;

        public string? HeldOutput { get; set; }

        public void HoldNextOutputReadOf(string key) => HeldOutput = key;

        public void ReleaseOutputRead() => _read.TrySetResult();

        public async ValueTask<object?> HoldAsync(ValueTask<object?> read)
        {
            await _read.Task;
            return await read;
        }

        /// <summary>One pass of both periodic sweeps, an hour later.</summary>
        public async Task SweepAsync()
        {
            _clock.Now += TimeSpan.FromHours(1);
            await new UnsentDispatchRecoverer(Store, _registry, _dispatcher, _outputs, NullLogger.Instance).RecoverAsync(TimeSpan.FromMinutes(1), CancellationToken.None);
            await new ExpiredStepLeaseRecoverer(Store, _registry, _dispatcher, _outputs, NullLogger.Instance).RecoverAsync(TimeSpan.FromMinutes(1), CancellationToken.None);
        }

        public async Task StartAsync(IFlowDefinition flow)
        {
            _flow = flow;
            var flowStore = new InMemoryFlowStore();
            Store.Clock = _clock;
            var registry = _registry = new FlowRegistry([flow]);
            _dispatcher = new QueueDispatcher(this);
            await new FlowSyncHostedService(registry, flowStore, Substitute.For<IRecurringTriggerSync>(), new FlowGraphPlanner(), NullLogger<FlowSyncHostedService>.Instance)
                .StartAsync(CancellationToken.None);
            var runStore = Proxy.Wrap<IFlowRunStore>(Store, this);
            var outputs = _outputs = Proxy.Wrap<IOutputsRepository>(new InMemoryOutputsRepository(), this);
            _engine = new FlowOrchestratorEngine(
                _dispatcher, new FlowGraphPlanner(), new DefaultStepExecutor([new WorkHandler(this), new LoopHandler()], Substitute.For<IServiceProvider>(), outputs, runStore),
                flowStore, runStore, outputs, Substitute.For<IExecutionContextAccessor>(), registry, [Proxy.Wrap<IFlowRunRuntimeStore>(Store, this)], [Store], _options,
                new FlowObservabilityOptions { EnableOpenTelemetry = false }, InterleavingSim.Telemetry, NullLogger<FlowOrchestratorEngine>.Instance,
                NoopFlowEventNotifier.Instance, leaseKeeper: new StepLeaseKeeper(_options));
        }

        public async Task<Guid> TriggerAsync()
        {
            var runId = Guid.NewGuid();
            await _engine.TriggerAsync(new TriggerContext { RunId = runId, Flow = _flow, Trigger = new Trigger("manual", "Manual", null) });
            return runId;
        }

        public async Task RetryAsync(Guid runId, string key) => await _engine.RetryStepAsync(_flow.Id, runId, key);

        /// <summary>Delivers the message at <paramref name="index"/>, without a message id.</summary>
        public async Task RunAsync(int index)
        {
            var step = Queue[index];
            Queue.RemoveAt(index);
            try
            {
                await _engine.RunStepAsync(new CoreExecutionContext { RunId = step.RunId }, _flow, step);
            }
            catch (TimeoutException)
            {
                // The broker delivers the message again.
                Queue.Add(step);
            }
        }

        private sealed class WorkHandler(Rig owner) : IStepHandlerMetadata
        {
            public string Type => "Work";

            public ValueTask<IStepResult> ExecuteAsync(IServiceProvider sp, IExecutionContext ctx, IFlowDefinition flow, IStepInstance step)
            {
                owner.Executed.Add(step.Key);
                owner.InputsSeen.Add(string.Join(",", step.Inputs.Keys));
                var number = owner._attempts[step.Key] = owner._attempts.GetValueOrDefault(step.Key) + 1;
                var status = owner.Outcome(step.Key, number);
                return new ValueTask<IStepResult>(new StepResult { Key = step.Key, Status = status, DelayNextStep = status == StepStatus.Pending ? TimeSpan.FromMinutes(5) : null });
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
            public async ValueTask<string?> EnqueueStepAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step, CancellationToken ct = default)
            {
                owner.Queue.Add(step);
                if (owner.OnSend is { } onSend)
                {
                    await onSend(step);
                }

                return "job";
            }

            public ValueTask<string?> ScheduleStepAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step, TimeSpan delay, CancellationToken ct = default)
                => EnqueueStepAsync(context, flow, step, ct);
        }
    }

    /// <summary>Holds one read back, and fails one call after it took effect.</summary>
    private class Proxy : DispatchProxy
    {
        private object _target = null!;
        private Rig _owner = null!;

        internal static T Wrap<T>(T target, Rig owner)
            where T : class
        {
            var proxy = Create<T, Proxy>();
            (((Proxy)(object)proxy)._target, ((Proxy)(object)proxy)._owner) = (target, owner);
            return proxy;
        }

        /// <inheritdoc/>
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var result = targetMethod!.Invoke(_target, args);
            if (_owner.HeldOutput is { } held && targetMethod.Name == nameof(IOutputsRepository.GetStepOutputAsync) && held.Equals(args![1]))
            {
                _owner.HeldOutput = null;
                return _owner.HoldAsync((ValueTask<object?>)result!);
            }

            if (_owner.FailOnceAfterEffect == targetMethod.Name)
            {
                _owner.FailOnceAfterEffect = null;
                throw new TimeoutException($"{targetMethod.Name}: the answer was lost.");
            }

            return result;
        }
    }
}
