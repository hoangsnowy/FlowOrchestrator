using BenchmarkDotNet.Attributes;
using FlowOrchestrator.Benchmarks.Support;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.PostgreSQL;
using FlowOrchestrator.SqlServer;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowOrchestrator.Benchmarks;

/// <summary>
/// What pinning a run to its manifest costs the engine: a whole <c>prepare → ForEach(items){ c0 → c1 } → done</c> run on the in-memory store, on a host without
/// pinning, on one that honours pins, and pinned. Divide the mean by <see cref="Items"/>: it must not grow with the loop.
/// </summary>
[MemoryDiagnoser]
[Config(typeof(InProcessHostRuntimeConfig))]
public class ManifestPinningRunBenchmarks
{
    /// <summary>Iterations of the ForEach.</summary>
    [Params(100, 1000)]
    public int Items { get; set; }

    /// <summary>What the host does about pinned runs.</summary>
    [Params(PinMode.Off, PinMode.Honoured, PinMode.Pinned)]
    public PinMode Pinning { get; set; }

    /// <summary>One complete run, from trigger to <c>Succeeded</c>.</summary>
    /// <returns>The run's store-traffic counts, returned so the work cannot be elided.</returns>
    [Benchmark]
    public Task<ForEachRunCounts> RunToCompletion() => new ForEachRunDriver(Items, concurrencyLimit: 16, Pinning).RunAsync();
}

/// <summary>Making and reading the stored form of a manifest: once per version and process.</summary>
[MemoryDiagnoser]
[Config(typeof(InProcessHostRuntimeConfig))]
public class ManifestSnapshotBenchmarks
{
    private StepCollection _steps = null!;
    private string _json = null!;

    /// <summary>Steps of the flow.</summary>
    [Params(10, 200)]
    public int Steps { get; set; }

    /// <summary>Builds the manifest.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _steps = new StepCollection();
        for (var i = 0; i < Steps; i++)
        {
            _steps[$"step{i}"] = new StepMetadata
            {
                Type = "HttpCall",
                Inputs = new Dictionary<string, object?> { ["url"] = "https://example.test/orders", ["body"] = "@triggerBody()?.order", ["retries"] = 3 },
                RunAfter = i == 0 ? [] : new RunAfterCollection { [$"step{i - 1}"] = [StepStatus.Succeeded] }
            };
        }

        _json = ManifestSnapshot.TryCreate(_steps, out _)!.Json;
    }

    /// <summary>At startup, for every pinned flow.</summary>
    /// <returns>The snapshot.</returns>
    [Benchmark]
    public object? Create() => ManifestSnapshot.TryCreate(_steps, out _);

    /// <summary>When a process meets a version for the first time: check the hash and build the steps.</summary>
    /// <returns>The steps.</returns>
    [Benchmark]
    public object? CheckAndRead()
    {
        _ = ManifestSnapshot.HashOf(_json);
        return ManifestSnapshot.Read(_json);
    }
}

/// <summary>
/// The database calls that 2.2 adds to a step, or changes: reading the pin of its run, and recording its start only while the caller holds the step's lease.
/// </summary>
/// <remarks>Needs <c>FO_PG_CS</c> and <c>FO_MSSQL_CS</c>, as <see cref="RunTransitionStoreBenchmarks"/>.</remarks>
[MemoryDiagnoser]
[Config(typeof(InProcessHostRuntimeConfig))]
public class StepStartStoreBenchmarks
{
    private readonly Guid _runId = Guid.NewGuid();
    private IFlowRunStore _runs = null!;
    private IFlowManifestPinStore _pins = null!;
    private StepLease _lease = null!;

    /// <summary>The backend.</summary>
    [Params("PostgreSQL", "SqlServer")]
    public string Backend { get; set; } = "PostgreSQL";

    /// <summary>Creates the schema, and a pinned run with one leased step.</summary>
    [GlobalSetup]
    public async Task SetupAsync()
    {
        IFlowRunRuntimeStore runtime;
        if (Backend == "PostgreSQL")
        {
            var connectionString = Setting("FO_PG_CS");
            await new PostgreSqlFlowOrchestratorMigrator(connectionString, NullLogger<PostgreSqlFlowOrchestratorMigrator>.Instance).StartAsync(CancellationToken.None);
            var store = new PostgreSqlFlowRunStore(connectionString);
            (_runs, runtime, _pins) = (store, store, store);
        }
        else
        {
            var connectionString = Setting("FO_MSSQL_CS");
            await new FlowOrchestratorSqlMigrator(connectionString, NullLogger<FlowOrchestratorSqlMigrator>.Instance).StartAsync(CancellationToken.None);
            var store = new SqlFlowRunStore(connectionString);
            (_runs, runtime, _pins) = (store, store, store);
        }

        var (flowId, hash) = (Guid.NewGuid(), new string('a', 64));
        await _pins.SaveVersionAsync(new FlowManifestVersion { FlowId = flowId, ManifestHash = hash, FlowVersion = "1", FormatVersion = 1, SnapshotJson = "{}" });
        await _pins.StartPinnedRunAsync(new PinnedRunStart { FlowId = flowId, FlowName = "Bench", RunId = _runId, TriggerKey = "manual", ManifestHash = hash, FlowVersion = "1" });
        _lease = (await runtime.TryAcquireStepLeaseAsync(_runId, "a", "bench", TimeSpan.FromHours(1)))!;
    }

    /// <summary>Until 2.1: the start is recorded whoever has the step.</summary>
    /// <returns>A task.</returns>
    [Benchmark(Baseline = true)]
    public Task Start_Unconditional() => _runs.RecordStepStartAsync(_runId, "a", "Work", "{}", "job", "server");

    /// <summary>2.2: only for the holder of the lease.</summary>
    /// <returns>Whether it was recorded.</returns>
    [Benchmark]
    public Task<bool> Start_ByTheLeaseHolder() => _runs.TryRecordLeasedStepStartAsync(_lease, "Work", "{}", "job", "server");

    /// <summary>2.2, on a host that honours pins: once per delivered step.</summary>
    /// <returns>The pin.</returns>
    [Benchmark]
    public async Task<RunPin> ReadPin() => await _pins.GetRunPinAsync(_runId);

    private static string Setting(string name)
        => Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"Set {name}.");
}
