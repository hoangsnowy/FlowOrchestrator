using System.Diagnostics;
using FlowOrchestrator.StressHarness.Cli;
using FlowOrchestrator.StressHarness.Instrumentation;
using FlowOrchestrator.StressHarness.Reporting;
using FlowOrchestrator.StressHarness.Scenarios;

// FlowOrchestrator stress harness — see README.md. Exit codes: 0 every invariant held,
// 1 at least one invariant failed, 2 usage error, 3 a scenario crashed.

HarnessOptions? options;
try
{
    options = HarnessOptions.Parse(args);
}
catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine();
    Console.Error.WriteLine(HarnessOptions.Usage);
    return 2;
}

if (options is null)
{
    Console.WriteLine(HarnessOptions.Usage);
    return 0;
}

Console.OutputEncoding = System.Text.Encoding.UTF8;
UnobservedFaults.Install();
HostGuard.Start();

if (string.Equals(options.Role, "sb-config", StringComparison.Ordinal))
{
    // Writes the Service Bus emulator Config.json for every harness flow to --out (a file path here).
    File.WriteAllText(options.OutputDirectory, FlowOrchestrator.StressHarness.Replicas.ServiceBusEmulatorConfig.Build());
    Console.WriteLine($"wrote {options.OutputDirectory}");
    return 0;
}

if (string.Equals(options.Role, "worker", StringComparison.Ordinal))
{
    // Child replica of crash-recovery / multi-replica-correctness: host and block, no reports.
    return await FlowOrchestrator.StressHarness.Replicas.WorkerHost.RunAsync(options);
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var scenarios = new Dictionary<string, IScenario>(StringComparer.Ordinal)
{
    ["throughput"] = new ThroughputScenario(),
    ["foreach-scaling"] = new ForEachScalingScenario(),
    ["signal-flood"] = new SignalFloodScenario(),
    ["client-disconnect"] = new ClientDisconnectScenario(),
    ["crash-recovery"] = new CrashRecoveryScenario(),
    ["store-outage"] = new StoreOutageScenario(),
    ["multi-replica-correctness"] = new MultiReplicaScenario(),
    ["long-wait"] = new LongWaitScenario(),
    ["deploy-mid-run"] = new DeployMidRunScenario(),
    ["cron-schedules"] = new CronSchedulesScenario(),
};

var meta = RunMetadata.Collect(options);
Console.WriteLine($"FlowOrchestrator stress harness @ {meta.GitSha} — backend={meta.Backend} runtime={meta.Runtime} replicas={meta.Replicas} ({meta.Configuration})");
Console.WriteLine($"Reports → {options.OutputDirectory}");

var results = new List<ScenarioResult>();
var crashed = false;
foreach (var name in options.Scenarios)
{
    var result = new ScenarioResult(name);
    var sw = Stopwatch.StartNew();
    var stallsBefore = HostGuard.Stalls;
    Console.WriteLine($"── {name}");
    try
    {
        await scenarios[name].RunAsync(options, result, cts.Token);
    }
    catch (OperationCanceledException) when (cts.IsCancellationRequested)
    {
        result.Observations.Add("Cancelled by the user (Ctrl+C); numbers are partial.");
        result.Check("completed", false, "cancelled");
    }
    catch (Exception ex) when (ex is not OperationCanceledException || !cts.IsCancellationRequested)
    {
        // A crashed scenario is reported and the run continues with the next one.
        crashed = true;
        result.Observations.Add($"Scenario crashed: {ex}");
        result.Check("scenario ran to completion", false, ex.GetType().Name + ": " + ex.Message);
    }

    result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
    if (result.Skipped is null)
    {
        var stalls = HostGuard.Stalls - stallsBefore;
        result.Check("no host stall during the measurement (suspend / standby / VM pause)", stalls == 0,
            stalls == 0 ? "none" : $"{stalls} stall(s), longest {HostGuard.LongestStallMs / 1000.0:0.0} s — every number in this report is invalid; rerun");
    }

    results.Add(result);
    var md = ReportWriter.Write(options.OutputDirectory, meta, result);
    Console.WriteLine($"   {result.Verdict} in {result.ElapsedSeconds:0.0} s → {md}");
    foreach (var failed in result.Invariants.Where(i => !i.Passed))
    {
        Console.WriteLine($"   FAIL {failed.Name}: {failed.Detail}");
    }

    if (cts.IsCancellationRequested)
    {
        break;
    }
}

ReportWriter.WriteSummary(options.OutputDirectory, meta, results);
Console.WriteLine($"Summary → {Path.Join(options.OutputDirectory, "summary.md")}");
return crashed ? 3 : results.Exists(r => r.Verdict == "FAIL") ? 1 : 0;
