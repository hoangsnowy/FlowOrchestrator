using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.HealthChecks;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Dashboard;
using FlowOrchestrator.Dashboard.Webhooks;
using FlowOrchestrator.Hangfire;
using FlowOrchestrator.InMemory;
using FlowOrchestrator.PostgreSQL;
using FlowOrchestrator.ServiceBus;
using FlowOrchestrator.SqlServer;
using FlowOrchestrator.SampleApp;
using FlowOrchestrator.SampleApp.Flows;
using FlowOrchestrator.SampleApp.Steps;
using Hangfire;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Hangfire.SqlServer;
using OpenTelemetry.Trace;
using OpenTelemetry.Metrics;

// Short-circuit `--export-mermaid <flowId|flowName>` before standing up the host.
if (MermaidExportCli.TryHandle(args, out var exitCode))
{
    return exitCode;
}

var builder = WebApplication.CreateBuilder(args);

// ── Storage backend selection ─────────────────────────────────────────────────
// Set via FLOW_STORAGE environment variable (injected by Aspire):
//   "sqlserver"  — SQL Server for both Hangfire and FlowOrchestrator storage
//   "postgresql" — PostgreSQL for FlowOrchestrator; Hangfire.InMemory
//   "inmemory"   — fully in-process, no external dependencies (default)
var storageBackend = builder.Configuration["FLOW_STORAGE"] ?? "inmemory";

// ── Runtime selection ─────────────────────────────────────────────────────────
// Set via RUNTIME environment variable:
//   "hangfire"   — IBackgroundJobClient drives step dispatch; cron via RecurringJobManager (default).
//   "inmemory"   — Channel<T> drives step dispatch in-process; cron via PeriodicTimer.
//   "servicebus" — Azure Service Bus topic + per-flow subscription; cron via self-perpetuating
//                  scheduled messages on a dedicated queue.
// Storage and runtime are independent: any RUNTIME × FLOW_STORAGE combination is valid.
var runtime = (builder.Configuration["RUNTIME"] ?? "hangfire").ToLowerInvariant();
var useHangfireRuntime = runtime == "hangfire";
var useServiceBusRuntime = runtime == "servicebus";

// Connection string for the Service Bus runtime. Aspire injects ConnectionStrings__ServiceBus
// when the AppHost wires the SB emulator resource via WithReference("servicebus").
var serviceBusConnStr = builder.Configuration.GetConnectionString("ServiceBus");

var sqlConnStr = builder.Configuration.GetConnectionString("FlowOrchestrator");
var pgConnStr  = builder.Configuration.GetConnectionString("FlowOrchestratorPg");

// ── Hangfire (only when runtime=hangfire) ────────────────────────────────────
if (useHangfireRuntime)
{
    builder.Services.AddHangfire(config =>
    {
        config.SetDataCompatibilityLevel(CompatibilityLevel.Version_170)
              .UseSimpleAssemblyNameTypeSerializer()
              .UseRecommendedSerializerSettings();

        if (storageBackend == "sqlserver" && sqlConnStr is not null)
            config.UseSqlServerStorage(sqlConnStr, new SqlServerStorageOptions());
        else
            config.UseInMemoryStorage();
    });

    builder.Services.AddHangfireServer();
}

