using BenchmarkDotNet.Attributes;
using Dapper;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.PostgreSQL;
using FlowOrchestrator.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace FlowOrchestrator.Benchmarks;

/// <summary>
/// The conditional writes of 2.1 against a real database, next to the calls they replace: recording a skip
/// (<see cref="IFlowRunRuntimeStore.TryRecordSkippedStepAsync"/>) and completing a run
/// (<see cref="IFlowRunStore.TryCompleteRunAsync"/>).
/// </summary>
/// <remarks>
/// Needs <c>FO_PG_CS</c> and <c>FO_MSSQL_CS</c>, for example the containers of
/// <c>tests/stress/FlowOrchestrator.StressHarness/scripts/containers-up.sh</c>.
/// </remarks>
[MemoryDiagnoser]
[Config(typeof(InProcessHostRuntimeConfig))]
public class RunTransitionStoreBenchmarks
{
    private readonly Guid _runId = Guid.NewGuid();
    private IFlowRunStore _runs = null!;
    private IFlowRunRuntimeStore _runtime = null!;
    private IReadOnlyDictionary<string, StepStatus> _steps = null!;
    private Func<Task> _reopen = null!;
    private int _next;

    /// <summary>The backend.</summary>
    [Params("PostgreSQL", "SqlServer")]
    public string Backend { get; set; } = "PostgreSQL";

    /// <summary>Steps the run has when it is completed.</summary>
    [Params(10, 1500)]
    public int Steps { get; set; }

    /// <summary>Creates the schema and one run whose steps are over.</summary>
    [GlobalSetup]
    public async Task SetupAsync()
    {
        if (Backend == "PostgreSQL")
        {
            var connectionString = Setting("FO_PG_CS");
            await new PostgreSqlFlowOrchestratorMigrator(connectionString, NullLogger<PostgreSqlFlowOrchestratorMigrator>.Instance).StartAsync(CancellationToken.None);
            var store = new PostgreSqlFlowRunStore(connectionString);
            (_runs, _runtime) = (store, store);
            _reopen = async () =>
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.ExecuteAsync("UPDATE flow_runs SET status = 'Running' WHERE id = @Id", new { Id = _runId });
            };
        }
        else
        {
            var connectionString = Setting("FO_MSSQL_CS");
            await new FlowOrchestratorSqlMigrator(connectionString, NullLogger<FlowOrchestratorSqlMigrator>.Instance).StartAsync(CancellationToken.None);
            var store = new SqlFlowRunStore(connectionString);
            (_runs, _runtime) = (store, store);
            _reopen = async () =>
            {
                await using var connection = new SqlConnection(connectionString);
                await connection.ExecuteAsync("UPDATE FlowRuns SET Status = 'Running' WHERE Id = @Id", new { Id = _runId });
            };
        }

        await _runs.StartRunAsync(Guid.NewGuid(), "Transitions", _runId, "manual", null, null);
        for (var i = 0; i < Steps; i++)
        {
            var key = $"loop.{i}.work";
            await _runs.TryRecordDispatchAsync(_runId, key);
            await _runtime.TryClaimStepAsync(_runId, key);
            await _runs.RecordStepStartAsync(_runId, key, "Work", null, null);
            await _runs.RecordStepCompleteAsync(_runId, key, i == 0 ? "Failed" : "Succeeded", null, null);
        }

        _steps = await _runtime.GetStepStatusesAsync(_runId);
        _skipRun = Guid.NewGuid();
        await _runs.StartRunAsync(Guid.NewGuid(), "Transitions", _skipRun, "manual", null, null);
        await _runs.RecordStepStartAsync(_skipRun, "a", "Work", null, null);
        await _runs.RecordStepCompleteAsync(_skipRun, "a", "Failed", null, null);
    }

    private Guid _skipRun;

    /// <summary>2.0: claim the step, then record the skip.</summary>
    [Benchmark(Baseline = true)]
    public async Task Skip_ClaimThenRecord()
    {
        var key = $"old{_next++}";
        await _runtime.TryClaimStepAsync(_skipRun, key);
        await _runtime.RecordSkippedStepAsync(_skipRun, key, "Work", StepSkipReasons.PrerequisitesUnmet);
    }

    /// <summary>2.1: one conditional write.</summary>
    [Benchmark]
    public Task<bool> Skip_Conditional()
        => _runtime.TryRecordSkippedStepAsync(new StepSkip(_skipRun, $"new{_next++}", "Work", StepSkipReasons.PrerequisitesUnmet)
        {
            RuledOutBy = new StepPrerequisite("a", StepStatus.Failed)
        });

    /// <summary>2.0: complete the run if it is active. Includes one update that opens it again.</summary>
    [Benchmark]
    public async Task<bool> Complete_IfActive()
    {
        await _reopen();
        return await _runs.CompleteRunIfActiveAsync(_runId, "Failed");
    }

    /// <summary>2.1: complete it while its steps add up. Includes one update that opens it again.</summary>
    [Benchmark]
    public async Task<bool> Complete_Conditional()
    {
        await _reopen();
        return await _runs.TryCompleteRunAsync(new RunCompletion(_runId, "Failed") { DecidedOn = _steps });
    }

    private static string Setting(string name)
        => Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"Set {name}.");
}
