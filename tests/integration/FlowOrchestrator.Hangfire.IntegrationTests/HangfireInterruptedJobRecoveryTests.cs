using System.Reflection;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Hangfire;
using Hangfire;
using Hangfire.Common;
using Hangfire.InMemory;
using Hangfire.Server;
using Hangfire.States;
using Hangfire.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowOrchestrator.Hangfire.Tests;

/// <summary>
/// Jobs that Hangfire moves to <c>Failed</c> because it could not write their next state, as during a database failover: it
/// does not retry them, so the step never ran and its run never ended.
/// </summary>
[Collection(nameof(HangfireIntegrationGlobalFiltersCollection))]
public sealed class HangfireInterruptedJobRecoveryTests : IDisposable
{
    private static readonly string Interrupted = HangfireInterruptedJobRecovery.InterruptedReason + "Processing' one due to an exception after 10 retry attempts";

    private readonly InMemoryStorage _storage = new();
    private readonly BackgroundJobClient _client;
    private readonly ServiceProvider _services;
    private readonly HangfireInterruptedJobRecovery _sut;

    /// <summary>A Hangfire storage in memory and the service over it.</summary>
    public HangfireInterruptedJobRecoveryTests()
    {
        _client = new BackgroundJobClient(_storage, new JobFilterProviderCollection());
        _services = new ServiceCollection().AddSingleton<JobStorage>(_storage).AddSingleton<IBackgroundJobClient>(_client).BuildServiceProvider();
        _sut = new HangfireInterruptedJobRecovery(_services, NullLogger<HangfireInterruptedJobRecovery>.Instance);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _sut.Dispose();
        _services.Dispose();
        _storage.Dispose();
    }

    [Fact]
    public void StorageFailsWhileAWorkerTakesAStepJob_TheJobRunsOnceTheStorageIsBack()
    {
        // Arrange - Hangfire's own worker, one job at a time. It cannot write "Processing": the filter throws where the
        // storage would. Retries are on, and do not help.
        var runner = new RecordingRunner();
        var outage = new ProcessingOutage();
        var filters = new FilterProvider(outage, new AutomaticRetryAttribute());
        var worker = CreateWorker(new BackgroundJobPerformer(filters, new RunnerActivator(runner)), new BackgroundJobStateChanger(filters));
        var id = _client.Enqueue<IHangfireStepRunner>(r => r.RunStepAsync(new HangfireStepEnvelope { StepKey = "a" }, null));
        worker.Execute(WorkerContext());
        var given = (State: StateOf(id), runner.Performed);

        // Act
        outage.IsOver = true;
        var requeued = _sut.Look();
        worker.Execute(WorkerContext());

        // Assert - Hangfire itself had given the job up without performing it.
        Assert.Equal((FailedState.StateName, 0), given);
        Assert.Equal(1, requeued);
        Assert.Equal(1, runner.Performed);
        Assert.Equal(SucceededState.StateName, StateOf(id));
    }

    [Fact]
    public void OnlyInterruptedJobsOfOurs_AreRequeued()
    {
        // Arrange
        var interrupted = Fail(_client.Create<IHangfireStepRunner>(r => r.RunStepAsync(new HangfireStepEnvelope(), null), new EnqueuedState()), Interrupted);
        var retryNotScheduled = Fail(_client.Create<IHangfireStepRunner>(r => r.RunStepAsync(new HangfireStepEnvelope(), null), new EnqueuedState()), Interrupted.Replace("Processing", "Scheduled"));
        var cron = Fail(_client.Create<IHangfireFlowTrigger>(t => t.TriggerByScheduleAsync(Guid.Empty, "tick", null), new EnqueuedState()), Interrupted.Replace("Processing", "Failed"));
        var done = Fail(_client.Create<IHangfireStepRunner>(r => r.RunStepAsync(new HangfireStepEnvelope(), null), new EnqueuedState()), Interrupted.Replace("Processing", "Succeeded"));
        var failedOnItsOwn = Fail(_client.Create<IHangfireStepRunner>(r => r.RunStepAsync(new HangfireStepEnvelope(), null), new EnqueuedState()), "An exception occurred during performance of the job.");
        var notOurs = Fail(_client.Create(() => Console.WriteLine(), new EnqueuedState()), Interrupted);

        // Act
        var requeued = _sut.Look();

        // Assert
        Assert.Equal(3, requeued);
        Assert.All([interrupted, retryNotScheduled, cron], id => Assert.Equal(EnqueuedState.StateName, StateOf(id)));
        Assert.All([done, failedOnItsOwn, notOurs], id => Assert.Equal(FailedState.StateName, StateOf(id)));
    }

