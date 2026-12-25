using System.Diagnostics;
using System.Reflection;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.StressHarness.Cli;
using FlowOrchestrator.StressHarness.Flows;
using FlowOrchestrator.StressHarness.Hosting;

namespace FlowOrchestrator.StressHarness.Replicas;

/// <summary>
/// Entry point of a worker process (<c>--role worker</c>): hosts the worker flow set against the
/// shared database, prints <c>READY &lt;url&gt;</c>, forwards Error-level log lines as <c>LOG|…</c>,
/// and runs until stdin closes (graceful stop) or the process is killed (crash injection).
/// </summary>
internal static class WorkerHost
{
    /// <summary>Runs the worker until stdin is closed.</summary>
    /// <param name="options">Worker command line.</param>
    /// <returns>Process exit code.</returns>
    public static async Task<int> RunAsync(HarnessOptions options)
    {
        var cs = options.ConnectionString ?? throw new ArgumentException("worker needs --connection-string");
        var ledger = new DurableLedger(options.Backend, cs, options.ReplicaId);
        var instruments = new Instruments();

        var profile = new HostProfile(
            WorkerFlows.For(options.WorkerFlows, options.ManifestVersion),
            DecorateStores: false,
            ConnectionString: cs,
            ConfigureServices: services =>
            {
                services.AddSingleton(ledger);
                services.AddStepHandler<WorkStepHandler>(WorkStepHandler.TypeName);
                services.AddStepHandler<PollTwiceStepHandler>(PollTwiceStepHandler.TypeName);
                services.AddStepHandler<FlakyStepHandler>(FlakyStepHandler.TypeName);
                services.AddStepHandler<PauseStepHandler>(PauseStepHandler.TypeName);
                if (options.ManifestVersion != WorkerFlows.VersionWithoutRetiredHandler)
                {
                    services.AddStepHandler<WorkStepHandler>(WorkerFlows.RetiredTypeName);
                }

                // Built-in WaitForSignal executions are not harness handlers, so record them from an engine
                // decorator: the coordinator counts safety-net re-invocations and the step's final resume.
                Hosting.ServiceDecoration.Decorate<Core.Execution.IFlowOrchestrator>(services,
                    (_, inner) => new LedgerFlowOrchestrator(inner, ledger));
            });

        await using var host = await HarnessHost.StartAsync(options, profile, instruments, CancellationToken.None).ConfigureAwait(false);
        // Echo only after startup: the anonymous-dashboard startup Error is the harness's own configuration.
        instruments.Logs.Echo = line => Console.WriteLine("LOG|" + line);
        Console.WriteLine($"READY {host.BaseAddress}");
        Console.Out.Flush();

        // Graceful stop = the coordinator closes our stdin. A kill never gets here, by design.
        await Task.Run(Console.In.ReadToEnd).ConfigureAwait(false);
        return 0;
    }
}