// ── FlowOrchestrator ──────────────────────────────────────────────────────────
// Sample flows covering the full feature matrix:
//
//   HelloWorldFlow          — minimal cron-scheduled health-check (all backends)
//   ShipmentTrackingFlow    — poll a carrier tracking API (all backends)
//   PaymentEventFlow        — receive payment gateway webhooks (all backends)
//   OrderFulfillmentFlow    — fetch pending orders → call WMS API with polling
//                             (SQL Server only — requires the Orders business table)
//
// vNext additions:
//   OrderBatchFlow          — M1.4 ForEach loop, M1.1 parallel fan-out within ForEach,
//                             M2.3 idempotency via "Idempotency-Key" header (all backends)
//   ParallelHealthCheckFlow — M1.1 DAG multiple entry steps, M1.2 all-of join with
//                             partial failure tolerance, M1.3 graph validation (all backends)
builder.Services.AddFlowOrchestrator(options =>
{
    if (storageBackend == "sqlserver" && sqlConnStr is not null)
    {
        options.UseSqlServer(sqlConnStr);
        // Persist webhook DLQ + replay nonces in SQL Server so the dashboard
        // "Webhooks" tab keeps history across restarts (and across replicas).
        options.AddSqlServerWebhookHardening(sqlConnStr);
    }
    else if (storageBackend == "postgresql" && pgConnStr is not null)
    {
        options.UsePostgreSql(pgConnStr);
        options.AddPostgreSqlWebhookHardening(pgConnStr);
    }
    else
    {
        options.UseInMemory();
        // Webhook DLQ + replay store stay in-memory by default (single
        // process only — entries are lost when the host restarts).
    }

    if (useHangfireRuntime)
    {
        options.UseHangfire();
    }
    else if (useServiceBusRuntime)
    {
        if (string.IsNullOrWhiteSpace(serviceBusConnStr))
        {
            throw new InvalidOperationException(
                "RUNTIME=servicebus requires ConnectionStrings:ServiceBus. " +
                "Either set it in appsettings or run via the AppHost which wires the SB emulator.");
        }
        options.UseAzureServiceBusRuntime(sb =>
        {
            sb.ConnectionString = serviceBusConnStr!;
            // Emulator does NOT support administrative entity creation — provision via Config.json.
            // For Azure cloud namespaces, flip this to true (or leave to IaC).
            sb.AutoCreateTopology = builder.Configuration.GetValue("SERVICEBUS_AUTO_CREATE_TOPOLOGY", false);
        });
    }
    else
    {
        options.UseInMemoryRuntime();
    }

    // ── M1.5: Persistent schedule overrides ───────────────────────────────────
    // When true, cron overrides written via the dashboard or API survive process
    // restarts. FlowSyncHostedService loads them from IFlowScheduleStateStore on
    // startup instead of reverting to the manifest cron expression.
    options.Scheduler.PersistOverrides = true;

    // ── M2.2: Default run timeout ─────────────────────────────────────────────
    // Runs that have not completed within this window are marked as TimedOut.
    // Set per-flow via IFlowRunControlStore.SetTimeoutAsync for finer control.
    // Null = no timeout enforced at the framework level.
    options.RunControl.DefaultRunTimeout = TimeSpan.FromMinutes(10);

    // ── M2.3: Idempotency header ──────────────────────────────────────────────
    // When set, webhook and manual triggers extract this header value and pass it
    // to IFlowRunControlStore.TryRegisterIdempotencyKeyAsync. A second request
    // with the same key returns the existing RunId without creating a new run.
    // OrderBatchFlow demonstrates this with "Idempotency-Key: batch-2026-04-19-001".
    options.RunControl.IdempotencyHeaderName = "Idempotency-Key";

    // ── M2.6: Run-data retention ──────────────────────────────────────────────
    // FlowRetentionHostedService sweeps IFlowRetentionStore on the configured
    // interval, deleting runs (and their step/attempt/output records) older than
    // DataTtl. Disabled by default; enable here for production deployments.
    options.Retention.Enabled = true;
    options.Retention.DataTtl = TimeSpan.FromDays(30);

    // ── M2.5: Observability ───────────────────────────────────────────────────
    // EnableOpenTelemetry — activates FlowOrchestratorTelemetry ActivitySource
    //   and Meter; wire up AddOpenTelemetry() + AddFlowOrchestratorInstrumentation()
    //   in production to export spans/metrics to your observability backend.
    //   (The dashboard's run timeline needs no option: it is derived from the
    //   run's step attempts.)
    options.Observability.EnableOpenTelemetry = true;

    // ── Flow registrations ────────────────────────────────────────────────────
    options.AddFlow<HelloWorldFlow>();
    options.AddFlow<ShipmentTrackingFlow>();
    options.AddFlow<PaymentEventFlow>();

    // v1.25 enterprise webhook hardening sample — GitHub-style HMAC with
    // replay protection, rate limit, and IP allowlist preset.
    options.AddFlow<WebhookEnterpriseSampleFlow>();

    // M1.4 ForEach + M2.3 Idempotency demo — available on all storage backends.
    options.AddFlow<OrderBatchFlow>();

    // M1.1 Parallel fan-out + M1.2 All-of join + M1.3 Validation demo.
    options.AddFlow<ParallelHealthCheckFlow>();

    // Skipped-step visual demo — a payment flow where validate_payment always fails,
    // charge_customer gets Skipped, handle_decline runs, send_receipt always runs.
    options.AddFlow<ConditionalSkipDemoFlow>();

    // Skip variants demo — shows both a middle skip (chain continues) and an end skip (dead-end).
    options.AddFlow<SkipVariantsDemoFlow>();

    // Dead-end skip demo — entry crashes, all downstream Skipped → run-level status = Failed.
    options.AddFlow<DeadEndSkipDemoFlow>();

    // Final-step skip demo — happy path succeeds; the final error-handler leaf is Skipped
    // because it was never needed → run-level status = Succeeded.
    options.AddFlow<FinalStepSkipDemoFlow>();

    // When-condition demo — two mutually-exclusive branches gated by @triggerBody().amount.
    // Trigger with { "amount": 1500 } → high_value_approve runs; { "amount": 500 } → auto_approve runs.
    options.AddFlow<AmountThresholdFlow>();

    // WaitForSignal demo — submit_request → wait_for_approval (parked) → notify_approver.
    // Drive it by clicking "Send Signal" on the parked step in the dashboard, or POSTing to
    // /flows/api/runs/{runId}/signals/approval with a JSON body like {"approver":"manager"}.
    options.AddFlow<ApprovalWorkflowFlow>();

    // Issue #169 / v1.30.1 loop-completion-barrier demo — a robot-driven warehouse scan whose
    // ForEach parks mid-iteration on WaitForSignal and whose callback step may only run after
    // the LAST location is scanned. RobotSimulatorHostedService plays the robot, so a single
    // trigger plays the whole job out on the dashboard with no manual signalling.
    options.AddFlow<WarehouseRobotFlow>();

    // Provider webhook flows driven by the e2e webhook matrix (.claude/skills/e2e/e2e-webhooks.sh):
    // each one is configured the way an operator would wire that provider, so the e2e can send
    // byte-for-byte what GitHub / Stripe / Slack / Twilio / Teams / Standard Webhooks send.
    options.AddFlow<GitHubWebhookFlow>();
    options.AddFlow<StripeWebhookFlow>();
    options.AddFlow<SlackWebhookFlow>();
    options.AddFlow<TwilioWebhookFlow>();
    options.AddFlow<TeamsWebhookFlow>();
    options.AddFlow<StandardWebhooksFlow>();
    options.AddFlow<SharedSecretWebhookFlow>();
    options.AddFlow<RateLimitedWebhookFlow>();
    options.AddFlow<IpAllowListWebhookFlow>();

    if (storageBackend == "sqlserver")
        options.AddFlow<OrderFulfillmentFlow>();

    // An approval can wait for days, and must not get other steps because of a deploy meanwhile. The other flows follow the latest manifest.
    options.UseManifestPinning(pin => pin.Pin<ApprovalWorkflowFlow>());
});

