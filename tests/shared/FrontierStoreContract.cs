using System.Collections.Concurrent;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Hosting;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowOrchestrator.Testing.Shared;

/// <summary>The four stores the engine needs, as one backend provides them.</summary>
/// <param name="Run">Run store.</param>
/// <param name="Runtime">Runtime store.</param>
/// <param name="Control">Run-control store.</param>
/// <param name="Outputs">Outputs repository.</param>
internal sealed record FrontierStores(IFlowRunStore Run, IFlowRunRuntimeStore Runtime, IFlowRunControlStore Control, IOutputsRepository Outputs)
{
    /// <summary>The run store in its role for pinned runs; every built-in one has it.</summary>
    public IFlowManifestPinStore Pins => (IFlowManifestPinStore)Run;

    /// <summary>The signals that steps of the same database wait for; only set for the contracts that use them.</summary>
    public IFlowSignalStore Signals { get; init; } = null!;
}

/// <summary>
/// The store contract behind the frontier continuation (#189 P0-1) — the keyed status read, the open-row
/// existence check and the settled-iteration count — plus the engine scenarios that depend on their
/// visibility guarantee, run unchanged against every built-in store.
/// </summary>
/// <remarks>
/// Each backend derives a concrete class that supplies <see cref="CreateStores"/>. The concurrency scenarios
/// are the write-skew rule of RFC 2.0 §3.5 on a real database: two completions that unlock one join must
/// never both miss it, and a ForEach must never run more iterations than its limit or settle early.
/// </remarks>
public abstract class FrontierStoreContract
{
    private static readonly TimeSpan Rendezvous = TimeSpan.FromSeconds(30);

    /// <summary>Repetitions of the concurrent-join scenario; enough to land both orderings many times.</summary>
    protected virtual int JoinRepetitions => 40;

    /// <summary>Creates the backend's stores over a migrated database.</summary>
    internal abstract FrontierStores CreateStores();

    [Fact]
    public async Task KeyedStatusRead_returnsExactlyTheRequestedKeysThatHaveARow()
    {
        // Arrange
        var stores = CreateStores();
        var runId = Guid.NewGuid();
        var otherRun = Guid.NewGuid();
        await stores.Run.StartRunAsync(Guid.NewGuid(), "Frontier", runId, "manual", null, null);
        await stores.Run.StartRunAsync(Guid.NewGuid(), "Frontier", otherRun, "manual", null, null);
        await stores.Run.RecordStepStartAsync(runId, "a", "T", null, null);
        await stores.Run.RecordStepCompleteAsync(runId, "a", "Succeeded", null, null);
        await stores.Run.RecordStepStartAsync(runId, "loop.3.child", "T", null, null);
        await stores.Run.RecordStepStartAsync(runId, "unrelated", "T", null, null);
        await stores.Run.RecordStepStartAsync(otherRun, "b", "T", null, null);

        // Act
        var statuses = await stores.Runtime.GetStepStatusesAsync(runId, ["a", "a", "b", "loop.3.child", "missing"]);
        var none = await stores.Runtime.GetStepStatusesAsync(runId, Array.Empty<string>());

        // Assert
        Assert.Equal(2, statuses.Count);
        Assert.Equal(StepStatus.Succeeded, statuses["a"]);
        Assert.Equal(StepStatus.Running, statuses["loop.3.child"]);
        Assert.False(statuses.ContainsKey("b"));
        Assert.Empty(none);
    }

    [Fact]
    public async Task KeyedStatusRead_ofMoreKeysThanOneStatementBinds_returnsThemAll()
    {
        // Arrange - SQL Server binds at most 2 100 parameters per statement.
        var stores = CreateStores();
        var runId = Guid.NewGuid();
        await stores.Run.StartRunAsync(Guid.NewGuid(), "Frontier", runId, "manual", null, null);
        var keys = Enumerable.Range(0, 2500).Select(i => $"loop.{i}.child").ToArray();
        foreach (var key in keys.Where((_, i) => i % 500 == 0))
        {
            await stores.Run.RecordStepStartAsync(runId, key, "T", null, null);
        }

        // Act
        var statuses = await stores.Runtime.GetStepStatusesAsync(runId, keys);

        // Assert
        Assert.Equal(5, statuses.Count);
        Assert.True(statuses.ContainsKey("loop.2000.child"));
    }

