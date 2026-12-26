using System.Globalization;

namespace FlowOrchestrator.StressHarness.Cli;

/// <summary>Storage backend the harness host is wired to.</summary>
internal enum Backend
{
    /// <summary><c>options.UseInMemory()</c> — process-local, no containers.</summary>
    InMemory,

    /// <summary><c>options.UseSqlServer(connectionString)</c>.</summary>
    SqlServer,

    /// <summary><c>options.UsePostgreSql(connectionString)</c>.</summary>
    PostgreSql,
}

/// <summary>Step-dispatch runtime the harness host is wired to.</summary>
internal enum RuntimeKind
{
    /// <summary><c>options.UseInMemoryRuntime()</c> — Channel-backed dispatcher.</summary>
    InMemory,

    /// <summary><c>options.UseHangfire()</c> — Hangfire workers (Hangfire.SqlServer / Hangfire.PostgreSql / Hangfire.InMemory storage).</summary>
    Hangfire,

    /// <summary><c>options.UseAzureServiceBusRuntime()</c> — topic per step, scheduled cron messages.</summary>
    ServiceBus,
}

/// <summary>
/// Parsed command line. Every scenario reads the subset it needs; unknown flags are rejected so a
/// typo cannot silently fall back to a default and produce a number that measures the wrong thing.
/// </summary>
internal sealed class HarnessOptions
{
    /// <summary>Every scenario name the harness knows, in the order <c>--scenario all</c> runs them.</summary>
    public static readonly string[] AllScenarios =
    [
        "throughput", "foreach-scaling", "signal-flood", "client-disconnect", "crash-recovery", "multi-replica-correctness",
        "long-wait", "deploy-mid-run", "cron-schedules", "store-outage",
    ];

    /// <summary>Scenarios selected for this invocation (expanded from <c>all</c>).</summary>
    public IReadOnlyList<string> Scenarios { get; private set; } = [];

    /// <summary>Storage backend.</summary>
    public Backend Backend { get; private set; } = Backend.InMemory;

    /// <summary>Step-dispatch runtime.</summary>
    public RuntimeKind Runtime { get; private set; } = RuntimeKind.InMemory;

    /// <summary>Number of replicas (hosts) sharing the backend.</summary>
    public int Replicas { get; private set; } = 1;

    /// <summary>When set, throughput runs closed-loop for this long instead of a fixed run count.</summary>
    public TimeSpan? Duration { get; private set; }

    /// <summary>Output directory for JSON + Markdown reports.</summary>
    public string OutputDirectory { get; private set; } = string.Empty;

    /// <summary>Connection string for <see cref="Backend.SqlServer"/> / <see cref="Backend.PostgreSql"/>.</summary>
    public string? ConnectionString { get; private set; }

    /// <summary>Seed for every random choice the harness makes (abort points, signal order).</summary>
    public int Seed { get; private set; } = 20261124;

    /// <summary>Throughput: measured runs (ignored when <see cref="Duration"/> is set).</summary>
    public int Runs { get; private set; } = 20000;

    /// <summary>Throughput: warm-up runs executed and discarded before measuring.</summary>
    public int WarmupRuns { get; private set; } = 200;

    /// <summary>Concurrent in-flight runs (throughput) or concurrent HTTP requests (signal-flood, client-disconnect).</summary>
    public int Concurrency { get; private set; } = 64;

    /// <summary>Throughput: steps in the linear flow.</summary>
    public int LinearSteps { get; private set; } = 10;

    /// <summary>Throughput: skip the counting store decorators to measure the undecorated engine.</summary>
    public bool Bare { get; private set; }

    /// <summary>foreach-scaling: item counts.</summary>
    public IReadOnlyList<int> Sizes { get; private set; } = [100, 250, 500, 1000, 2000];

    /// <summary>foreach-scaling: <c>ConcurrencyLimit</c> values.</summary>
    public IReadOnlyList<int> Limits { get; private set; } = [1, 16];

    /// <summary>foreach-scaling: steps in each iteration's body (a linear chain).</summary>
    public int BodySteps { get; private set; } = 2;

    /// <summary>foreach-scaling: repetitions per (size, limit).</summary>
    public int Repeat { get; private set; } = 3;

    /// <summary>foreach-scaling: maximum per-iteration cost ratio (largest vs smallest size) that still passes.</summary>
    public double FlatRatio { get; private set; } = 1.3;

    /// <summary>signal-flood: parked-run counts (one measurement per value).</summary>
    public IReadOnlyList<int> ParkedRuns { get; private set; } = [100, 1000, 5000];

    /// <summary>signal-flood: extra concurrent duplicate signals per run on top of the one that resumes it.</summary>
    public int Duplicates { get; private set; } = 2;

    /// <summary>client-disconnect: trigger requests (half manual trigger, half webhook).</summary>
    public int Requests { get; private set; } = 600;