// ── Step handlers ─────────────────────────────────────────────────────────────
builder.Services.AddStepHandler<LogMessageStepHandler>("LogMessage");
builder.Services.AddStepHandler<CallExternalApiStep>("CallExternalApi");
builder.Services.AddStepHandler<SerializeProbeStep>("SerializeProbe");

builder.Services.AddStepHandler<SimulatedFailureStep>("SimulatedFailure");

// M1.4 ForEach child handler — processes a single order item per loop iteration.
// Reads __loopItem (order ID) and __loopIndex injected by ForEachStepHandler at runtime.
// Used by OrderBatchFlow → process_orders scope → validate_order step.
builder.Services.AddStepHandler<ProcessOrderItemStep>("ProcessOrderItem");

// WarehouseRobotFlow handlers — camera capture inside the ForEach scope, robot-controller
// callback after the loop's completion barrier settles.
builder.Services.AddStepHandler<OpenCameraStep>("OpenCamera");
builder.Services.AddStepHandler<RobotCallbackStep>("RobotCallback");

// The simulated robot that drives WarehouseRobotFlow end-to-end. Reads only public storage
// abstractions and signals via IFlowSignalDispatcher — the same surface a real robot-controller
// integration would use. Set ROBOT_SIMULATOR=false to drive signals manually instead.
if (builder.Configuration.GetValue("ROBOT_SIMULATOR", true))
{
    builder.Services.AddHostedService<RobotSimulatorHostedService>();
}