    [Fact]
    public async Task HasRunningOrPendingStep_followsEveryOpeningAndClosingWrite()
    {
        // Arrange
        var stores = CreateStores();
        var runId = Guid.NewGuid();
        await stores.Run.StartRunAsync(Guid.NewGuid(), "Frontier", runId, "manual", null, null);

        // Act
        var empty = await stores.Runtime.HasRunningOrPendingStepAsync(runId);
        await stores.Run.RecordStepStartAsync(runId, "a", "T", null, null);
        var running = await stores.Runtime.HasRunningOrPendingStepAsync(runId);
        await stores.Run.RecordStepCompleteAsync(runId, "a", "Pending", null, null);
        var pending = await stores.Runtime.HasRunningOrPendingStepAsync(runId);
        await stores.Run.RecordStepCompleteAsync(runId, "a", "Failed", null, "boom");
        var failed = await stores.Runtime.HasRunningOrPendingStepAsync(runId);
        var retried = await stores.Run.RetryStepAsync(runId, "a");
        var afterRetry = await stores.Runtime.HasRunningOrPendingStepAsync(runId);
        await stores.Run.RecordStepCompleteAsync(runId, "a", "Succeeded", null, null);
        await stores.Runtime.RecordSkippedStepAsync(runId, "b", "T", "unmet");
        var closed = await stores.Runtime.HasRunningOrPendingStepAsync(runId);
        var otherRun = await stores.Runtime.HasRunningOrPendingStepAsync(Guid.NewGuid());

        // Assert
        Assert.False(empty);
        Assert.True(running);
        Assert.True(pending);
        Assert.False(failed);
        Assert.True(retried);
        Assert.True(afterRetry);
        Assert.False(closed);
        Assert.False(otherRun);
    }

    [Fact]
    public async Task CountSettledIterations_countsOnlyIterationsWhoseWholeBodyIsTerminal()
    {
        // Arrange - body {a, b}, 4 iterations.
        var stores = CreateStores();
        var runId = Guid.NewGuid();
        await stores.Run.StartRunAsync(Guid.NewGuid(), "Frontier", runId, "manual", null, null);
        async Task RowAsync(string key, string status)
        {
            await stores.Run.RecordStepStartAsync(runId, key, "T", null, null);
            if (status != "Running")
            {
                await stores.Run.RecordStepCompleteAsync(runId, key, status, null, null);
            }
        }

        await RowAsync("my_loop.0.a", "Succeeded");   // iteration 0: settled
        await RowAsync("my_loop.0.b", "Succeeded");
        await RowAsync("my_loop.1.a", "Succeeded");   // iteration 1: b still running
        await RowAsync("my_loop.1.b", "Running");
        await RowAsync("my_loop.2.a", "Failed");      // iteration 2: settled (failed + blocked-skip)
        await RowAsync("my_loop.2.b", "Skipped");
        await RowAsync("my_loop.3.a", "Succeeded");   // iteration 3: b has no row yet
        await RowAsync("my_loop.0.inner.0.a", "Succeeded"); // a nested loop's row is not a body row
        await RowAsync("my_loop.0.inner.0.b", "Succeeded");
        await RowAsync("my_loop.01.a", "Succeeded");  // not a canonical index
        await RowAsync("my_loop.01.b", "Succeeded");
        await RowAsync("my_loop.9.a", "Succeeded");   // beyond the iteration count
        await RowAsync("my_loop.9.b", "Succeeded");
        await RowAsync("myXloop.1.a", "Succeeded");   // '_' must not match as a LIKE wildcard
        await RowAsync("myXloop.1.b", "Succeeded");
        await RowAsync("my_loop2.3.a", "Succeeded");  // a sibling loop with a longer key
        await RowAsync("my_loop2.3.b", "Succeeded");
        await RowAsync("my_loop..a", "Succeeded");    // an empty iteration segment is not iteration 0
        await RowAsync("my_loop.+3.b", "Succeeded");  // nor is a signed one iteration 3

        // Act
        var settled = await stores.Runtime.CountSettledIterationsAsync(runId, "my_loop", 4, ["a", "b"]);
        var oneChildBody = await stores.Runtime.CountSettledIterationsAsync(runId, "my_loop", 4, ["a"]);
        var nested = await stores.Runtime.CountSettledIterationsAsync(runId, "my_loop.0.inner", 1, ["a", "b"]);
        var noIterations = await stores.Runtime.CountSettledIterationsAsync(runId, "my_loop", 0, ["a", "b"]);
        var otherRun = await stores.Runtime.CountSettledIterationsAsync(Guid.NewGuid(), "my_loop", 4, ["a", "b"]);

        // Assert
        Assert.Equal(2, settled);
        Assert.Equal(4, oneChildBody);
        Assert.Equal(1, nested);
        Assert.Equal(0, noIterations);
        Assert.Equal(0, otherRun);
    }