    /// <summary>client-disconnect: request body size in KiB, streamed in chunks so aborts can land mid-upload.</summary>
    public int BodyKiB { get; private set; } = 64;

    /// <summary>client-disconnect: fraction of requests that are aborted (0..1).</summary>
    public double AbortFraction { get; private set; } = 0.6;

    /// <summary>Upper bound on any single wait for runs to settle. Generous on purpose (anti-flake rule: ≥ 30 s).</summary>
    public TimeSpan SettleTimeout { get; private set; } = TimeSpan.FromMinutes(5);

    /// <summary>Hangfire runtime: worker count (null = Hangfire's default).</summary>
    public int? HangfireWorkers { get; private set; }

    /// <summary>Hangfire runtime: delayed-job scheduler polling interval (null = Hangfire's default of 15 s).</summary>
    public TimeSpan? HangfireSchedulePolling { get; private set; }

    /// <summary>Hangfire.SqlServer <c>SlidingInvisibilityTimeout</c> (null = Hangfire's default, 5 min): how long a job fetched by a dead worker stays invisible before another server re-fetches it.</summary>
    public TimeSpan? HangfireInvisibility { get; private set; }

    /// <summary>crash-recovery / multi-replica: runs to drive.</summary>
    public int? ScenarioRuns { get; private set; }

    /// <summary>deploy-mid-run: start every new replica before the old ones stop (Kubernetes' default), instead of one by one.</summary>
    public bool Surge { get; private set; }

    /// <summary>deploy-mid-run: the flows are pinned (<c>UseManifestPinning</c>), so every run finishes on the steps it started with.</summary>
    public bool Pinned { get; private set; }

    /// <summary>crash-recovery: replica kills.</summary>
    public int Kills { get; private set; } = 6;

    /// <summary>Worker-process role (internal): <c>worker</c> hosts flows for a coordinator and blocks.</summary>
    public string? Role { get; private set; }

    /// <summary>Worker-process role: replica number.</summary>
    public int ReplicaId { get; private set; }

    /// <summary>Worker-process role: which flow set to host (<c>crash</c> or <c>mixed</c>).</summary>
    public string WorkerFlows { get; private set; } = "crash";

    /// <summary><c>FlowSignalOptions.IndefiniteParkInterval</c> override (null = library default, 24 h).</summary>
    public TimeSpan? ParkInterval { get; private set; }

    /// <summary>Worker-process role: manifest generation to host (1 = original, 2 = the "deployed" change).</summary>
    public int ManifestVersion { get; private set; } = 1;

    /// <summary>Service Bus runtime: connection string (emulator or namespace).</summary>
    public string? ServiceBusConnectionString { get; private set; }

    /// <summary><c>--servicebus</c> as it was given; workers get this and not the connection string, so that the key of a real namespace is in no command line and no report.</summary>
    public string? ServiceBusArgument { get; private set; }

    /// <summary>Whether <see cref="ServiceBusConnectionString"/> is the emulator, which takes no management operations.</summary>
    public bool IsServiceBusEmulator => ServiceBusConnectionString?.Contains("UseDevelopmentEmulator=true", StringComparison.OrdinalIgnoreCase) ?? false;

    /// <summary>The raw arguments, echoed into every report.</summary>
    public IReadOnlyList<string> RawArgs { get; private set; } = [];

    /// <summary>Usage text printed for <c>--help</c> and on a parse error.</summary>
    public const string Usage = """
        FlowOrchestrator stress harness

        dotnet run -c Release --project tests/stress/FlowOrchestrator.StressHarness -- [options]

          --scenario <name|all>     throughput | foreach-scaling | signal-flood | client-disconnect |
                                    crash-recovery | multi-replica-correctness | long-wait |
                                    deploy-mid-run | cron-schedules | store-outage | all   (comma-separated ok)
          --backend <b>             inmemory | sqlserver | postgresql           (default inmemory)
          --runtime <r>             inmemory | hangfire | servicebus            (default inmemory)
          --replicas <n>            hosts sharing the backend                   (default 1)
          --duration <s|30s|2m>     throughput: closed loop for this long instead of --runs
          --out <dir>               report directory (default artifacts/stress/<utc-timestamp>)
          --connection-string <cs>  required for sqlserver / postgresql
          --seed <n>                random seed (default 20261124)

          throughput:        --runs 20000 --warmup-runs 200 --concurrency 64 --steps 10 [--bare]
          foreach-scaling:   --sizes 100,250,500,1000,2000 --limits 1,16 --body-steps 2 --repeat 3 --flat-ratio 1.3
          signal-flood:      --parked 100,1000,5000 --duplicates 2 --concurrency 64
          client-disconnect: --requests 600 --body-kib 64 --abort-fraction 0.6 --concurrency 64
          crash-recovery:    --replicas 3 --scenario-runs 300 --kills 6 --hangfire-invisibility 60s   (sqlserver + hangfire)
          multi-replica-correctness: --replicas 3 --scenario-runs 1000              (sqlserver|postgresql + hangfire|servicebus)
          long-wait:         --scenario-runs 20 (per group) --park-interval 20s             (any database backend, any runtime)
          deploy-mid-run:    --scenario-runs 10 (per variant) [--surge] [--pinned]          (any database backend, any runtime)
          cron-schedules:    --replicas 3                                                    (hangfire|servicebus)
          store-outage:      --replicas 3 --scenario-runs 240                                (any database backend + hangfire|servicebus)
          service bus:       --runtime servicebus --servicebus "<connection string>" or @<file that holds it>; --role sb-config --out <Config.json>
          common:            --settle-timeout 300 (seconds) --hangfire-workers <n> --hangfire-schedule-poll-ms <ms>
                             --hangfire-invisibility <duration>
        """;