// QueryDatabaseStep / SaveResultStep / SampleDataMigrator depend on the Orders
// business table which only exists in the SQL Server instance.
if (storageBackend == "sqlserver" && sqlConnStr is not null)
{
    builder.Services.AddStepHandler<QueryDatabaseStep>("QueryDatabase");
    builder.Services.AddStepHandler<SaveResultStep>("SaveResult");
    builder.Services.AddSingleton(new DbConnectionFactory(sqlConnStr));
    builder.Services.AddHostedService(sp =>
        new SampleDataMigrator(sqlConnStr, sp.GetRequiredService<ILogger<SampleDataMigrator>>()));
}

builder.Services.AddHttpClient("ExternalApi", client =>
{
    client.BaseAddress = new Uri("https://jsonplaceholder.typicode.com");
    client.Timeout = TimeSpan.FromSeconds(30);
});

// ── OpenTelemetry ─────────────────────────────────────────────────────────────
// When running under Aspire, OTEL_EXPORTER_OTLP_ENDPOINT is injected automatically
// and spans/metrics appear in the Aspire Dashboard. Standalone, set the env var to
// point at any OTLP-compatible backend (Jaeger, Grafana, etc.).
// OTel: console exporter prints spans/metrics to stdout for local development; OTLP exporter
// forwards to whatever backend OTEL_EXPORTER_OTLP_ENDPOINT points at (Aspire Dashboard, Jaeger,
// Tempo, …). Both can run concurrently — production typically keeps only the OTLP exporter.
var enableConsoleExporter = builder.Configuration.GetValue("OBSERVABILITY_CONSOLE", true);

// One call (FlowOrchestrator.OpenTelemetry): traces + metrics + logs, logs with IncludeScopes so every
// line inside a run carries RunId / FlowId / FlowName / StepKey / StepType / TriggerKey / Attempt as
// attributes, all exported over OTLP whenever OTEL_EXPORTER_OTLP_ENDPOINT is set.
builder.AddFlowOrchestratorOpenTelemetry(o =>
{
    o.ServiceName = "FlowOrchestrator.SampleApp";
    o.ConfigureTracing = t =>
    {
        t.AddAspNetCoreInstrumentation();
        if (enableConsoleExporter) t.AddConsoleExporter();
    };
    o.ConfigureMetrics = m =>
    {
        m.AddAspNetCoreInstrumentation();
        if (enableConsoleExporter) m.AddConsoleExporter();
    };
});

builder.Services.AddFlowDashboard(builder.Configuration);

// v1.25 webhook hardening pipeline. Every gate runs (HMAC signature → IP allowlist → rate limit →
// replay → body cap) and writes to the DLQ + dashboard "Webhooks" tab. The mode defaults to Audit
// (violations recorded, endpoint still answers 2xx) so a standalone sample does not break a
// publisher during a dry run; the AppHost sets Webhooks__EnforcementMode=Enforce on every instance
// so the e2e webhook matrix can assert real 401 / 403 / 409 / 429 answers.
var webhookEnforcement = Enum.TryParse<WebhookEnforcementMode>(builder.Configuration["Webhooks:EnforcementMode"], ignoreCase: true, out var configuredMode)
    ? configuredMode
    : WebhookEnforcementMode.Audit;