    [Fact]
    public async Task CountSettledIterations_sequentialSettles_advanceTheMark_andStayExact()
    {
        // Arrange - body {a}, 6 iterations settled one after another, the way a limit-1 loop runs them (#302).
        const int iterations = 6;
        var (stores, runId) = await StartRunAsync();
        var during = new List<int>();
        var after = new List<int>();

        // Act
        for (var index = 0; index < iterations; index++)
        {
            await stores.Run.RecordStepStartAsync(runId, $"loop.{index}.a", "T", null, null);
            during.Add(await stores.Runtime.CountSettledIterationsAsync(runId, "loop", iterations, ["a"]));
            await stores.Run.RecordStepCompleteAsync(runId, $"loop.{index}.a", "Succeeded", null, null);
            after.Add(await stores.Runtime.CountSettledIterationsAsync(runId, "loop", iterations, ["a"]));
        }

        // Assert
        Assert.Equal([0, 1, 2, 3, 4, 5], during);
        Assert.Equal([1, 2, 3, 4, 5, 6], after);
    }

    [Fact]
    public async Task CountSettledIterations_outOfOrderSettles_countEveryIterationAboveTheMark()
    {
        // Arrange - body {a, b}, 5 iterations; four in flight at once, as a limit-4 loop runs them.
        var (stores, runId) = await StartRunAsync();
        for (var index = 0; index < 4; index++)
        {
            await RowAsync(stores, runId, $"loop.{index}.a", "Running");
        }

        await RowAsync(stores, runId, "loop.2.b", "Succeeded");
        await CompleteAsync(stores, runId, "loop.2.a", "Succeeded");
        await RowAsync(stores, runId, "loop.3.b", "Skipped");
        await CompleteAsync(stores, runId, "loop.3.a", "Failed");
        await RowAsync(stores, runId, "loop.0.b", "Running");

        // Act
        var twoAboveTheMark = await stores.Runtime.CountSettledIterationsAsync(runId, "loop", 5, ["a", "b"]);
        await CompleteAsync(stores, runId, "loop.0.a", "Succeeded");
        await CompleteAsync(stores, runId, "loop.0.b", "Succeeded");
        var markMoved = await stores.Runtime.CountSettledIterationsAsync(runId, "loop", 5, ["a", "b"]);
        await RowAsync(stores, runId, "loop.1.b", "Succeeded");
        await CompleteAsync(stores, runId, "loop.1.a", "Succeeded");
        var markPastTheWindow = await stores.Runtime.CountSettledIterationsAsync(runId, "loop", 5, ["a", "b"]);

        // Assert
        Assert.Equal(2, twoAboveTheMark);
        Assert.Equal(3, markMoved);
        Assert.Equal(4, markPastTheWindow);
    }

    [Fact]
    public async Task CountSettledIterations_keepsOneMarkPerLoop_andIgnoresNestedLoopRows()
    {
        // Arrange - outer loop body {a, inner}; inner is itself a loop with body {x}.
        var (stores, runId) = await StartRunAsync();
        await RowAsync(stores, runId, "outer.0.a", "Succeeded");
        await RowAsync(stores, runId, "outer.0.inner", "Succeeded");
        await RowAsync(stores, runId, "outer.0.inner.0.x", "Succeeded");
        await RowAsync(stores, runId, "outer.0.inner.1.x", "Succeeded");
        await RowAsync(stores, runId, "outer.0.inner.2.x", "Running");
        await RowAsync(stores, runId, "outer.1.a", "Running");

        // Act
        var outer = await stores.Runtime.CountSettledIterationsAsync(runId, "outer", 3, ["a", "inner"]);
        var inner = await stores.Runtime.CountSettledIterationsAsync(runId, "outer.0.inner", 3, ["x"]);
        await CompleteAsync(stores, runId, "outer.0.inner.2.x", "Succeeded");
        var innerDone = await stores.Runtime.CountSettledIterationsAsync(runId, "outer.0.inner", 3, ["x"]);
        var outerAgain = await stores.Runtime.CountSettledIterationsAsync(runId, "outer", 3, ["a", "inner"]);

        // Assert
        Assert.Equal(1, outer);
        Assert.Equal(2, inner);
        Assert.Equal(3, innerDone);
        Assert.Equal(1, outerAgain);
    }

