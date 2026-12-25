using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using FlowOrchestrator.Benchmarks.Support;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.PostgreSQL;
using FlowOrchestrator.SqlServer;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowOrchestrator.Benchmarks;

/// <summary>
/// The calls to the dispatch ledger around one hand-off to the queue, as 2.1 made them and as 2.2 does: with a token that tells the dispatches of a step apart, and with one
/// write in the place of two when a waiting step is scheduled again.
/// </summary>
/// <remarks>Needs <c>FO_PG_CS</c> and <c>FO_MSSQL_CS</c>, as <see cref="RunTransitionStoreBenchmarks"/>.</remarks>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
[Config(typeof(InProcessHostRuntimeConfig))]
public class DispatchLedgerBenchmarks
{
    private readonly Guid _runId = Guid.NewGuid();
    private IFlowRunStore _runs = null!;
    private IFlowRunRuntimeStore _runtime = null!;
    private int _step;

    /// <summary>The backend.</summary>
    [Params("PostgreSQL", "SqlServer")]
    public string Backend { get; set; } = "PostgreSQL";

    /// <summary>Creates the schema, and a run with one waiting step.</summary>
    [GlobalSetup]
    public async Task SetupAsync()
    {
        if (Backend == "PostgreSQL")
        {
            var connectionString = Setting("FO_PG_CS");
            await new PostgreSqlFlowOrchestratorMigrator(connectionString, NullLogger<PostgreSqlFlowOrchestratorMigrator>.Instance).StartAsync(CancellationToken.None);
            var store = new PostgreSqlFlowRunStore(connectionString);
            (_runs, _runtime) = (store, store);
        }
        else
        {
            var connectionString = Setting("FO_MSSQL_CS");
            await new FlowOrchestratorSqlMigrator(connectionString, NullLogger<FlowOrchestratorSqlMigrator>.Instance).StartAsync(CancellationToken.None);
            var store = new SqlFlowRunStore(connectionString);
            (_runs, _runtime) = (store, store);
        }

        await _runs.StartRunAsync(Guid.NewGuid(), "Bench", _runId, "manual", null, null);
        await _runs.TryRecordDispatchAsync(_runId, "waiting");
        await _runs.RecordStepStartAsync(_runId, "waiting", "Work", null, null);
        await _runs.RecordStepCompleteAsync(_runId, "waiting", "Pending", null, null);
    }

    /// <summary>2.1: a step is sent for the first time.</summary>
    /// <returns>A task.</returns>
    [Benchmark(Baseline = true)]
    [BenchmarkCategory("first dispatch")]
    public async Task Dispatch_21()
    {
        var key = $"s{_step++}";
        await _runs.TryRecordDispatchAsync(_runId, key);
        await _runs.AnnotateDispatchAsync(_runId, key, "job");
    }

    /// <summary>2.2: the same, with a token.</summary>
    /// <returns>A task.</returns>
    [Benchmark]
    [BenchmarkCategory("first dispatch")]
    public async Task Dispatch_22()
    {
        var (key, token) = ($"t{_step++}", Guid.NewGuid());
        await _runs.TryRecordDispatchAsync(_runId, key, token, CancellationToken.None);
        await _runs.AnnotateDispatchAsync(_runId, key, token, "job", CancellationToken.None);
    }

    /// <summary>2.1: a waiting step is scheduled again.</summary>
    /// <returns>A task.</returns>
    [Benchmark(Baseline = true)]
    [BenchmarkCategory("next check")]
    public async Task NextCheck_21()
    {
        await _runs.ReleaseDispatchAsync(_runId, "waiting");
        await _runs.TryRecordDispatchAsync(_runId, "waiting");
        await _runs.AnnotateDispatchAsync(_runId, "waiting", "job");
    }

    /// <summary>2.2: the same, with the status that a check reads before it starts.</summary>
    /// <returns>A task.</returns>
    [Benchmark]
    [BenchmarkCategory("next check")]
    public async Task NextCheck_22()
    {
        var token = Guid.NewGuid();
        _ = await _runtime.GetStepStatusesAsync(_runId, ["waiting"]);
        await _runs.RenewDispatchAsync(_runId, "waiting", token, CancellationToken.None);
        await _runs.AnnotateDispatchAsync(_runId, "waiting", token, "job", CancellationToken.None);
    }

    private static string Setting(string name)
        => Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"Set {name}.");
}
