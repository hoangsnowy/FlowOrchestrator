using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.Dashboard;
using FlowOrchestrator.Hangfire;
using FlowOrchestrator.InMemory;
using FlowOrchestrator.PostgreSQL;
using FlowOrchestrator.ServiceBus;
using FlowOrchestrator.SqlServer;
using Hangfire.PostgreSql;
using FlowOrchestrator.StressHarness.Cli;
using FlowOrchestrator.StressHarness.Flows;
using FlowOrchestrator.StressHarness.Instrumentation;
using Hangfire;
using Hangfire.SqlServer;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FlowOrchestrator.StressHarness.Hosting;

/// <summary>Every instrument one host reports into. Shared across replicas when a scenario runs several.</summary>
internal sealed class Instruments
{
    /// <summary>Store round trips / rows / time.</summary>
    public StoreCallCounter Store { get; } = new();

    /// <summary>Engine overhead per <c>RunStepAsync</c>.</summary>
    public EngineStepTimer Engine { get; } = new();

    /// <summary><c>run.completed</c> → per-run completion.</summary>
    public RunCompletionTracker Runs { get; } = new();

    /// <summary>Handler executions per (run, step).</summary>
    public ExecutionLedger Ledger { get; } = new();

    /// <summary>Warning+ log entries.</summary>
    public LogCapture Logs { get; } = new();

    /// <summary>Server-side HTTP view: in-flight requests, final status codes, escaped exceptions.</summary>
    public RequestTap Http { get; } = new();

    /// <summary>Clears every instrument (after warm-up).</summary>
    public void Reset()
    {
        Store.Reset();
        Engine.Reset();
        Runs.Reset();
        Ledger.Reset();
        Logs.Reset();
        Http.Reset();
    }
}

/// <summary>Per-host knobs a scenario chooses.</summary>
/// <param name="Flows">Flows to register.</param>
/// <param name="DecorateStores">Wrap the storage interfaces in counting decorators.</param>
/// <param name="ConnectionString">Database for this host (a fresh one per measurement); <see langword="null"/> = <c>--connection-string</c>.</param>
/// <param name="ConfigureServices">Extra registrations (worker handlers, durable ledger).</param>
/// <param name="Urls">Kestrel URL; defaults to an ephemeral loopback port.</param>
internal sealed record HostProfile(
    IReadOnlyList<StressFlow> Flows,
    bool DecorateStores = true,
    string? ConnectionString = null,
    Action<IServiceCollection>? ConfigureServices = null,
    string Urls = "http://127.0.0.1:0");