    [Fact]
    public async Task CountSettledIterations_afterARetryReopensASettledIteration_dropsBelowTheMark()
    {
        // Arrange - body {a}; iterations 0..2 settled (0 failed), 3 running: the stored mark is 3.
        var (stores, runId) = await StartRunAsync();
        await RowAsync(stores, runId, "loop.0.a", "Failed");
        await RowAsync(stores, runId, "loop.1.a", "Succeeded");
        await RowAsync(stores, runId, "loop.2.a", "Succeeded");
        await RowAsync(stores, runId, "loop.3.a", "Running");
        var before = await stores.Runtime.CountSettledIterationsAsync(runId, "loop", 5, ["a"]);

        // Act
        var retried = await stores.Run.RetryStepAsync(runId, "loop.0.a");
        var afterRetry = await stores.Runtime.CountSettledIterationsAsync(runId, "loop", 5, ["a"]);
        await CompleteAsync(stores, runId, "loop.0.a", "Succeeded");
        var afterRerun = await stores.Runtime.CountSettledIterationsAsync(runId, "loop", 5, ["a"]);

        // Assert
        Assert.Equal(3, before);
        Assert.True(retried);
        Assert.Equal(2, afterRetry);
        Assert.Equal(3, afterRerun);
    }

    [Fact]
    public async Task CountSettledIterations_afterACascadeResetDeletesARowBelowTheMark_dropsBelowTheMark()
    {
        // Arrange - body {a, b}; iteration 0's b was skipped because a prerequisite failed.
        var (stores, runId) = await StartRunAsync();
        await RowAsync(stores, runId, "loop.0.a", "Failed");
        await stores.Runtime.RecordSkippedStepAsync(runId, "loop.0.b", "T", StepSkipReasons.PrerequisitesUnmet);
        await RowAsync(stores, runId, "loop.1.a", "Succeeded");
        await RowAsync(stores, runId, "loop.1.b", "Succeeded");
        await RowAsync(stores, runId, "loop.2.a", "Running");
        var before = await stores.Runtime.CountSettledIterationsAsync(runId, "loop", 4, ["a", "b"]);

        // Act
        await stores.Run.ResetCascadeSkippedDependentsAsync(runId, ["loop.0.b"]);
        var afterReset = await stores.Runtime.CountSettledIterationsAsync(runId, "loop", 4, ["a", "b"]);

        // Assert
        Assert.Equal(2, before);
        Assert.Equal(1, afterReset);
    }

    [Fact]
    public async Task CountSettledIterations_anIterationOnlyInTheDispatchLedger_isStarted_soTheWalkContinuesPastIt()
    {
        // Arrange - body {a}; iteration 1 is dispatched but its worker has not written a row yet.
        var (stores, runId) = await StartRunAsync();
        await RowAsync(stores, runId, "loop.0.a", "Succeeded");
        Assert.True(await stores.Run.TryRecordDispatchAsync(runId, "loop.1.a"));
        await RowAsync(stores, runId, "loop.2.a", "Succeeded");

        // Act
        var settled = await stores.Runtime.CountSettledIterationsAsync(runId, "loop", 5, ["a"]);

        // Assert
        Assert.Equal(2, settled);
    }

    [Fact]
    public async Task CountSettledIterations_pastTheProbeBudget_fallsBackToTheExactCount()
    {
        // Arrange - body {a}; iteration 0 is stuck while 599 later ones have started and every odd one settled,
        // so the walk from the mark (0) exhausts its key budget before it meets an unstarted iteration.
        const int started = 600;
        var (stores, runId) = await StartRunAsync();
        for (var index = 0; index < started; index++)
        {
            await RowAsync(stores, runId, $"loop.{index}.a", index % 2 == 1 ? "Succeeded" : "Running");
        }

        // Act
        var settled = await stores.Runtime.CountSettledIterationsAsync(runId, "loop", 700, ["a"]);

        // Assert
        Assert.Equal(started / 2, settled);
    }

