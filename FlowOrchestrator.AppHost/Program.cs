using Aspire.Hosting;
using Aspire.Hosting.Azure;

var builder = DistributedApplication.CreateBuilder(args);

// Path-based registration (Aspire 17). Relative to this AppHost project directory.
const string SampleAppPath = "../samples/FlowOrchestrator.SampleApp/FlowOrchestrator.SampleApp.csproj";

// ── SQL Server resource ───────────────────────────────────────────────────────
var sqlPassword = builder.AddParameter("sql-password", secret: true);
var sql = builder.AddSqlServer("sql", password: sqlPassword)
                 .WithDataVolume()
                 .AddDatabase("FlowOrchestrator");

// ── PostgreSQL resource ───────────────────────────────────────────────────────
var postgres = builder.AddPostgres("postgres")
                      .WithDataVolume()
                      .AddDatabase("FlowOrchestratorPg");

// ── Azure Service Bus emulator (via Aspire integration) ──────────────────────
// Aspire.Hosting.Azure.ServiceBus's RunAsEmulator() pulls
// mcr.microsoft.com/azure-messaging/servicebus-emulator + the SQL Edge sidecar
// behind the scenes — no manual networking, no JSON config file. Topics, queues,
// and subscriptions are declared programmatically below; the Aspire integration
// generates the emulator's runtime configuration from these declarations.
//
// Subscription names match the per-flow naming convention used by the
// FlowOrchestrator.ServiceBus adapter (`flow-{flowId}`) so that
// SERVICEBUS_AUTO_CREATE_TOPOLOGY=false works out of the box.
//
// Every subscription carries a correlation filter on the FlowId application property, so it only
// receives its own flow's steps. Aspire cannot declare SQL filters (dotnet/aspire#11708), but an
// equality match does not need one. Without a rule the broker copies each step message to every
// subscription: with 23 of them one step costs 23 deliveries, 22 of which only lose the engine's
// claim, and that amplification saturates the emulator (#192).
var serviceBus = builder
    .AddAzureServiceBus("servicebus")
    .RunAsEmulator();

var stepTopic = serviceBus.AddServiceBusTopic("flow-steps");
// Duplicate detection, as the runtime sets it when it creates the queue itself; five minutes is the most that the emulator allows.
serviceBus.AddServiceBusQueue("flow-cron-triggers")
          .WithProperties(queue =>
          {
              queue.RequiresDuplicateDetection = true;
              queue.DuplicateDetectionHistoryTimeWindow = TimeSpan.FromMinutes(5);
          });

foreach (var flowId in SampleFlowIds.All)
{
    stepTopic.AddServiceBusSubscription($"flow-{flowId}")
             .WithProperties(subscription => subscription.Rules.Add(new AzureServiceBusRule("flow-filter")
             {
                 CorrelationFilter = new AzureServiceBusCorrelationFilter
                 {
                     Properties = { ["FlowId"] = flowId.ToString() },
                 },
             }));
}

// ── Instance 1: SQL Server backend ──────────────────────────────── port 5101 ─
// WithEndpoint overrides the port on the existing endpoint created from launchSettings.json
// (calling WithHttpEndpoint would add a duplicate and throw)
builder.AddDotnetProject("flow-sqlserver", SampleAppPath)
       .WithEnvironment("Webhooks__EnforcementMode", "Enforce")
       .WithEnvironment("FLOW_STORAGE", "sqlserver")
       .WithEndpoint("http",  e => e.Port = 5101)
       .WithEndpoint("https", e => e.Port = 7101)
       .WithReference(sql)
       .WaitFor(sql);

// ── Keycloak (OIDC sign-in for the PostgreSQL instance) ──────────── port 8088 ─
// Plain container rather than Aspire.Hosting.Keycloak, which only ships as a preview for this
// Aspire line. The tag is pinned to an exact patch: Keycloak ships security fixes in patch
// releases, so bump it whenever a new 26.x patch lands. start-dev keeps state in-container, so the demo realm (two users: viewer /
// operator, see keycloak/flow-orchestrator-realm.json) is re-imported on every start and the
// bootstrap admin password can be random per run. Not for production use.
var keycloak = builder.AddContainer("keycloak", "quay.io/keycloak/keycloak", "26.8.2")
       .WithArgs("start-dev", "--import-realm")
       .WithEnvironment("KC_BOOTSTRAP_ADMIN_USERNAME", "admin")
       .WithEnvironment("KC_BOOTSTRAP_ADMIN_PASSWORD", Guid.NewGuid().ToString("N"))
       .WithBindMount("./keycloak", "/opt/keycloak/data/import", isReadOnly: true)
       .WithHttpEndpoint(port: 8088, targetPort: 8080, name: "http");