builder.Services.PostConfigure<FlowDashboardOptions>(opts => opts.UseWebhookSecurity(sec =>
{
    // Twilio signs with HMAC-SHA1 by default; without this every genuine Twilio delivery is refused.
    sec.AllowLegacySha1();
    sec.UseEnforcementMode(webhookEnforcement)
       .UseMaxBodyBytes(1_048_576)
       .UseReplayProtection(toleranceSeconds: 300)
       .UseRateLimit(permitsPerSecond: 50, burstSize: 100, perIp: true)
       .UseForwardedHeaders(depth: 1);
}));

// Optional single sign-on through Keycloak (the AppHost turns it on for the PostgreSQL instance by
// setting Keycloak__Authority). Basic Auth from appsettings.json stays enabled alongside it: a request
// carrying valid Basic credentials still gets in, a browser without them is sent to Keycloak.
var keycloakAuthority = builder.Configuration["Keycloak:Authority"];
var useKeycloak = !string.IsNullOrWhiteSpace(keycloakAuthority);
if (useKeycloak)
{
    var keycloakClientId = builder.Configuration["Keycloak:ClientId"] ?? "flow-dashboard";
    builder.Services
        .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddCookie(o =>
        {
            o.Cookie.Name = "flow-dashboard";
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Lax;
            o.ExpireTimeSpan = TimeSpan.FromHours(8);
            o.SlidingExpiration = true;
        })
        .AddOpenIdConnect("oidc", o =>
        {
            o.Authority = keycloakAuthority;
            o.ClientId = keycloakClientId;
            o.ClientSecret = builder.Configuration["Keycloak:ClientSecret"];   // null for the public demo client
            o.ResponseType = OpenIdConnectResponseType.Code;
            o.UsePkce = true;
            o.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            o.CallbackPath = "/flows/signin-oidc";
            o.SignedOutCallbackPath = "/flows/signout-callback-oidc";
            // Keeps the id_token in the auth cookie so sign-out sends it as id_token_hint. Without it Keycloak
            // rejects the logout request ("Missing parameters: id_token_hint"): the local cookie is gone but
            // the Keycloak session survives, and the next visit signs the user straight back in.
            o.SaveTokens = true;
            o.Events.OnRedirectToIdentityProviderForSignOut = context =>
            {
                // Belt and braces for an expired / missing id_token: Keycloak accepts client_id instead and
                // asks the user to confirm the logout.
                context.ProtocolMessage.ClientId ??= keycloakClientId;
                return Task.CompletedTask;
            };
            o.MapInboundClaims = false;
            o.TokenValidationParameters.NameClaimType = "preferred_username";
            o.TokenValidationParameters.RoleClaimType = "roles";
            // The local Keycloak container serves plain HTTP; never relax this outside Development.
            o.RequireHttpsMetadata = !builder.Environment.IsDevelopment();
        });
    // Keycloak access tokens carry realm_access / resource_access objects; map them to role claims.
    builder.Services.AddFlowDashboardKeycloakRoles(keycloakClientId);
    builder.Services.PostConfigure<FlowDashboardOptions>(opts =>
    {
        opts.Authorization.AuthenticationScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        opts.Authorization.ChallengeScheme = "oidc";
    });
}

// Storage-reachability probe so a load balancer can drop traffic when the flow store is down.
builder.Services
    .AddHealthChecks()
    .AddFlowOrchestratorHealthChecks();

var app = builder.Build();

app.UseStaticFiles();
// Handles the OIDC callback (/flows/signin-oidc) and sign-out callback.
if (useKeycloak)
    app.UseAuthentication();
if (useHangfireRuntime)
    app.UseHangfireDashboard("/hangfire");
app.MapFlowDashboard("/flows");
app.MapHealthChecks("/health");

app.MapGet("/", () =>
    $"OrderHub [runtime={runtime}, storage={storageBackend}] is running. Visit /flows for the dashboard.");

app.Run();

return 0;