    [Fact]
    public async Task CountSettledIterations_whenTheBodyChanges_doesNotReuseTheOtherBodysMark()
    {
        // Arrange - 4 iterations; a rows for 0..2 settled, 3 running; only iteration 0 has a b row. A body {a}
        // (say, the manifest before a deploy added b) stores a mark of 3.
        var (stores, runId) = await StartRunAsync();
        await RowAsync(stores, runId, "loop.0.a", "Succeeded");
        await RowAsync(stores, runId, "loop.0.b", "Succeeded");
        await RowAsync(stores, runId, "loop.1.a", "Succeeded");
        await RowAsync(stores, runId, "loop.2.a", "Succeeded");
        await RowAsync(stores, runId, "loop.3.a", "Running");
        var narrowBody = await stores.Runtime.CountSettledIterationsAsync(runId, "loop", 4, ["a"]);

        // Act
        var wideBody = await stores.Runtime.CountSettledIterationsAsync(runId, "loop", 4, ["a", "b"]);
        await RowAsync(stores, runId, "loop.1.b", "Succeeded");
        await RowAsync(stores, runId, "loop.2.b", "Succeeded");
        await CompleteAsync(stores, runId, "loop.3.a", "Succeeded");
        await RowAsync(stores, runId, "loop.3.b", "Succeeded");
        var all = await stores.Runtime.CountSettledIterationsAsync(runId, "loop", 4, ["a", "b"]);

        // Assert
        Assert.Equal(3, narrowBody);
        Assert.Equal(1, wideBody);
        Assert.Equal(4, all);
    }

    private async Task<(FrontierStores Stores, Guid RunId)> StartRunAsync()
    {
        var stores = CreateStores();
        var runId = Guid.NewGuid();
        await stores.Run.StartRunAsync(Guid.NewGuid(), "Frontier", runId, "manual", null, null);
        return (stores, runId);
    }

    private static async Task RowAsync(FrontierStores stores, Guid runId, string key, string status)
    {
        await stores.Run.RecordStepStartAsync(runId, key, "T", null, null);
        if (status != "Running")
        {
            await CompleteAsync(stores, runId, key, status);
        }
    }

    private static Task CompleteAsync(FrontierStores stores, Guid runId, string key, string status)
        => stores.Run.RecordStepCompleteAsync(runId, key, status, null, null);