    [Fact]
    public void SameNumberOfFailedJobs_IsNotReadAgain_UntilTheFullLook()
    {
        // Arrange - one job that stays Failed; then it is replaced by an interrupted one, so the number does not change.
        var old = Fail(_client.Create(() => Console.WriteLine(), new EnqueuedState()), "An exception occurred during performance of the job.");
        Assert.Equal(0, _sut.Look());
        _client.Delete(old);
        Fail(_client.Create<IHangfireStepRunner>(r => r.RunStepAsync(new HangfireStepEnvelope(), null), new EnqueuedState()), Interrupted);

        // Act
        var looks = Enumerable.Range(0, HangfireInterruptedJobRecovery.FullLookInterval).Select(_ => _sut.Look()).ToList();

        // Assert
        Assert.Equal(1, looks.Sum());
        Assert.Equal(1, looks[^1]);
    }

    [Fact]
    public void NoHangfireStorage_IsANoOp()
    {
        // Arrange
        using var services = new ServiceCollection().BuildServiceProvider();
        using var sut = new HangfireInterruptedJobRecovery(services, NullLogger<HangfireInterruptedJobRecovery>.Instance);

        // Act
        var requeued = sut.Look();

        // Assert
        Assert.Equal(0, requeued);
    }

    /// <summary>
    /// A worker that gives up after two attempts. With the public constructor it takes ten, with growing pauses, and the test
    /// 45 seconds; nothing else differs.
    /// </summary>
    private static Worker CreateWorker(IBackgroundJobPerformer performer, IBackgroundJobStateChanger stateChanger)
        => (Worker)Activator.CreateInstance(
            typeof(Worker),
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            [new[] { "default" }, performer, stateChanger, TimeSpan.FromMinutes(1), 2],
            culture: null)!;

    private BackgroundProcessContext WorkerContext()
    {
        var token = TestContext.Current.CancellationToken;
        return new BackgroundProcessContext("test-server", _storage, new Dictionary<string, object>(), Guid.NewGuid(), token, token, token);
    }

    private string Fail(string jobId, string reason)
    {
        Assert.True(_client.ChangeState(jobId, new FailedState(new TimeoutException("The database is failing over.")) { Reason = reason }));
        return jobId;
    }

    private string StateOf(string jobId)
    {
        using var connection = _storage.GetConnection();
        return connection.GetStateData(jobId).Name;
    }

    private sealed class RecordingRunner : IHangfireStepRunner
    {
        public int Performed { get; private set; }

        public ValueTask<object?> RunStepAsync(HangfireStepEnvelope envelope, PerformContext? performContext = null)
        {
            Performed++;
            return new ValueTask<object?>((object?)null);
        }

        [Obsolete("Not used here.")]
        public ValueTask<object?> RunStepAsync(IExecutionContext ctx, Guid flowId, IStepInstance step, PerformContext? performContext = null) => throw new NotSupportedException();

        public ValueTask<object?> RetryStepAsync(Guid flowId, Guid runId, string stepKey, PerformContext? performContext = null) => throw new NotSupportedException();
    }

    private sealed class RunnerActivator(IHangfireStepRunner runner) : JobActivator
    {
        public override object ActivateJob(Type jobType) => runner;
    }

    /// <summary>Fails every change to "Processing" until told otherwise.</summary>
    private sealed class ProcessingOutage : IElectStateFilter
    {
        public bool IsOver { get; set; }

        public void OnStateElection(ElectStateContext context)
        {
            if (!IsOver && context.CandidateState is ProcessingState)
            {
                throw new TimeoutException("The database is failing over.");
            }
        }
    }

    private sealed class FilterProvider(params object[] filters) : IJobFilterProvider
    {
        public IEnumerable<JobFilter> GetFilters(Job job) => filters.Select(f => new JobFilter(f, JobFilterScope.Global, null));
    }
}