// ── Instance 2: PostgreSQL backend ──────────────────────────────── port 5102 ─
// Signs in through Keycloak (viewer / operator roles) while Basic Auth stays enabled side by
// side, so scripts and the e2e suite keep using -u admin:admin. The OIDC handler loads Keycloak's
// metadata on the first sign-in, so this instance does not wait for Keycloak to start.
builder.AddDotnetProject("flow-postgresql", SampleAppPath)
       .WithEnvironment("Webhooks__EnforcementMode", "Enforce")
       .WithEnvironment("FLOW_STORAGE", "postgresql")
       .WithEnvironment("Keycloak__Authority", "http://localhost:8088/realms/flow-orchestrator")
       .WithEnvironment("Keycloak__ClientId", "flow-dashboard")
       .WithEndpoint("http",  e => e.Port = 5102)
       .WithEndpoint("https", e => e.Port = 7102)
       .WithReference(postgres)
       .WaitFor(postgres)
       .WithReferenceRelationship(keycloak);

// ── Instance 3: Fully in-memory — no Hangfire, no database ──────── port 5103 ─
// Demonstrates RUNTIME=inmemory + FLOW_STORAGE=inmemory: Channel<T>-backed step
// dispatcher and PeriodicTimer-backed cron, all in-process. /hangfire returns 404
// because Hangfire is not registered in this mode.
builder.AddDotnetProject("flow-inmemory", SampleAppPath)
       .WithEnvironment("Webhooks__EnforcementMode", "Enforce")
       .WithEnvironment("FLOW_STORAGE", "inmemory")
       .WithEnvironment("RUNTIME", "inmemory")
       .WithEndpoint("http",  e => e.Port = 5103)
       .WithEndpoint("https", e => e.Port = 7103);

// ── Instance 4: Service Bus runtime + InMemory storage ────────── port 5104 ─
// Demonstrates RUNTIME=servicebus: step dispatch via Azure Service Bus topic
// (1 subscription per flow), cron via self-perpetuating scheduled messages
// on a queue. Topology auto-creation is OFF; the Aspire-managed emulator
// pre-declares all entities. WithReference("servicebus") injects the
// `ConnectionStrings__servicebus` env var that the SampleApp reads.
builder.AddDotnetProject("flow-servicebus", SampleAppPath)
       .WithEnvironment("Webhooks__EnforcementMode", "Enforce")
       .WithEnvironment("FLOW_STORAGE", "inmemory")
       .WithEnvironment("RUNTIME", "servicebus")
       .WithEnvironment("SERVICEBUS_AUTO_CREATE_TOPOLOGY", "false")
       .WithEndpoint("http",  e => e.Port = 5104)
       .WithEndpoint("https", e => e.Port = 7104)
       .WithReference(serviceBus)
       .WaitFor(serviceBus);

builder.Build().Run();

/// <summary>
/// Stable flow identifiers hardcoded in samples/FlowOrchestrator.SampleApp/Flows/*.cs.
/// Listed here so the AppHost can pre-declare matching SB subscriptions without
/// a runtime dependency on the sample-app project.
/// </summary>
internal static class SampleFlowIds
{
    public static readonly Guid[] All =
    [
        new("00000000-0000-0000-0000-000000000001"), // HelloWorldFlow
        new("00000000-0000-0000-0000-000000000002"), // OrderFulfillmentFlow
        new("00000000-0000-0000-0000-000000000003"), // ShipmentTrackingFlow
        new("00000000-0000-0000-0000-000000000004"), // PaymentEventFlow
        new("00000000-0000-0000-0000-000000000005"), // OrderBatchFlow
        new("00000000-0000-0000-0000-000000000006"), // ParallelHealthCheckFlow
        new("00000000-0000-0000-0000-000000000007"), // ApprovalWorkflowFlow
        new("00000000-0000-0000-0000-000000000008"), // ConditionalSkipDemoFlow
        new("00000000-0000-0000-0000-000000000009"), // SkipVariantsDemoFlow
        new("00000000-0000-0000-0000-000000000010"), // DeadEndSkipDemoFlow
        new("00000000-0000-0000-0000-000000000011"), // FinalStepSkipDemoFlow
        new("00000000-0000-0000-0000-000000000012"), // AmountThresholdFlow
        new("00000000-0000-0000-0000-000000000013"), // WarehouseRobotFlow (issue #169 barrier demo)
        new("d1f8a000-0000-0000-0000-000000000125"), // WebhookEnterpriseSampleFlow (v1.25)
        new("d1f8a000-0000-0000-0000-000000000201"), // GitHubWebhookFlow        (e2e webhook matrix)
        new("d1f8a000-0000-0000-0000-000000000202"), // StripeWebhookFlow
        new("d1f8a000-0000-0000-0000-000000000203"), // SlackWebhookFlow
        new("d1f8a000-0000-0000-0000-000000000204"), // TwilioWebhookFlow
        new("d1f8a000-0000-0000-0000-000000000205"), // TeamsWebhookFlow
        new("d1f8a000-0000-0000-0000-000000000206"), // StandardWebhooksFlow
        new("d1f8a000-0000-0000-0000-000000000207"), // SharedSecretWebhookFlow
        new("d1f8a000-0000-0000-0000-000000000208"), // RateLimitedWebhookFlow
        new("d1f8a000-0000-0000-0000-000000000209"), // IpAllowListWebhookFlow
    ];
}