/// <summary>Coordinator-side handle on one worker process.</summary>
internal sealed class ReplicaProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly TaskCompletionSource<Uri> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private ReplicaProcess(int replicaId, Process process, Action<int, string> onLog)
    {
        ReplicaId = replicaId;
        _process = process;
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                _ready.TrySetException(new InvalidOperationException($"replica {replicaId} exited before READY"));
                return;
            }

            if (e.Data.StartsWith("READY ", StringComparison.Ordinal))
            {
                _ready.TrySetResult(new Uri(e.Data[6..].Trim()));
            }
            else if (e.Data.StartsWith("LOG|", StringComparison.Ordinal))
            {
                onLog(replicaId, e.Data[4..]);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is { Length: > 0 } line)
            {
                onLog(replicaId, "stderr|" + line);
            }
        };
    }

    /// <summary>Replica number (stable across restarts).</summary>
    public int ReplicaId { get; }

    /// <summary>OS process id of this incarnation.</summary>
    public int Pid => _process.Id;

    /// <summary>Kestrel root URL, once ready.</summary>
    public Uri? BaseAddress { get; private set; }

    /// <summary>Set when the coordinator killed this incarnation.</summary>
    public bool Killed { get; private set; }

    /// <summary>Whether the process is still running.</summary>
    public bool IsAlive => !Killed && !_process.HasExited;

    /// <summary>Starts a worker process and waits for <c>READY</c>.</summary>
    /// <param name="replicaId">Replica number.</param>
    /// <param name="workerArgs">Arguments after the harness entry point.</param>
    /// <param name="readyTimeout">Startup budget (migration on first start can take a while).</param>
    /// <param name="onLog">Receives forwarded log lines.</param>
    /// <returns>The ready replica.</returns>
    public static async Task<ReplicaProcess> StartAsync(int replicaId, IReadOnlyList<string> workerArgs, TimeSpan readyTimeout, Action<int, string> onLog)
    {
        var psi = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("No process path.");
        psi.FileName = processPath;
        if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        }

        foreach (var a in workerArgs)
        {
            psi.ArgumentList.Add(a);
        }

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var replica = new ReplicaProcess(replicaId, process, onLog);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        replica.BaseAddress = await replica._ready.Task.WaitAsync(readyTimeout).ConfigureAwait(false);
        return replica;
    }

    /// <summary>Kills the process tree immediately — no graceful shutdown, no Hangfire job release.</summary>
    public void Kill()
    {
        Killed = true;
        try
        {
            _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }
    }

    /// <summary>How the graceful stop went; <see langword="null"/> while running and after a kill.</summary>
    public ReplicaStop? Stop { get; private set; }

    /// <summary>Graceful stop: closes stdin and waits for exit, killing after 30 s.</summary>
    /// <returns>A task.</returns>
    public async ValueTask DisposeAsync()
    {
        if (!Killed && !_process.HasExited)
        {
            var start = Stopwatch.GetTimestamp();
            try
            {
                _process.StandardInput.Close();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                Stop = new ReplicaStop(ReplicaId, Stopwatch.GetElapsedTime(start).TotalSeconds, _process.ExitCode);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
                Kill();
                Stop = new ReplicaStop(ReplicaId, Stopwatch.GetElapsedTime(start).TotalSeconds, ExitCode: null);
            }
        }

        _process.Dispose();
    }

    /// <summary>Worker arguments shared by both multi-process scenarios.</summary>
    /// <param name="options">Coordinator command line.</param>
    /// <param name="replicaId">Replica number.</param>
    /// <param name="flowSet">Worker flow set.</param>
    /// <param name="connectionString">The scenario's database.</param>
    /// <returns>The argument list.</returns>
    public static List<string> WorkerArgs(HarnessOptions options, int replicaId, string flowSet, string connectionString)
    {
        var args = new List<string>
        {
            "--role", "worker", "--replica-id", replicaId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--worker-flows", flowSet,
            "--backend", options.Backend.ToString().ToLowerInvariant(),
            "--runtime", options.Runtime.ToString().ToLowerInvariant(),
            "--connection-string", connectionString,
            "--manifest-version", options.ManifestVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        if (options.ServiceBusConnectionString is { } sb)
        {
            args.AddRange(["--servicebus", sb]);
        }

        if (options.Pinned)
        {
            args.Add("--pinned");
        }

        if (options.ParkInterval is { } park)
        {
            args.AddRange(["--park-interval", $"{park.TotalSeconds}s"]);
        }

        if (options.HangfireInvisibility is { } inv)
        {
            args.AddRange(["--hangfire-invisibility", $"{inv.TotalSeconds}s"]);
        }

        if (options.HangfireSchedulePolling is { } poll)
        {
            args.AddRange(["--hangfire-schedule-poll-ms", ((int)poll.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        }

        if (options.HangfireWorkers is { } w)
        {
            args.AddRange(["--hangfire-workers", w.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        }

        return args;
    }
}

/// <summary>Records each built-in <c>WaitForSignal</c> execution as an <c>invoke</c> ledger row, then forwards.</summary>
/// <param name="inner">The engine (already wrapped by the timing decorator).</param>
/// <param name="ledger">Durable ledger.</param>
internal sealed class LedgerFlowOrchestrator(Core.Execution.IFlowOrchestrator inner, DurableLedger ledger) : Core.Execution.IFlowOrchestrator
{
    /// <inheritdoc/>
    public ValueTask<object?> TriggerAsync(Core.Execution.ITriggerContext context, CancellationToken ct = default) => inner.TriggerAsync(context, ct);

    /// <inheritdoc/>
    public ValueTask<object?> TriggerByScheduleAsync(Guid flowId, string triggerKey, string? jobId = null, CancellationToken ct = default)
        => inner.TriggerByScheduleAsync(flowId, triggerKey, jobId, ct);

    /// <inheritdoc/>
    public async ValueTask<object?> RunStepAsync(Core.Execution.IExecutionContext context, Core.Abstractions.IFlowDefinition flow, Core.Execution.IStepInstance step, CancellationToken ct = default)
    {
        if (string.Equals(step.Type, Core.Execution.WaitForSignalHandler.StepTypeName, StringComparison.Ordinal))
        {
            await ledger.InvokeAsync(context.RunId, step.Key, context.JobId).ConfigureAwait(false);
        }

        return await inner.RunStepAsync(context, flow, step, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public ValueTask<object?> RetryStepAsync(Guid flowId, Guid runId, string stepKey, CancellationToken ct = default) => inner.RetryStepAsync(flowId, runId, stepKey, ct);
}

/// <summary>Outcome of one graceful replica stop.</summary>
/// <param name="ReplicaId">Replica number.</param>
/// <param name="Seconds">Time from the stop request to the exit of the process.</param>
/// <param name="ExitCode">The process's exit code, or <see langword="null"/> when it had to be killed.</param>
internal sealed record ReplicaStop(int ReplicaId, double Seconds, int? ExitCode)
{
    /// <summary>
    /// Whether the replica shut down by itself without failing. A replica that does not can leave a storage lock or a
    /// fetched job behind, which stalls the others until it expires.
    /// </summary>
    public bool IsClean => ExitCode == 0;
}
