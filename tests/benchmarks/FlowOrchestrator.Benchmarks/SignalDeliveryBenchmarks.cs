using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using FlowOrchestrator.Benchmarks.Support;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.PostgreSQL;
using FlowOrchestrator.SqlServer;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowOrchestrator.Benchmarks;

/// <summary>
/// The writes for a signal that is sent to a waiting step, as 2.1 made them and as 2.2 does: together with the step's dispatch record, on which the step is woken even when
/// everything after it fails.
/// </summary>
/// <remarks>Needs <c>FO_PG_CS</c> and <c>FO_MSSQL_CS</c>, as <see cref="RunTransitionStoreBenchmarks"/>.</remarks>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
[Config(typeof(InProcessHostRuntimeConfig))]
public class SignalDeliveryBenchmarks
{
    private const int Signals = 320;
    private const string Payload = """{"approved":true}""";

    private Guid[] _waiting = [];
    private IFlowRunStore _runs = null!;
    private IFlowSignalStore _signals = null!;

    /// <summary>The backend.</summary>
    [Params("PostgreSQL", "SqlServer")]
    public string Backend { get; set; } = "PostgreSQL";

    /// <summary>How many signals are under way at any time.</summary>
    [Params(1, 64)]
    public int Senders { get; set; } = 1;

    /// <summary>Creates the schema.</summary>
    [GlobalSetup]
    public async Task SetupAsync()
    {
        if (Backend == "PostgreSQL")
        {
            var connectionString = Setting("FO_PG_CS");
            await new PostgreSqlFlowOrchestratorMigrator(connectionString, NullLogger<PostgreSqlFlowOrchestratorMigrator>.Instance).StartAsync(CancellationToken.None);
            (_runs, _signals) = (new PostgreSqlFlowRunStore(connectionString), new PostgreSqlFlowSignalStore(connectionString));
        }
        else
        {
            var connectionString = Setting("FO_MSSQL_CS");
            await new FlowOrchestratorSqlMigrator(connectionString, NullLogger<FlowOrchestratorSqlMigrator>.Instance).StartAsync(CancellationToken.None);
            (_runs, _signals) = (new SqlFlowRunStore(connectionString), new SqlFlowSignalStore(connectionString));
        }
    }

    /// <summary>Runs whose step waits for a signal.</summary>
    [IterationSetup(Targets = [nameof(Signal_21), nameof(Signal_22)])]
    public void Park()
    {
        _waiting = [.. Enumerable.Range(0, Signals).Select(_ => Guid.NewGuid())];
        ForEachRunAsync(64, async runId =>
        {
            await _runs.StartRunAsync(Guid.NewGuid(), "Bench", runId, "manual", null, null);
            await _runs.TryRecordDispatchAsync(runId, "wait");
            await _runs.AnnotateDispatchAsync(runId, "wait", "job");
            await _signals.RegisterWaiterAsync(runId, "wait", "go", null);
        }).GetAwaiter().GetResult();
    }

    /// <summary>The same runs, with their signal.</summary>
    [IterationSetup(Targets = [nameof(SignalAgain_21), nameof(SignalAgain_22)])]
    public void ParkAndSignal()
    {
        Park();
        ForEachRunAsync(64, async runId => await _signals.DeliverSignalAsync(runId, "go", Payload)).GetAwaiter().GetResult();
    }

    /// <summary>2.1: the signal is stored.</summary>
    /// <returns>A task.</returns>
    [Benchmark(Baseline = true, OperationsPerInvoke = Signals)]
    [BenchmarkCategory("signal")]
    public Task Signal_21()
        => ForEachRunAsync(Senders, async runId => await _signals.DeliverSignalAsync(runId, "go", Payload));

    /// <summary>2.2: the signal is stored, its step is recorded as not sent yet, and noted as sent afterwards.</summary>
    /// <returns>A task.</returns>
    [Benchmark(OperationsPerInvoke = Signals)]
    [BenchmarkCategory("signal")]
    public Task Signal_22()
        => ForEachRunAsync(Senders, async runId =>
        {
            var token = Guid.NewGuid();
            await _signals.DeliverSignalAsync(runId, "go", Payload, token, CancellationToken.None);
            await _runs.AnnotateDispatchAsync(runId, "wait", token, "job", CancellationToken.None);
        });

    /// <summary>2.1: the caller sends a signal that has been delivered before.</summary>
    /// <returns>A task.</returns>
    [Benchmark(Baseline = true, OperationsPerInvoke = Signals)]
    [BenchmarkCategory("signal again")]
    public Task SignalAgain_21()
        => ForEachRunAsync(Senders, async runId => await _signals.DeliverSignalAsync(runId, "go", Payload));

    /// <summary>2.2: the same.</summary>
    /// <returns>A task.</returns>
    [Benchmark(OperationsPerInvoke = Signals)]
    [BenchmarkCategory("signal again")]
    public Task SignalAgain_22()
        => ForEachRunAsync(Senders, async runId => await _signals.DeliverSignalAsync(runId, "go", Payload, Guid.NewGuid(), CancellationToken.None));

    private Task ForEachRunAsync(int atATime, Func<Guid, Task> action)
        => Parallel.ForEachAsync(_waiting, new ParallelOptions { MaxDegreeOfParallelism = atATime }, async (runId, _) => await action(runId));

    private static string Setting(string name)
        => Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"Set {name}.");
}