    /// <summary>Parses <paramref name="args"/>; throws <see cref="ArgumentException"/> with a readable message on bad input.</summary>
    /// <param name="args">Process arguments.</param>
    /// <returns>The parsed options, or <see langword="null"/> when <c>--help</c> was requested.</returns>
    public static HarnessOptions? Parse(string[] args)
    {
        var o = new HarnessOptions { RawArgs = args };
        string scenario = "all";
        string? output = null;

        for (var i = 0; i < args.Length; i++)
        {
            var flag = args[i];
            if (flag is "-h" or "--help" or "-?")
            {
                return null;
            }

            string Next()
            {
                if (i + 1 >= args.Length)
                {
                    throw new ArgumentException($"{flag} expects a value.");
                }

                return args[++i];
            }

            switch (flag)
            {
                case "--scenario": scenario = Next(); break;
                case "--backend": o.Backend = ParseBackend(Next()); break;
                case "--runtime": o.Runtime = ParseRuntime(Next()); break;
                case "--replicas": o.Replicas = PositiveInt(flag, Next()); break;
                case "--duration": o.Duration = ParseDuration(flag, Next()); break;
                case "--out": output = Next(); break;
                case "--connection-string": o.ConnectionString = Next(); break;
                case "--seed": o.Seed = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--runs": o.Runs = PositiveInt(flag, Next()); break;
                case "--warmup-runs": o.WarmupRuns = NonNegativeInt(flag, Next()); break;
                case "--concurrency": o.Concurrency = PositiveInt(flag, Next()); break;
                case "--steps": o.LinearSteps = PositiveInt(flag, Next()); break;
                case "--bare": o.Bare = true; break;
                case "--sizes": o.Sizes = IntList(flag, Next()); break;
                case "--limits": o.Limits = IntList(flag, Next()); break;
                case "--body-steps": o.BodySteps = PositiveInt(flag, Next()); break;
                case "--repeat": o.Repeat = PositiveInt(flag, Next()); break;
                case "--flat-ratio": o.FlatRatio = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--parked": o.ParkedRuns = IntList(flag, Next()); break;
                case "--duplicates": o.Duplicates = NonNegativeInt(flag, Next()); break;
                case "--requests": o.Requests = PositiveInt(flag, Next()); break;
                case "--body-kib": o.BodyKiB = PositiveInt(flag, Next()); break;
                case "--abort-fraction": o.AbortFraction = Math.Clamp(double.Parse(Next(), CultureInfo.InvariantCulture), 0, 1); break;
                case "--settle-timeout": o.SettleTimeout = ParseDuration(flag, Next()); break;
                case "--hangfire-workers": o.HangfireWorkers = PositiveInt(flag, Next()); break;
                case "--hangfire-schedule-poll-ms": o.HangfireSchedulePolling = TimeSpan.FromMilliseconds(PositiveInt(flag, Next())); break;
                case "--hangfire-invisibility": o.HangfireInvisibility = ParseDuration(flag, Next()); break;
                case "--scenario-runs": o.ScenarioRuns = PositiveInt(flag, Next()); break;
                case "--surge": o.Surge = true; break;
                case "--pinned": o.Pinned = true; break;
                case "--kills": o.Kills = NonNegativeInt(flag, Next()); break;
                case "--role": o.Role = Next(); break;
                case "--park-interval": o.ParkInterval = ParseDuration(flag, Next()); break;
                case "--manifest-version": o.ManifestVersion = PositiveInt(flag, Next()); break;
                case "--servicebus":
                    o.ServiceBusArgument = Next();
                    o.ServiceBusConnectionString = o.ServiceBusArgument.StartsWith('@') ? File.ReadAllText(o.ServiceBusArgument[1..]).Trim() : o.ServiceBusArgument;
                    break;
                case "--replica-id": o.ReplicaId = NonNegativeInt(flag, Next()); break;
                case "--worker-flows": o.WorkerFlows = Next(); break;
                default: throw new ArgumentException($"Unknown option '{flag}'.");
            }
        }

        var selected = new List<string>();
        foreach (var part in scenario.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(part, "all", StringComparison.OrdinalIgnoreCase))
            {
                selected.AddRange(AllScenarios);
                continue;
            }

            var match = Array.Find(AllScenarios, s => string.Equals(s, part, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"Unknown scenario '{part}'. Known: {string.Join(", ", AllScenarios)}.");
            selected.Add(match);
        }

        o.Scenarios = selected.Distinct(StringComparer.Ordinal).ToList();

        if (o.Backend != Backend.InMemory && string.IsNullOrWhiteSpace(o.ConnectionString))
        {
            throw new ArgumentException($"--backend {o.Backend.ToString().ToLowerInvariant()} requires --connection-string.");
        }

        if (o.Replicas > 1 && o.Backend == Backend.InMemory)
        {
            throw new ArgumentException("--replicas > 1 needs a shared backend (sqlserver or postgresql); InMemory state is per process.");
        }

        o.OutputDirectory = Path.GetFullPath(output
            ?? Path.Join("artifacts", "stress", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)));
        return o;
    }

    /// <summary>Copy with scenario-chosen Hangfire overrides (only the given values change).</summary>
    /// <param name="hangfireInvisibility">New SlidingInvisibilityTimeout.</param>
    /// <param name="hangfireSchedulePolling">New delayed-job polling interval.</param>
    /// <param name="manifestVersion">New worker manifest generation.</param>
    /// <param name="parkInterval">New WaitForSignal safety-net park interval.</param>
    /// <returns>The copy.</returns>
    public HarnessOptions With(TimeSpan? hangfireInvisibility = null, TimeSpan? hangfireSchedulePolling = null, int? manifestVersion = null, TimeSpan? parkInterval = null)
    {
        var copy = (HarnessOptions)MemberwiseClone();
        if (manifestVersion is { } mv)
        {
            copy.ManifestVersion = mv;
        }

        if (parkInterval is { } pi)
        {
            copy.ParkInterval = pi;
        }

        if (hangfireInvisibility is { } inv)
        {
            copy.HangfireInvisibility = inv;
        }

        if (hangfireSchedulePolling is { } poll)
        {
            copy.HangfireSchedulePolling = poll;
        }

        return copy;
    }

    private static Backend ParseBackend(string value) => value.ToLowerInvariant() switch
    {
        "inmemory" or "in-memory" => Backend.InMemory,
        "sqlserver" or "mssql" => Backend.SqlServer,
        "postgresql" or "postgres" or "pg" => Backend.PostgreSql,
        _ => throw new ArgumentException($"Unknown backend '{value}'."),
    };

    private static RuntimeKind ParseRuntime(string value) => value.ToLowerInvariant() switch
    {
        "inmemory" or "in-memory" => RuntimeKind.InMemory,
        "hangfire" => RuntimeKind.Hangfire,
        "servicebus" or "service-bus" => RuntimeKind.ServiceBus,
        _ => throw new ArgumentException($"Unknown runtime '{value}'."),
    };

    private static int PositiveInt(string flag, string value)
    {
        var n = int.Parse(value, CultureInfo.InvariantCulture);
        return n > 0 ? n : throw new ArgumentException($"{flag} must be > 0.");
    }

    private static int NonNegativeInt(string flag, string value)
    {
        var n = int.Parse(value, CultureInfo.InvariantCulture);
        return n >= 0 ? n : throw new ArgumentException($"{flag} must be >= 0.");
    }

    private static List<int> IntList(string flag, string value)
    {
        var list = new List<int>();
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            list.Add(PositiveInt(flag, part));
        }

        return list.Count > 0 ? list : throw new ArgumentException($"{flag} needs at least one value.");
    }

    private static TimeSpan ParseDuration(string flag, string value)
    {
        var v = value.Trim().ToLowerInvariant();
        double n;
        if (v.EndsWith("ms", StringComparison.Ordinal) && double.TryParse(v[..^2], CultureInfo.InvariantCulture, out n)) return TimeSpan.FromMilliseconds(n);
        if (v.EndsWith('s') && double.TryParse(v[..^1], CultureInfo.InvariantCulture, out n)) return TimeSpan.FromSeconds(n);
        if (v.EndsWith('m') && double.TryParse(v[..^1], CultureInfo.InvariantCulture, out n)) return TimeSpan.FromMinutes(n);
        if (double.TryParse(v, CultureInfo.InvariantCulture, out n)) return TimeSpan.FromSeconds(n);
        throw new ArgumentException($"{flag}: cannot parse duration '{value}'.");
    }
}