    [Fact]
    public async Task JoinPrerequisitesCompletingConcurrently_dispatchTheJoinExactlyOnce_neverZero()
    {
        // Arrange - the write-skew rule on a real store: both completion writes land at the same instant and
        // each frontier read races the other's commit. The last committer must see both and dispatch the join;
        // the dispatch ledger must absorb the case where both do.
        var stores = CreateStores();
        var flow = FrontierFlows.Join();
        var counts = new List<int>();

        for (var repetition = 0; repetition < JoinRepetitions; repetition++)
        {
            using var bothInHandler = new CountdownEvent(2);
            var rig = new StoreEngineRig(flow, stores.Run, stores.Runtime, stores.Control, stores.Outputs, step =>
            {
                if (step.Key is "a" or "b")
                {
                    bothInHandler.Signal();
                    Assert.True(bothInHandler.Wait(Rendezvous), "the prerequisites never met");
                }

                return new ValueTask<IStepResult>(FrontierFlows.Succeeded(step.Key));
            });
            var runId = await rig.TriggerAsync();

            // Act
            await rig.RunConcurrentlyAsync("a", "b");
            counts.Add(rig.DispatchCount("join"));
            await rig.DrainAsync();
            Assert.Equal("Succeeded", await rig.RunStatusAsync(runId));
        }

        // Assert
        Assert.All(counts, count => Assert.Equal(1, count));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ForEachOnConcurrentWorkers_respectsTheLimit_runsEveryIterationOnce_andSettlesOnce(int limit)
    {
        // Arrange
        const int items = 16;
        var stores = CreateStores();
        var flow = FrontierFlows.Loop(items, limit);
        var inFlight = new ConcurrentDictionary<int, byte>();
        var peak = 0;
        var executions = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var rig = new StoreEngineRig(flow, stores.Run, stores.Runtime, stores.Control, stores.Outputs, async step =>
        {
            executions.AddOrUpdate(step.Key, 1, static (_, n) => n + 1);
            if (step.Key == "loop")
            {
                return FrontierFlows.ParkedLoop(flow, "loop", items, limit, "c0");
            }

            if (step.Key.StartsWith("loop.", StringComparison.Ordinal))
            {
                var index = int.Parse(step.Key.Split('.')[1]);
                if (step.Key.EndsWith(".c0", StringComparison.Ordinal))
                {
                    inFlight[index] = 0;
                    var count = inFlight.Count;
                    var seen = Volatile.Read(ref peak);
                    while (seen < count)
                    {
                        var prior = Interlocked.CompareExchange(ref peak, count, seen);
                        if (prior == seen)
                        {
                            break;
                        }

                        seen = prior;
                    }
                }

                await Task.Yield();
                if (step.Key.EndsWith(".c1", StringComparison.Ordinal))
                {
                    inFlight.TryRemove(index, out _);
                }
            }

            return FrontierFlows.Succeeded(step.Key);
        });
        var runId = await rig.TriggerAsync();

        // Act
        await rig.DrainAsync(workers: 6);

        // Assert
        Assert.Equal("Succeeded", await rig.RunStatusAsync(runId));
        Assert.Equal("Succeeded", await rig.StepStatusAsync(runId, "loop"));
        Assert.InRange(peak, 1, limit);
        for (var index = 0; index < items; index++)
        {
            Assert.Equal(1, executions.GetValueOrDefault($"loop.{index}.c0"));
            Assert.Equal(1, executions.GetValueOrDefault($"loop.{index}.c1"));
        }

        Assert.Equal(1, rig.DispatchCount("done"));
        Assert.Equal(1, executions.GetValueOrDefault("done"));
    }

    [Fact]
    public async Task LoopRemovedByADeploy_isSkipped_whenItsQueuedStepIsDelivered_andTheRunFinishes()
    {
        // Arrange - a run inside a sequential loop, its next step queued, when the loop is removed.
        var stores = CreateStores();
        var (v1, v2, runId) = await ParkInsideLoopThenDeployWithoutItAsync(stores);

        // Act
        v1.HandQueueTo(v2);
        await v2.DrainAsync();

        // Assert
        Assert.Equal("Skipped", await v2.StepStatusAsync(runId, "loop"));
        Assert.Equal("Skipped", await v2.StepStatusAsync(runId, "loop.0.c1"));
        Assert.Equal("Succeeded", await v2.StepStatusAsync(runId, "after"));
        Assert.Equal("Succeeded", await v2.RunStatusAsync(runId));
    }

    [Fact]
    public async Task RunStrandedInARemovedLoop_isFinishedByStartupRecovery()
    {
        // Arrange - what 2.0.1 left behind: every iteration row terminal, the loop row still Running.
        var stores = CreateStores();
        var (_, v2, runId) = await ParkInsideLoopThenDeployWithoutItAsync(stores);
        await stores.Run.RecordStepStartAsync(runId, "loop.0.c1", "Echo", null, null);
        await stores.Run.RecordStepCompleteAsync(runId, "loop.0.c1", "Skipped", null, "Step metadata not found.");
        var recovery = new FlowRunRecoveryHostedService(
            stores.Run,
            [stores.Runtime],
            new FlowRegistry([v2.Flow]),
            new FlowGraphPlanner(),
            v2.Dispatcher,
            stores.Outputs,
            NullLogger<FlowRunRecoveryHostedService>.Instance);

        // Act
        await recovery.StartAsync(CancellationToken.None);
        await v2.DrainAsync();

        // Assert
        Assert.Equal("Skipped", await v2.StepStatusAsync(runId, "loop"));
        Assert.Equal("Succeeded", await v2.StepStatusAsync(runId, "after"));
        Assert.Equal("Succeeded", await v2.RunStatusAsync(runId));
    }

    [Theory]
    [InlineData(1, 1, false)]
    [InlineData(1, 5, false)]
    [InlineData(3, 4, false)]
    [InlineData(6, 9, false)]
    [InlineData(1, 5, true)]
    [InlineData(3, 4, true)]
    public async Task StepAddedToALoopBodyByADeploy_runsOnceInEveryIteration_andTheRunFinishes(int limit, int stepsBeforeDeploy, bool startedBy201)
    {
        // Arrange - v1 runs part of loop(6){ c0 -> c1 }; v2 adds an entry step n to the body. No recovery pass runs.
        const int items = 6;
        var stores = CreateStores();
        var flowV1 = FrontierFlows.Loop(items, limit);
        var executions = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        ValueTask<IStepResult> Execute(IStepInstance step)
        {
            executions.AddOrUpdate(step.Key, 1, static (_, count) => count + 1);
            return new ValueTask<IStepResult>(step.Key != "loop" ? FrontierFlows.Succeeded(step.Key)
                : startedBy201 ? FrontierFlows.ParkedLoop("loop", items, limit, "c0")
                : FrontierFlows.ParkedLoop(flowV1, "loop", items, limit, "c0"));
        }

        var v1 = new StoreEngineRig(flowV1, stores.Run, stores.Runtime, stores.Control, stores.Outputs, Execute);
        var changed = FrontierFlows.Loop(items, limit).Manifest.Steps;
        ((LoopStepMetadata)changed["loop"]).Steps["n"] = new StepMetadata { Type = "Echo" };
        var v2 = new StoreEngineRig(FrontierFlows.Flow(changed, flowV1.Id), stores.Run, stores.Runtime, stores.Control, stores.Outputs, Execute);
        var runId = await v1.TriggerAsync();
        await v1.RunOneAsync("loop");
        for (var i = 0; i < stepsBeforeDeploy; i++)
        {
            await v1.RunOneAsync(v1.PendingKeys[0]);
        }

        // Act
        v1.HandQueueTo(v2);
        await v2.DrainAsync(workers: 4);

        // Assert
        Assert.Equal("Succeeded", await v2.RunStatusAsync(runId));
        Assert.Equal("Succeeded", await v2.StepStatusAsync(runId, "loop"));
        for (var index = 0; index < items; index++)
        {
            Assert.Equal(1, executions.GetValueOrDefault($"loop.{index}.c0"));
            Assert.Equal(1, executions.GetValueOrDefault($"loop.{index}.c1"));
            Assert.Equal(1, executions.GetValueOrDefault($"loop.{index}.n"));
        }

        Assert.Equal(1, executions.GetValueOrDefault("done"));
    }

    /// <summary>
    /// Runs <c>loop(3, limit 1){ c0 → c1 } → done</c> until <c>loop.0.c1</c> is queued, then builds the next version
    /// of the flow over the same stores: a single step <c>after</c>, and no loop.
    /// </summary>
    private static async Task<(StoreEngineRig V1, StoreEngineRig V2, Guid RunId)> ParkInsideLoopThenDeployWithoutItAsync(FrontierStores stores)
    {
        var flowV1 = FrontierFlows.Loop(items: 3, limit: 1);
        var v1 = new StoreEngineRig(flowV1, stores.Run, stores.Runtime, stores.Control, stores.Outputs, step => new ValueTask<IStepResult>(
            step.Key == "loop" ? FrontierFlows.ParkedLoop("loop", 3, 1, "c0") : FrontierFlows.Succeeded(step.Key)));
        var flowV2 = FrontierFlows.Flow(new StepCollection { ["after"] = new StepMetadata { Type = "Echo" } }, flowV1.Id);
        var v2 = new StoreEngineRig(flowV2, stores.Run, stores.Runtime, stores.Control, stores.Outputs, step => new ValueTask<IStepResult>(
            flowV2.Manifest.Steps.FindStep(step.Key) is null
                ? new StepResult { Key = step.Key, Status = StepStatus.Skipped, FailedReason = "Step metadata not found." }
                : FrontierFlows.Succeeded(step.Key)));

        var runId = await v1.TriggerAsync();
        await v1.RunOneAsync("loop");
        await v1.RunOneAsync("loop.0.c0");
        Assert.Equal("Running", await v1.StepStatusAsync(runId, "loop"));
        return (v1, v2, runId);
    }
}