/// <summary>
/// One FlowOrchestrator host — a real <see cref="WebApplication"/> on Kestrel bound to
/// <c>127.0.0.1:0</c>, with the dashboard API mapped, so HTTP scenarios go through real sockets and
/// a client abort is a real <c>RequestAborted</c>, not a TestServer simulation.
/// </summary>
internal sealed class HarnessHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    private HarnessHost(WebApplication app, Uri baseAddress, Instruments instruments)
    {
        _app = app;
        BaseAddress = baseAddress;
        Instruments = instruments;
    }

    /// <summary>Root URL of the host (<c>http://127.0.0.1:{port}/</c>).</summary>
    public Uri BaseAddress { get; }

    /// <summary>The instruments this host reports into.</summary>
    public Instruments Instruments { get; }

    /// <summary>The host's root service provider.</summary>
    public IServiceProvider Services => _app.Services;

    /// <summary>Builds and starts a host.</summary>
    /// <param name="options">Command line.</param>
    /// <param name="profile">Flows and decoration choice.</param>
    /// <param name="instruments">Instruments to report into.</param>
    /// <param name="ct">Cancellation for startup.</param>
    /// <returns>The started host.</returns>
    public static async Task<HarnessHost> StartAsync(HarnessOptions options, HostProfile profile, Instruments instruments, CancellationToken ct)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [],
            // Production on purpose: no developer exception page swallowing/reformatting errors, and
            // the dashboard's anonymous-access rules are the ones a real deployment gets.
            EnvironmentName = Environments.Production,
            ContentRootPath = AppContext.BaseDirectory,
        });

        builder.WebHost.UseUrls(profile.Urls);
        var connectionString = profile.ConnectionString ?? options.ConnectionString;
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(instruments.Logs);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        var services = builder.Services;
        services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(15));

        if (options.Runtime == RuntimeKind.Hangfire)
        {
            services.AddHangfire(c =>
            {
                c.SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
                 .UseSimpleAssemblyNameTypeSerializer()
                 .UseRecommendedSerializerSettings();
                if (options.Backend == Backend.SqlServer)
                {
                    var storage = new SqlServerStorageOptions();
                    if (options.HangfireInvisibility is { } invisibility)
                    {
                        storage.SlidingInvisibilityTimeout = invisibility;
                    }

                    c.UseSqlServerStorage(connectionString, storage);
                }
                else if (options.Backend == Backend.PostgreSql)
                {
                    // Harness-only package (Hangfire.PostgreSql): shared job storage so replicas on
                    // PostgreSQL can redeliver each other's work. Its InvisibilityTimeout default is 30 min.
                    var pgStorage = new global::Hangfire.PostgreSql.PostgreSqlStorageOptions { PrepareSchemaIfNecessary = true };
                    if (options.HangfireInvisibility is { } pgInvisibility)
                    {
                        pgStorage.InvisibilityTimeout = pgInvisibility;
                        // Hangfire.PostgreSql's job lock outlives a killed process until DistributedLockTimeout
                        // (default 10 min) expires, so a re-fetched job waits on it. The 2.0 startup warning tells
                        // users to keep DistributedLockTimeout <= InvisibilityTimeout; the harness follows it.
                        pgStorage.DistributedLockTimeout = pgInvisibility;
                    }

                    c.UsePostgreSqlStorage(o => o.UseNpgsqlConnection(connectionString), pgStorage);
                }
                else
                {
                    c.UseInMemoryStorage();
                }
            });
            services.AddHangfireServer(o =>
            {
                if (options.HangfireWorkers is { } workers)
                {
                    o.WorkerCount = workers;
                }

                if (options.HangfireSchedulePolling is { } poll)
                {
                    o.SchedulePollingInterval = poll;
                }
            });
        }

        services.AddFlowOrchestrator(fo =>
        {
            switch (options.Backend)
            {
                case Backend.InMemory: fo.UseInMemory(); break;
                case Backend.SqlServer: fo.UseSqlServer(connectionString!); break;
                case Backend.PostgreSql: fo.UsePostgreSql(connectionString!); break;
            }

            switch (options.Runtime)
            {
                case RuntimeKind.Hangfire:
                    fo.UseHangfire();
                    break;
                case RuntimeKind.ServiceBus:
                    fo.UseAzureServiceBusRuntime(sb =>
                    {
                        sb.ConnectionString = options.ServiceBusConnectionString
                            ?? throw new InvalidOperationException("--runtime servicebus needs --servicebus <connection string>.");
                        // The emulator rejects management operations; entities come from its Config.json
                        // (see ServiceBusEmulatorConfig). On a real namespace the runtime creates them.
                        sb.AutoCreateTopology = !options.IsServiceBusEmulator;
                    });
                    break;
                default:
                    fo.UseInMemoryRuntime();
                    break;
            }

            if (options.ParkInterval is { } park)
            {
                fo.Signals.IndefiniteParkInterval = park;
            }

            if (options.Pinned)
            {
                fo.UseManifestPinning(pin => pin.PinAll());
            }

            fo.RunControl.IdempotencyHeaderName = "Idempotency-Key";
            fo.Retention.Enabled = false;
            foreach (var flow in profile.Flows)
            {
                fo.Services.AddSingleton<IFlowDefinition>(flow);
            }
        });

        services.AddSingleton(instruments.Ledger);
        services.AddStepHandler<NoOpStepHandler>(NoOpStepHandler.TypeName);
        profile.ConfigureServices?.Invoke(services);

        services.AddFlowDashboard();
        services.PostConfigure<FlowDashboardOptions>(o => o.AllowAnonymousOperators = true);

        // Registered last so it wins over the dashboard's SSE broadcaster. The harness needs
        // run.completed as a logical event; nothing in it consumes SSE.
        services.Replace(ServiceDescriptor.Singleton<IFlowEventNotifier>(instruments.Runs));

        Require(ServiceDecoration.Decorate<IFlowOrchestrator>(services, (_, inner) => new TimingFlowOrchestrator(inner, instruments.Engine)), nameof(IFlowOrchestrator));
        if (profile.DecorateStores)
        {
            var c = instruments.Store;
            Require(ServiceDecoration.Decorate<IFlowRunStore>(services, (_, inner) => new CountingFlowRunStore(inner, c)), nameof(IFlowRunStore));
            Require(ServiceDecoration.Decorate<IFlowRunRuntimeStore>(services, (_, inner) => new CountingFlowRunRuntimeStore(inner, c)), nameof(IFlowRunRuntimeStore));
            Require(ServiceDecoration.Decorate<IFlowRunControlStore>(services, (_, inner) => new CountingFlowRunControlStore(inner, c)), nameof(IFlowRunControlStore));
            Require(ServiceDecoration.Decorate<IOutputsRepository>(services, (_, inner) => new CountingOutputsRepository(inner, c)), nameof(IOutputsRepository));
            Require(ServiceDecoration.Decorate<IFlowSignalStore>(services, (_, inner) => new CountingFlowSignalStore(inner, c)), nameof(IFlowSignalStore));
            Require(ServiceDecoration.Decorate<IFlowStore>(services, (_, inner) => new CountingFlowStore(inner, c)), nameof(IFlowStore));
        }

        var app = builder.Build();
        var tap = instruments.Http;
        app.Use((http, next) => tap.InvokeAsync(http, next));
        app.MapFlowDashboard("/flows");
        await app.StartAsync(ct).ConfigureAwait(false);

        // Startup diagnostics are about the harness's deliberate configuration (an anonymous-operator
        // dashboard in Production logs an Error by design), not about the workload being measured.
        instruments.Logs.Reset();

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault()
            ?? throw new InvalidOperationException("Kestrel did not report a bound address.");
        return new HarnessHost(app, new Uri(address.TrimEnd('/') + "/"), instruments);
    }

    /// <summary>Triggers <paramref name="flow"/> in-process through <see cref="IFlowOrchestrator.TriggerAsync"/> (no HTTP).</summary>
    /// <param name="flow">The flow.</param>
    /// <param name="body">Trigger body; serialised to a <see cref="JsonElement"/> exactly as the HTTP endpoint would hand it over.</param>
    /// <returns>The run id.</returns>
    public async Task<Guid> TriggerAsync(StressFlow flow, object? body)
    {
        var runId = Guid.NewGuid();
        Instruments.Runs.Watch(runId);
        object? data = body is null ? null : JsonSerializer.SerializeToElement(body);
        var ctx = new TriggerContext
        {
            RunId = runId,
            Flow = flow,
            Trigger = new Trigger("manual", "Manual", data),
        };

        await using var scope = _app.Services.CreateAsyncScope();
        var engine = scope.ServiceProvider.GetRequiredService<IFlowOrchestrator>();
        var result = await engine.TriggerAsync(ctx).ConfigureAwait(false) as FlowTriggerResult;
        return result?.RunId ?? throw new InvalidOperationException($"Trigger of {flow.Name} returned no run id.");
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        try
        {
            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await _app.StopAsync(stopCts.Token).ConfigureAwait(false);
        }
        finally
        {
            await _app.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static void Require(int decorated, string service)
    {
        if (decorated == 0)
        {
            throw new InvalidOperationException($"Expected the library to register {service}; nothing to decorate. The harness would silently measure nothing.");
        }
    }
}
