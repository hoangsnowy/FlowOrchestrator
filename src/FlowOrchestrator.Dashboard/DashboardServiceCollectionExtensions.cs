using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Diagnostics;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.Dashboard.Notifications;
using FlowOrchestrator.Dashboard.Webhooks;
using FlowOrchestrator.Dashboard.Webhooks.Logging;
using FlowOrchestrator.Dashboard.Webhooks.Signature;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FlowOrchestrator.Dashboard;

/// <summary>
/// Extension methods for registering the FlowOrchestrator dashboard services and mapping
/// the dashboard SPA, REST API, and webhook endpoints onto an <see cref="IEndpointRouteBuilder"/>.
/// </summary>
public static partial class DashboardServiceCollectionExtensions
{
    /// <summary>
    /// Registers core dashboard services with default options.
    /// </summary>
    public static IServiceCollection AddFlowDashboard(this IServiceCollection services)
    {
        services.AddOptions<FlowDashboardOptions>();
        services.TryAddSingleton<IFlowScheduleStateStore, InMemoryFlowScheduleStateStore>();

        // Realtime push: register the broadcaster as a singleton and bind it as the
        // IFlowEventNotifier that the engine resolves. Replace() (not TryAdd) overrides
        // the noop default registered by AddFlowOrchestrator — this is what activates
        // SSE delivery for any process that calls AddFlowDashboard().
        services.AddSingleton<SseFlowEventBroadcaster>();
        services.Replace(ServiceDescriptor.Singleton<IFlowEventNotifier>(
            sp => sp.GetRequiredService<SseFlowEventBroadcaster>()));

        // Webhook hardening pipeline. Verifier is constructed with the
        // user-registered custom strategies (resolved lazily from options).
        services.TryAddSingleton<IWebhookSignatureVerifier>(sp =>
        {
            var opts = sp.GetService<IOptions<FlowDashboardOptions>>()?.Value ?? new FlowDashboardOptions();
            var custom = opts.WebhookSecurity.CustomSignatureStrategies;
            return new HmacSignatureVerifier(custom.Count == 0
                ? null
                : new Dictionary<string, Func<WebhookSignatureContext, byte[]>>(custom));
        });
        services.TryAddSingleton<FlowOrchestrator.Core.Storage.IWebhookReplayStore, Webhooks.Replay.InMemoryWebhookReplayStore>();
        services.TryAddSingleton<TimeProvider>(_ => TimeProvider.System);
        services.TryAddSingleton<Webhooks.Replay.ReplayProtectionGate>(sp =>
            new Webhooks.Replay.ReplayProtectionGate(
                sp.GetRequiredService<FlowOrchestrator.Core.Storage.IWebhookReplayStore>(),
                sp.GetRequiredService<TimeProvider>()));
        services.AddHostedService(sp => new Webhooks.Replay.WebhookReplayJanitor(
            sp.GetRequiredService<FlowOrchestrator.Core.Storage.IWebhookReplayStore>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<ILogger<Webhooks.Replay.WebhookReplayJanitor>>()));
        services.TryAddSingleton<Webhooks.RateLimit.IWebhookRateLimiter, Webhooks.RateLimit.TokenBucketWebhookRateLimiter>();
        services.TryAddSingleton<FlowOrchestrator.Core.Storage.IWebhookRejectionStore, Webhooks.Dlq.InMemoryWebhookRejectionStore>();
        services.TryAddSingleton<WebhookSecurityPipeline>(sp =>
        {
            var opts = sp.GetService<IOptions<FlowDashboardOptions>>()?.Value ?? new FlowDashboardOptions();
            var verifier = sp.GetRequiredService<IWebhookSignatureVerifier>();
            var replay = sp.GetService<Webhooks.Replay.ReplayProtectionGate>();
            var rate = sp.GetService<Webhooks.RateLimit.IWebhookRateLimiter>();
            var dlq = sp.GetService<FlowOrchestrator.Core.Storage.IWebhookRejectionStore>();
            var telemetry = sp.GetService<FlowOrchestratorTelemetry>();
            var clock = sp.GetService<TimeProvider>();
            var logger = sp.GetService<ILogger<WebhookSecurityPipeline>>();
            var customRegistry = sp.GetService<WebhookCustomVerifierRegistry>();
            var scopeFactory = sp.GetService<IServiceScopeFactory>();
            return new WebhookSecurityPipeline(verifier, opts.WebhookSecurity, replay, rate, dlq, telemetry, clock, logger, customRegistry, scopeFactory);
        });

        return services;
    }

    /// <summary>
    /// Registers a custom <see cref="IWebhookSignatureVerifier"/> implementation that
    /// the dashboard's webhook pipeline will dispatch to whenever a flow's manifest
    /// sets <c>webhookSignatureScheme</c> to <paramref name="schemeName"/>.
    /// </summary>
    /// <typeparam name="TVerifier">Concrete verifier implementation; resolved per request.</typeparam>
    /// <param name="services">The service collection to add to.</param>
    /// <param name="schemeName">
    /// Publisher-specific scheme name used as the keyed-service key (case-insensitive).
    /// Must not collide with any built-in <see cref="WebhookSignatureScheme"/> value.
    /// </param>
    /// <returns>The same service collection for chaining.</returns>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="schemeName"/> is null/whitespace or collides with
    /// a built-in <see cref="WebhookSignatureScheme"/> name (including the
    /// <c>Custom</c> sentinel).
    /// </exception>
    /// <remarks>
    /// The verifier is registered as scoped via .NET 8 keyed-DI, so per-request
    /// dependencies are honored. The pipeline creates a fresh scope around each
    /// custom-verifier call and disposes it after <c>Verify</c> returns.
    /// </remarks>
    public static IServiceCollection AddWebhookSignatureVerifier<TVerifier>(
        this IServiceCollection services, string schemeName)
        where TVerifier : class, IWebhookSignatureVerifier
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schemeName);

        // Validate name fast (before any DI mutation) so misuse fails at registration,
        // not lazily on first request.
        var collision = Enum.GetNames<WebhookSignatureScheme>()
            .FirstOrDefault(builtIn => string.Equals(schemeName, builtIn, StringComparison.OrdinalIgnoreCase));
        if (collision is not null)
        {
            throw new ArgumentException(
                $"'{schemeName}' collides with the built-in WebhookSignatureScheme.{collision} value; use a publisher-specific name.",
                nameof(schemeName));
        }

        services.AddKeyedScoped<IWebhookSignatureVerifier, TVerifier>(schemeName);

        var registry = GetOrCreateCustomVerifierRegistry(services);
        registry.Register(schemeName);
        return services;
    }

    /// <summary>
    /// Gets the singleton <see cref="WebhookCustomVerifierRegistry"/> already
    /// registered on <paramref name="services"/>, or creates and registers one.
    /// Returning the live instance lets the extension method populate scheme
    /// names eagerly so the pipeline observes them at first request.
    /// </summary>
    private static WebhookCustomVerifierRegistry GetOrCreateCustomVerifierRegistry(IServiceCollection services)
    {
        var existing = services.FirstOrDefault(d =>
            d.ServiceType == typeof(WebhookCustomVerifierRegistry) &&
            d.ImplementationInstance is WebhookCustomVerifierRegistry);
        if (existing?.ImplementationInstance is WebhookCustomVerifierRegistry registry)
            return registry;
        registry = new WebhookCustomVerifierRegistry();
        services.AddSingleton(registry);
        return registry;
    }

    /// <summary>
    /// Registers dashboard services and binds <see cref="FlowDashboardOptions"/> from
    /// <paramref name="configuration"/> under the <paramref name="sectionName"/> key.
    /// </summary>
    /// <param name="services">The service collection to add to.</param>
    /// <param name="configuration">Application configuration used to bind dashboard options.</param>
    /// <param name="sectionName">Configuration section name; defaults to <see cref="FlowDashboardOptions.DefaultSectionName"/>.</param>
    public static IServiceCollection AddFlowDashboard(
        this IServiceCollection services,
        IConfiguration configuration,
        string sectionName = FlowDashboardOptions.DefaultSectionName)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddFlowDashboard();
        services.Configure<FlowDashboardOptions>(configuration.GetSection(sectionName));
        return services;
    }

    /// <summary>
    /// Registers dashboard services and configures <see cref="FlowDashboardOptions"/> via the
    /// provided <paramref name="configureOptions"/> delegate.
    /// </summary>
    /// <param name="services">The service collection to add to.</param>
    /// <param name="configureOptions">Delegate that configures dashboard options inline.</param>
    public static IServiceCollection AddFlowDashboard(
        this IServiceCollection services,
        Action<FlowDashboardOptions> configureOptions)
    {
        ArgumentNullException.ThrowIfNull(configureOptions);

        services.AddFlowDashboard();
        services.Configure(configureOptions);
        return services;
    }

    /// <summary>
    /// Registers dashboard services, binds <see cref="FlowDashboardOptions"/> from
    /// <paramref name="configuration"/> under <paramref name="sectionName"/>, then applies
    /// <paramref name="configureOptions"/> on top.
    /// </summary>
    /// <param name="services">The service collection to add to.</param>
    /// <param name="configuration">Application configuration used to bind dashboard options (e.g. <c>BasicAuth</c>, <c>Branding</c>).</param>
    /// <param name="configureOptions">Delegate applied after binding, for values set in code (e.g. webhook enforcement).</param>
    /// <param name="sectionName">Configuration section name; defaults to <see cref="FlowDashboardOptions.DefaultSectionName"/>.</param>
    /// <remarks>
    /// Binding runs before the delegate, so code-set values in <paramref name="configureOptions"/>
    /// override or augment the bound configuration. Use this overload when you need both
    /// <c>appsettings.json</c> values (such as <see cref="FlowDashboardBasicAuthOptions"/>) and
    /// code-only configuration (such as <see cref="FlowDashboardOptions.UseWebhookSecurity"/>) in a
    /// single registration — calling the <see cref="Action{T}"/> overload alone does <b>not</b> read
    /// configuration, which silently disables config-driven Basic Auth.
    /// </remarks>
    public static IServiceCollection AddFlowDashboard(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<FlowDashboardOptions> configureOptions,
        string sectionName = FlowDashboardOptions.DefaultSectionName)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(configureOptions);

        services.AddFlowDashboard();
        services.Configure<FlowDashboardOptions>(configuration.GetSection(sectionName));
        services.Configure(configureOptions);
        return services;
    }

    /// <summary>
    /// Maps the FlowOrchestrator dashboard SPA, REST API endpoints, and webhook receiver
    /// onto <paramref name="endpoints"/> under <paramref name="basePath"/>.
    /// Protects every dashboard route with <see cref="FlowDashboardOptions.BasicAuth"/> and / or
    /// <see cref="FlowDashboardOptions.Authorization"/> (OIDC / Keycloak) when configured; webhook
    /// receive endpoints keep their own webhook-secret protection.
    /// </summary>
    /// <param name="endpoints">The endpoint route builder to register routes on.</param>
    /// <param name="basePath">URL prefix for all dashboard routes; defaults to <c>/flows</c>.</param>
    public static IEndpointRouteBuilder MapFlowDashboard(this IEndpointRouteBuilder endpoints, string basePath = "/flows")
    {
        // Asked, not resolved: a store of the host may be scoped.
        if (endpoints.ServiceProvider.GetService<IServiceProviderIsService>()?.IsService(typeof(WebhookSecurityPipeline)) == false)
            throw new InvalidOperationException(
                "MapFlowDashboard() needs the services of the dashboard. Call builder.Services.AddFlowDashboard(builder.Configuration) before the application is built; "
                + "without it webhooks would skip their gates, and Basic Auth would not be read from the configuration.");

        var options = endpoints.ServiceProvider
                          .GetService<IOptions<FlowDashboardOptions>>()?.Value
                      ?? new FlowDashboardOptions();
        var group = endpoints.MapGroup(basePath);

        // A caller that goes away mid-request — a load balancer timing out, a closed browser tab, a
        // fire-and-forget webhook — cancels HttpContext.RequestAborted, and every store call that
        // honours it then throws; a body read cut short throws BadHttpRequestException. Without this
        // filter either reaches the diagnostics middleware as an unhandled fault. Registered before the
        // auth filter so it also covers a disconnect during authentication, and on the webhook endpoint,
        // which is mapped outside this group.
        group.AddEndpointFilter(ClientDisconnectFilter);

        // A database outage is an expected operational state, not a fault of the request: answer 503 with
        // Retry-After and one warning instead of an unhandled exception per request (#304). Inside the
        // disconnect filter, so a caller that went away is still answered 499 by it.
        group.AddEndpointFilter(StorageOutageFilter);

        // Basic Auth and identity-based sign-in (OIDC / Keycloak) are evaluated side by side. With
        // neither configured, anonymous callers are operators only in Development (or when the host
        // opted in with AllowAnonymousOperators) and read-only viewers everywhere else. The host
        // environment is resolved once here, from the root provider, as the startup checks do.
        var environment = endpoints.ServiceProvider.GetService<Microsoft.Extensions.Hosting.IHostEnvironment>();
        var isDevelopment = environment is not null
            && Microsoft.Extensions.Hosting.HostEnvironmentEnvExtensions.IsDevelopment(environment);
        ValidateAndReportAccessConfiguration(endpoints.ServiceProvider, options, environment, isDevelopment);
        ValidateWebhookSignatureSchemes(endpoints.ServiceProvider, options.WebhookSecurity);
        ValidateWebhookProtection(endpoints.ServiceProvider, options.WebhookSecurity);
        group.AddEndpointFilter(new Security.DashboardAccessFilter(
            options,
            basePath,
            Security.DashboardAccess.ForAnonymous(options, isDevelopment)));

        // Inside the access filter: it knows the user, and what it refuses has changed nothing.
        group.AddEndpointFilter(new Security.OperatorAuditFilter(
            endpoints.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger("FlowOrchestrator.Dashboard.Audit")));

        // Who the SPA is talking to, and whether it may show state-changing actions.
        group.MapGet("/api/me", (HttpContext http) =>
        {
            var access = http.Items[Security.DashboardAccess.ItemKey] as Security.DashboardAccess
                         ?? Security.DashboardAccess.Unprotected;
            return WriteJsonAsync(http.Response, new
            {
                method = access.Method,
                user = access.UserName,
                canOperate = access.CanOperate,
                canSignOut = access.Method == "oidc",
            });
        });

        // Ends the identity-provider session (cookie + OIDC front-channel sign-out) and returns to the
        // dashboard, which then challenges again. Basic Auth has no server-side session to end.
        group.MapGet("/signout", (HttpContext http) =>
        {
            var authorization = options.Authorization;
            var home = http.Request.PathBase + basePath;
            if (!authorization.IsEnabled)
                return Results.Redirect(home);
            // AdditionalAuthenticationSchemes are deliberately left out: a bearer token has no server-side
            // session to end, and JwtBearer is not a sign-out handler (SignOutAsync on it throws).
            var schemes = new List<string> { authorization.AuthenticationScheme! };
            if (authorization.EffectiveChallengeScheme is { } challenge && challenge != authorization.AuthenticationScheme)
                schemes.Add(challenge);
            return Results.SignOut(new Microsoft.AspNetCore.Authentication.AuthenticationProperties { RedirectUri = home }, schemes);
        });

        // Render once at startup and cache the page in three pre-compressed forms
        // (raw / Brotli / Gzip). The MapGet handler picks the best available
        // encoding for each client, writing the matching byte buffer directly to
        // the response stream — no per-request CPU spent on serialization or
        // compression. The shape stays identical to the previous "render once"
        // behaviour: still a single HTTP roundtrip, still no static-file pipeline.
        var page = DashboardHtml.RenderPrecompressed(basePath, options.Branding);

        group.MapGet("", (HttpContext http) => WriteCompressedHtmlAsync(http, page));

        // ── Realtime event stream (SSE) ──
        // Long-lived response — must NOT use WriteJsonAsync (compression breaks streaming).
        // Resolves SseFlowEventBroadcaster from request services so the test server can
        // override it without touching the Core IFlowEventNotifier registration.
        group.MapGet("/api/events/stream", async (HttpContext http) =>
        {
            var broadcaster = http.RequestServices.GetService<SseFlowEventBroadcaster>();
            if (broadcaster is null)
            {
                http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }

            Guid? runIdFilter = null;
            if (http.Request.Query.TryGetValue("runId", out var runIdValues)
                && Guid.TryParse(runIdValues.ToString(), out var parsed))
            {
                runIdFilter = parsed;
            }

            await SseEndpointHandler.HandleAsync(http, broadcaster, runIdFilter, view: CanOperate(http) ? null : EventForViewer);
        });

        // ── Flow catalog endpoints ──

        // Viewers get manifests with secret-looking values masked: a webhookSecret copied from here would
        // let them start runs through the webhook endpoint, which their role must not allow.
        group.MapGet("/api/flows", async (HttpContext http, IFlowStore store) =>
        {
            var flows = await store.GetAllAsync();
            await WriteJsonAsync(http.Response, Security.ManifestSecretRedactor.ForViewer(flows, CanOperate(http)).ToList());
        });

        group.MapGet("/api/flows/{id:guid}", async (HttpContext http, IFlowStore store, Guid id) =>
        {
            var flow = await store.GetByIdAsync(id);
            if (flow is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await WriteJsonAsync(http.Response, CanOperate(http) ? flow : Security.ManifestSecretRedactor.Redacted(flow));
        });

        group.MapGet("/api/flows/{id:guid}/mermaid", async (HttpContext http, FlowRegistry flows, Guid id) =>
        {
            if (!flows.TryGetFlow(id, out var flow))
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                http.Response.ContentType = "text/plain; charset=utf-8";
                await http.Response.WriteAsync($"Flow '{id}' not found.");
                return;
            }

            // Multi-KB for real flows and rendered per request: negotiated like the JSON endpoints.
            await WriteTextAsync(http.Response, flow.ToMermaid(), "text/plain; charset=utf-8");
        });

        group.MapPost("/api/flows/{id:guid}/enable", async (HttpContext http, IFlowStore store, IRecurringTriggerSync triggerSync, Guid id) =>
        {
            try
            {
                var flow = await store.SetEnabledAsync(id, true);
                // CancellationToken.None: the store write above is durable, so the cron sync must
                // finish even if the caller disconnects mid-request.
                await triggerSync.SyncTriggersAsync(id, true, CancellationToken.None);
                await WriteJsonAsync(http.Response,flow);
            }
            catch (KeyNotFoundException)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
            }
        });

        group.MapPost("/api/flows/{id:guid}/disable", async (HttpContext http, IFlowStore store, IRecurringTriggerSync triggerSync, Guid id) =>
        {
            try
            {
                var flow = await store.SetEnabledAsync(id, false);
                await triggerSync.SyncTriggersAsync(id, false, CancellationToken.None);
                await WriteJsonAsync(http.Response,flow);
            }
            catch (KeyNotFoundException)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
            }
        });

        group.MapPost("/api/flows/{id:guid}/trigger", async (HttpContext http, FlowRegistry flows, Guid id, IFlowOrchestrator engine) =>
        {
            if (!flows.TryGetFlow(id, out var flow))
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                await WriteJsonAsync(http.Response,new { error = "Flow not found in repository." });
                return;
            }

            var maxBodyBytes = ResolveMaxBodyBytes(http);
            var (bodyStatus, body) = await TryReadJsonBodyAsync(http.Request, maxBodyBytes);
            if (bodyStatus == ReadBodyStatus.TooLarge)
            {
                http.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                await WriteJsonAsync(http.Response,new { error = $"Request body exceeds the configured cap of {maxBodyBytes} bytes." });
                return;
            }
            if (bodyStatus == ReadBodyStatus.InvalidJson)
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(http.Response,new { error = "Invalid JSON payload." });
                return;
            }

            var headers = (IReadOnlyDictionary<string, string>)http.Request.Headers
                .Where(h => !TriggerHeaderPolicy.IsExcluded(h.Key))
                .ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);

            var ctx = new TriggerContext
            {
                Flow = flow,
                PrincipalId = UserOf(http),
                Trigger = new Trigger("manual", "Manual", body, headers)
            };
            // Honour the engine's outcome rather than reporting the caller-side run id
            // unconditionally. A disabled flow makes the engine do nothing and return Disabled,
            // and answering with ctx.RunId anyway hands back an identifier no run backs — a later
            // read of it 404s while the caller believes the flow ran.
            var result = await engine.TriggerAsync(ctx) as FlowTriggerResult;
            if (result is { Disabled: true })
            {
                http.Response.StatusCode = StatusCodes.Status409Conflict;
                await WriteJsonAsync(http.Response, new { runId = result.RunId, disabled = true, message = $"Flow '{flow.GetType().Name}' is disabled; no run was started." });
                return;
            }

            await WriteJsonAsync(http.Response,new { runId = result?.RunId ?? ctx.RunId, duplicate = result?.Duplicate ?? false, message = $"Flow '{flow.GetType().Name}' triggered." });
        });

        // Webhook endpoint: POST /flows/api/webhook/{idOrSlug}
        // - idOrSlug = flow GUID: use first Webhook trigger (only Webhook has external URL)
        // - idOrSlug = slug: lookup flow by webhookSlug in Webhook trigger Inputs
        // - If trigger has webhookSecret in Inputs, require X-Webhook-Key header to match
        endpoints.MapPost($"{basePath}/api/webhook/{{idOrSlug}}", async (HttpContext http, FlowRegistry registry, IFlowStore store, string idOrSlug, IFlowOrchestrator engine, [Microsoft.AspNetCore.Mvc.FromServices] FlowOrchestratorTelemetry? telemetry) =>
        {
            // Stitch the run onto the caller's distributed trace by reading the inbound W3C
            // headers and starting our entry-point activity as a child of them. This works
            // even when the host app has not enabled OpenTelemetry's AspNetCore instrumentation.
            // telemetry is nullable so dashboards wired without observability still resolve.
            using var ingressActivity = telemetry is null ? null : InboundTraceContext.StartActivity(
                telemetry.ActivitySource,
                "flow.webhook.receive",
                ActivityKind.Server,
                http.Request.Headers.TryGetValue(InboundTraceContext.TraceparentHeaderName, out var tp) ? tp.FirstOrDefault() : null,
                http.Request.Headers.TryGetValue(InboundTraceContext.TracestateHeaderName, out var ts) ? ts.FirstOrDefault() : null);
            ingressActivity?.SetTag("flow.webhook.slug_or_id", idOrSlug);
            Core.Abstractions.IFlowDefinition? flow = null;
            string? triggerKey = null;
            IDictionary<string, object?>? declaredInputs = null;

            if (Guid.TryParse(idOrSlug, out var flowId))
            {
                flow = registry.Find(flowId);
                if (flow is not null)
                {
                    var webhookTrigger = flow.Manifest.Triggers.FirstOrDefault(t =>
                        t.Value.Type == TriggerType.Webhook);
                    if (webhookTrigger.Key is not null)
                    {
                        triggerKey = webhookTrigger.Key;
                        declaredInputs = webhookTrigger.Value?.Inputs;
                    }
                }
            }
            else
            {
                foreach (var f in registry.Flows)
                {
                    foreach (var (key, meta) in f.Manifest.Triggers)
                    {
                        if (meta.Type != TriggerType.Webhook)
                            continue;
                        if (meta.Inputs.TryGetValue("webhookSlug", out var slugObj) && slugObj is string slug
                            && string.Equals(slug, idOrSlug, StringComparison.OrdinalIgnoreCase))
                        {
                            flow = f;
                            triggerKey = key;
                            declaredInputs = meta.Inputs;
                            break;
                        }
                    }
                    if (flow is not null) break;
                }
            }

            if (flow is null || triggerKey is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                await WriteJsonAsync(http.Response,new { error = "Flow or webhook trigger not found." });
                return;
            }

            var record = await store.GetByIdAsync(flow.Id);
            var pipeline = http.RequestServices.GetService<WebhookSecurityPipeline>();
            if (record is not null && !record.IsEnabled)
            {
                pipeline?.CountTurnedAway(flow.Id, triggerKey, "flow_disabled", WebhookLog.FlowDisabled);
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                await WriteJsonAsync(http.Response,new { error = "Flow is disabled." });
                return;
            }

            // Read body ONCE (raw bytes for HMAC + parsed JSON for trigger payload).
            // Capped by WebhookSecurityOptions.MaxBodyBytes; falls back to a generous
            // default when the dashboard has no security options configured.
            var dashboardOpts = http.RequestServices.GetService<IOptions<FlowDashboardOptions>>()?.Value;
            var maxBodyBytes = dashboardOpts?.WebhookSecurity.MaxBodyBytes ?? 1_048_576;
            var buffered = await WebhookRequestBuffer.ReadAsync(http.Request, maxBodyBytes, http.RequestAborted);

            if (buffered.Status == WebhookRequestBuffer.BufferStatus.TooLarge)
            {
                pipeline?.CountTurnedAway(flow.Id, triggerKey, "payload_too_large", (log, id, key) => WebhookLog.PayloadTooLarge(log, id, key, http.Request.ContentLength ?? -1, maxBodyBytes));
                http.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                await WriteJsonAsync(http.Response, new { error = $"Webhook payload exceeds the configured cap of {maxBodyBytes} bytes." });
                return;
            }
            if (buffered.Status == WebhookRequestBuffer.BufferStatus.InvalidJson)
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(http.Response, new { error = "Invalid JSON payload." });
                return;
            }
            if (buffered.Status == WebhookRequestBuffer.BufferStatus.InvalidForm)
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(http.Response, new { error = "Invalid form payload." });
                return;
            }

            var headers = (IReadOnlyDictionary<string, string>)http.Request.Headers
                .Where(h => !TriggerHeaderPolicy.IsExcluded(h.Key))
                .ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);

            // Run the webhook security pipeline (signature verification today;
            // replay / rate-limit / IP allowlist plug into the same gate chain
            // in later phases).
            var triggerInputs = WebhookTriggerInputs.Read(flow.Id, triggerKey, declaredInputs ?? new Dictionary<string, object?>());
            var expectedSecret = WebhookTriggerInputs.GetText(triggerInputs, "webhookSecret");
            var signatureVerified = false;
            Webhooks.Replay.WebhookReplayRegistration? replayRegistration = null;
            // The pipeline's "accepted" log row is held until the legacy key check below has run, so a delivery
            // refused there is logged as the rejection it is, never as accepted.
            var acceptance = new WebhookSecurityPipeline.DeferredAcceptance();
            if (pipeline is not null)
            {
                var verdict = await pipeline.EvaluateDeferringAcceptanceAsync(http, flow.Id, triggerKey, triggerInputs, buffered.Bytes, headers, buffered.FormFields, acceptance, http.RequestAborted);
                if (verdict.Decision == WebhookSecurityPipeline.Decision.Reject)
                {
                    http.Response.StatusCode = verdict.StatusCode;
                    await WriteJsonAsync(http.Response, new { error = "Webhook rejected by security pipeline.", reason = verdict.Reason });
                    return;
                }
                signatureVerified = verdict.SignatureVerified;
                replayRegistration = verdict.ReplayRegistration;
            }

            // From here until the trigger returns the delivery can still fail with no run started: a refused
            // legacy key, a trigger that throws (5xx), a client disconnect before the trigger write. The replay
            // gate has already recorded this delivery's key, so without compensation the publisher's retry is
            // answered 409 and the delivery is lost. The finally block releases the key — only the key this
            // request recorded (owner token), only on failure, and not once the engine has dispatched an entry
            // step (EntryStepsStarted), because that run is alive and a retry would duplicate it.
            var triggerReturned = false;
            TriggerContext? ctx = null;
            try
            {
                // Backwards-compat shared-secret check (kept after the pipeline so flows
                // that haven't migrated to webhookSignatureScheme still authenticate).
                // Skipped when a signature scheme verified the request: webhookSecret is then the
                // legacy alias of the HMAC key, and the publisher (GitHub, Stripe, …) never sends it
                // back as X-Webhook-Key, so demanding it would reject every correctly signed delivery.
                // A webhookSecret without a value refuses everybody: the trigger was meant to be protected.
                var hostVerifiers = http.RequestServices.GetService<WebhookCustomVerifierRegistry>();
                var checksSignatures = dashboardOpts?.WebhookSecurity.EnforcementMode != WebhookEnforcementMode.Off;
                var secretIsMissing = WebhookTriggerInputs.HasSecretWithoutValue(triggerInputs, checksSignatures, hostVerifiers);
                if ((expectedSecret is not null || secretIsMissing) && !signatureVerified)
                {
                    var providedKey = http.Request.Headers["X-Webhook-Key"].FirstOrDefault()
                        ?? http.Request.Headers["Authorization"].FirstOrDefault()?.Replace("Bearer ", "", StringComparison.OrdinalIgnoreCase).Trim();
                    if (string.IsNullOrEmpty(providedKey) || expectedSecret is null || !SecureEquals(providedKey, expectedSecret))
                    {
                        var keyLogger = http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("FlowOrchestrator.Webhook");
                        if (secretIsMissing)
                            pipeline?.ReportMisconfigured(flow.Id, triggerKey, WebhookTriggerInputs.DescribeUncheckedKey(triggerInputs, checksSignatures, hostVerifiers)!);
                        else if (keyLogger is not null)
                            WebhookLog.SecretInvalid(keyLogger, flow.Id, triggerKey);
                        if (pipeline is not null)
                        {
                            // "secret_invalid" is the reason the webhook_rejected_total metric documents for this check.
                            await pipeline.RecordRejectionAfterPipelineAsync(
                                http, flow.Id, triggerKey, secretIsMissing ? WebhookTriggerInputs.SecretMissingReason : "secret_invalid",
                                StatusCodes.Status401Unauthorized, buffered.Bytes, headers, acceptance);
                        }
                        http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        await WriteJsonAsync(http.Response,new { error = "Invalid or missing webhook key. Provide X-Webhook-Key header or Authorization: Bearer <key>." });
                        return;
                    }
                }

                pipeline?.CommitAcceptance(acceptance);

                ctx = new TriggerContext
                {
                    Flow = flow,
                    Trigger = new Trigger(triggerKey, TriggerType.Webhook.ToString(), buffered.Parsed, headers)
                };
                var webhookResult = await engine.TriggerAsync(ctx) as FlowTriggerResult;
                // The trigger returned: the delivery is handled (run started, duplicate, or disabled flow), so
                // its replay key stays — from here on a repeat really is a replay.
                triggerReturned = true;
                var webhookLogger = http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("FlowOrchestrator.Webhook");

                // A disabled flow must not be logged as an accepted delivery, and must not answer with a
                // run id that no run backs. 202 rather than 409: a webhook sender cannot act on the
                // distinction and retrying would not help, so the delivery is acknowledged as received
                // and explicitly reported as not started.
                if (webhookResult is { Disabled: true })
                {
                    http.Response.StatusCode = StatusCodes.Status202Accepted;
                    await WriteJsonAsync(http.Response, new { runId = webhookResult.RunId, disabled = true, message = $"Flow '{flow.GetType().Name}' is disabled; delivery accepted but no run was started." });
                    return;
                }

                var startedRunId = webhookResult?.RunId ?? ctx.RunId;
                if (webhookLogger is not null)
                    WebhookLog.DeliveryAccepted(webhookLogger, flow.Id, triggerKey, startedRunId);
                await WriteJsonAsync(http.Response,new { runId = startedRunId, duplicate = webhookResult?.Duplicate ?? false, message = $"Flow '{flow.GetType().Name}' triggered via webhook." });
            }
            finally
            {
                if (!triggerReturned && replayRegistration is { } registration && ctx?.EntryStepsStarted != true)
                {
                    // Only the pipeline makes a registration, so it is there.
                    // CancellationToken.None inside: this may be running because the caller went away.
                    await pipeline!.ReleaseReplayRegistrationAsync(flow.Id, triggerKey, registration);
                }
            }
        }).AddEndpointFilter(ClientDisconnectFilter).AddEndpointFilter(StorageOutageFilter);

        // Servers view: every replica's heartbeat row with an Active / Stale status. A read API, so viewers may
        // call it. Every service is optional — the integration test host and custom storage register none — and
        // an untracked store answers { tracked: false } rather than an error. Polled by the SPA refresh loop.
        group.MapGet("/api/servers", async (HttpContext http) =>
        {
            var services = http.RequestServices;
            var serverOptions = services.GetService<FlowOrchestrator.Core.Configuration.FlowServerOptions>() ?? new FlowOrchestrator.Core.Configuration.FlowServerOptions();
            var clock = services.GetService<TimeProvider>() ?? TimeProvider.System;
            var serverStore = services.GetService<IFlowServerStore>();
            if (serverStore is null)
            {
                await WriteJsonAsync(http.Response, FlowOrchestrator.Dashboard.Servers.ServersView.NotTracked(serverOptions, clock.GetUtcNow()));
                return;
            }

            var servers = await serverStore.GetServersAsync(http.RequestAborted);
            await WriteJsonAsync(http.Response, FlowOrchestrator.Dashboard.Servers.ServersView.Build(servers, clock.GetUtcNow(), serverOptions));
        });

        group.MapGet("/api/handlers", (HttpContext http, IEnumerable<IStepHandlerMetadata> handlers) =>
        {
            var list = handlers.Select(h => new { type = h.Type }).ToList();
            return WriteJsonAsync(http.Response,list);
        });

        // ── Webhook hardening surface ──
        // Recent webhook deliveries (rejected + accepted), paged + searchable.
        // WriteJsonAsync honours Accept-Encoding (Brotli / Gzip) per the
        // dashboard compression contract — this endpoint is hit on every
        // page navigation + tab refresh, so the response payload is
        // negotiated transparently for free.
        group.MapGet("/api/webhooks/recent", async (HttpContext http) =>
        {
            var store = http.RequestServices.GetService<FlowOrchestrator.Core.Storage.IWebhookRejectionStore>();
            if (store is null)
            {
                await WriteJsonAsync(http.Response, new { items = Array.Empty<object>(), total = 0, skip = 0, take = 0 });
                return;
            }
            var query = http.Request.Query;
            Guid? flowId = query.TryGetValue("flowId", out var f) && Guid.TryParse(f, out var fid) ? fid : null;
            string? reason = query.TryGetValue("reason", out var r) ? r.ToString() : null;
            string? search = query.TryGetValue("q", out var qv) ? qv.ToString()
                              : query.TryGetValue("search", out var sv2) ? sv2.ToString() : null;
            var rejectedOnly = query.TryGetValue("rejectedOnly", out var rejOnly)
                               && bool.TryParse(rejOnly, out var rf) && rf;
            var acceptedOnly = query.TryGetValue("acceptedOnly", out var accOnly)
                               && bool.TryParse(accOnly, out var af) && af;
            // rejectedOnly → exclude accepted; acceptedOnly → exclude rejected. Both = error;
            // prefer rejectedOnly if both set (back-compat with v1.25.0 dashboard).
            var includeAccepted = !rejectedOnly;
            var includeRejected = !acceptedOnly || rejectedOnly;
            int skip = query.TryGetValue("skip", out var sv) && int.TryParse(sv, out var s) ? s : 0;
            int take = query.TryGetValue("take", out var tv) && int.TryParse(tv, out var t) ? t : 50;
            var includeTotal = query.TryGetValue("includeTotal", out var itv)
                               && bool.TryParse(itv, out var it) && it;

            var hasSearch = !string.IsNullOrWhiteSpace(search);
            DateTimeOffset? receivedFrom = query.TryGetValue("from", out var fromValues)
                && DateTimeOffset.TryParse(fromValues, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var fromParsed)
                ? fromParsed.ToUniversalTime() : null;   // UTC: Npgsql rejects a non-zero offset for timestamptz
            // The table keeps every delivery (accepted ones too) with no retention, and a %term% match
            // cannot use an index: a search is windowed by default and does not count its matches.
            var windowDefaulted = false;
            if (hasSearch && receivedFrom is null)
            {
                var options = http.RequestServices.GetService<IOptions<FlowDashboardOptions>>()?.Value ?? new FlowDashboardOptions();
                var clock = http.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
                receivedFrom = RunListRequest.WindowStart(clock.GetUtcNow(), options.EffectiveRunSearchWindow);
                windowDefaulted = true;
            }

            FlowOrchestrator.Core.Storage.WebhookRejectionPage page;
            try
            {
                page = await store.QueryAsync(new FlowOrchestrator.Core.Storage.WebhookRejectionQuery(
                    FlowId: flowId,
                    Reason: reason,
                    Search: hasSearch ? search : null,
                    IncludeAccepted: includeAccepted,
                    IncludeRejected: includeRejected,
                    Skip: skip,
                    Take: take)
                {
                    ReceivedFrom = receivedFrom,
                    CountTotal = !hasSearch,
                }, http.RequestAborted);
            }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
            {
                return;
            }

            // Backwards-compat: when no pagination signal is sent (no skip,
            // no q, no includeTotal), return a bare array so v1.25.0 callers
            // keep working. New callers ask for `includeTotal=true` and get
            // the paged shape that the new dashboard SPA needs.
            if (includeTotal || hasSearch || skip > 0)
                await WriteJsonAsync(http.Response, new
                {
                    items = WebhookRowsForCaller(http, page.Items),
                    // null when a search skipped the count; hasMore drives the pager instead.
                    total = page.TotalCounted ? page.Total : (int?)null,
                    hasMore = page.HasMore,
                    skip,
                    take,
                    from = receivedFrom,
                    windowDefaulted,
                });
            else
                await WriteJsonAsync(http.Response, WebhookRowsForCaller(http, page.Items));
        });

        group.MapGet("/api/webhooks/stats", async (HttpContext http) =>
        {
            var store = http.RequestServices.GetService<FlowOrchestrator.Core.Storage.IWebhookRejectionStore>();
            if (store is null)
            {
                await WriteJsonAsync(http.Response, new { window = "24h", counts = new Dictionary<string, long>() });
                return;
            }
            var window = TimeSpan.FromHours(24);
            if (http.Request.Query.TryGetValue("hours", out var h) && int.TryParse(h, out var hours) && hours > 0)
                window = TimeSpan.FromHours(Math.Min(hours, 168));
            var counts = await store.CountsByReasonAsync(window, http.RequestAborted);
            await WriteJsonAsync(http.Response, new { windowHours = (int)window.TotalHours, counts });
        });

        // ── Run monitoring endpoints ──

        group.MapGet("/api/runs", async (HttpContext http, IFlowRunStore store) =>
        {
            // Optional services resolved with a fallback: the dashboard integration-test host does not
            // register them (see CLAUDE.md, "DI parameters that integration tests don't register").
            var options = http.RequestServices.GetService<IOptions<FlowDashboardOptions>>()?.Value ?? new FlowDashboardOptions();
            var clock = http.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            var request = RunListRequest.Parse(http.Request.Query, options, clock.GetUtcNow(), mayReadStepPayloads: CanOperate(http));

            if (!request.IsPlainListing)
            {
                RunSearchPage page;
                try
                {
                    // A read: cancelling it when the caller goes away is correct, there is no durable
                    // write behind it.
                    page = await store.SearchRunsAsync(request.Query, http.RequestAborted);
                }
                catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
                {
                    return;
                }

                if (request.IncludeTotal)
                {
                    await WriteJsonAsync(http.Response, new
                    {
                        items = RunsForCaller(http, page.Runs),
                        // null for a text / run-id search: those report hasMore instead of counting.
                        total = page.TotalCount,
                        // true when the count stopped at FlowDashboardOptions.RunListTotalCountCap: "10,000+".
                        totalCapped = page.TotalIsLowerBound,
                        hasMore = page.HasMore,
                        // Opaque keyset cursor for the next page (?after=…): stable while new runs start.
                        nextCursor = page.NextCursor?.Encode(),
                        skip = request.Query.Skip,
                        take = request.Query.Take,
                        search = request.DescribeSearch(),
                    });
                    return;
                }

                await WriteJsonAsync(http.Response, RunsForCaller(http, page.Runs));
                return;
            }

            var runs = await store.GetRunsAsync(request.Query.FlowId, request.Query.Skip, request.Query.Take);
            await WriteJsonAsync(http.Response, RunsForCaller(http, runs));
        });

        group.MapGet("/api/runs/active", async (HttpContext http, IFlowRunStore store) =>
        {
            var runs = await store.GetActiveRunsAsync();
            await WriteJsonAsync(http.Response, RunsForCaller(http, runs));
        });

        group.MapGet("/api/runs/stats", async (HttpContext http, IFlowRunStore store) =>
        {
            var stats = await store.GetStatisticsAsync();
            await WriteJsonAsync(http.Response,stats);
        });

        group.MapGet("/api/runs/timeseries", async (HttpContext http, IFlowRunStore store) =>
        {
            var query = http.Request.Query;

            var bucketRaw = query.TryGetValue("bucket", out var bucketValues) ? bucketValues.ToString() : "hour";
            var granularity = string.Equals(bucketRaw, "day", StringComparison.OrdinalIgnoreCase)
                ? RunTimeseriesGranularity.Day
                : RunTimeseriesGranularity.Hour;

            // Resolve [since, until). Caller may pass "hours"/"days" for the canonical
            // "trailing window" case, or "since"/"until" for absolute ISO timestamps.
            // When using hours/days, both endpoints are aligned to the granularity boundary
            // so the response carries exactly N buckets (not N+1 if "now" is mid-bucket).
            var now = DateTimeOffset.UtcNow;
            var until = now;
            DateTimeOffset since;

            if (query.TryGetValue("since", out var sinceValues) && DateTimeOffset.TryParse(sinceValues, out var sinceParsed))
            {
                since = sinceParsed;
                if (query.TryGetValue("until", out var untilValues) && DateTimeOffset.TryParse(untilValues, out var untilParsed))
                {
                    until = untilParsed;
                }
            }
            else if (granularity == RunTimeseriesGranularity.Hour)
            {
                var hours = query.TryGetValue("hours", out var hoursValues) && int.TryParse(hoursValues, out var h) && h > 0 ? Math.Min(h, 720) : 24;
                // Align `until` to the next hour boundary so the trailing window contains
                // exactly `hours` buckets (current hour included as the last bucket).
                until = new DateTimeOffset(now.UtcDateTime.Year, now.UtcDateTime.Month, now.UtcDateTime.Day, now.UtcDateTime.Hour, 0, 0, TimeSpan.Zero) + TimeSpan.FromHours(1);
                since = until - TimeSpan.FromHours(hours);
            }
            else
            {
                var days = query.TryGetValue("days", out var daysValues) && int.TryParse(daysValues, out var d) && d > 0 ? Math.Min(d, 365) : 30;
                // Same idea — align both ends to the day boundary so the calendar shows N rows.
                until = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero) + TimeSpan.FromDays(1);
                since = until - TimeSpan.FromDays(days);
            }

            Guid? flowId = query.TryGetValue("flowId", out var flowIdValues) && Guid.TryParse(flowIdValues, out var fid) ? fid : null;

            var buckets = await store.GetRunTimeseriesAsync(granularity, since, until, flowId);
            await WriteJsonAsync(http.Response, new
            {
                bucket = granularity.ToString().ToLowerInvariant(),
                since,
                until,
                flowId,
                buckets
            });
        });

        group.MapGet("/api/runs/{id:guid}", async (HttpContext http, IFlowRunStore store, IOutputsRepository outputsRepository, Guid id) =>
        {
            var run = await store.GetRunDetailAsync(id);
            if (run is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            run.TriggerHeaders = await outputsRepository.GetTriggerHeadersAsync(id);
            // Step inputs persist the manifest's configured values (API keys, tokens); mask them for viewers.
            var visible = CanOperate(http) ? run : Security.ManifestSecretRedactor.Redacted(run);

            // Parked WaitForSignal steps with a per-signal restriction: tell the page who may approve and whether
            // this caller may, so it can show "Send signal" or "Requires role: …". Added only when such a step is
            // parked, so the common poll keeps the plain FlowRunRecord shape and its allocation-free write.
            var signalAuthorization = await DescribeParkedSignalRestrictionsAsync(http, run, options.Authorization.UnregisteredFlowSignals);
            var pin = await DescribePinAsync(http, id);
            if (signalAuthorization is null && pin is null)
            {
                await WriteJsonAsync(http.Response, visible);
                return;
            }

            var body = JsonSerializer.SerializeToNode(visible, _camelCaseOptions)!.AsObject();
            if (signalAuthorization is not null)
                body["signalAuthorization"] = JsonSerializer.SerializeToNode(signalAuthorization, _camelCaseOptions);
            foreach (var (name, value) in pin ?? [])
                body[name] = JsonSerializer.SerializeToNode(value, _camelCaseOptions);
            await WriteJsonAsync(http.Response, body);
        });

        MapPinningEndpoints(group);

        group.MapGet("/api/runs/{id:guid}/steps", async (HttpContext http, IFlowRunStore store, Guid id) =>
        {
            var run = await store.GetRunDetailAsync(id);
            if (run is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            IEnumerable<FlowStepRecord> steps = run.Steps ?? [];
            await WriteJsonAsync(http.Response, CanOperate(http) ? steps : steps.Select(Security.ManifestSecretRedactor.Redacted).ToList());
        });

        // Run timeline ("Events" drawer). Persisted run events were removed in 2.0; the timeline is
        // derived from the run record + its step attempts, so the JSON shape (FlowEventRecord:
        // sequence, runId, timestamp, type, stepKey, message) is unchanged for dashboard.js.
        // Cost per call: one GetRunDetailAsync (the same read /api/runs/{id} makes) plus
        // O(a log a) time / O(a) allocation in FlowRunTimeline.Build, a = attempt rows in the run;
        // skip/take page the derived list in memory. Read path only — nothing on the engine path.
        group.MapGet("/api/runs/{runId:guid}/events", async (HttpContext http, IFlowRunStore store, Guid runId) =>
        {
            var run = await store.GetRunDetailAsync(runId);
            if (run is null)
            {
                // Same as the 1.x endpoint for a run with no events: an empty list, not a 404.
                await WriteJsonAsync(http.Response, Array.Empty<FlowEventRecord>());
                return;
            }

            var query = http.Request.Query;
            var skip = query.TryGetValue("skip", out var skipValues) && int.TryParse(skipValues, out var parsedSkip)
                ? Math.Max(0, parsedSkip)
                : 0;
            var take = query.TryGetValue("take", out var takeValues) && int.TryParse(takeValues, out var parsedTake)
                ? Math.Max(1, parsedTake)
                : 200;

            // The timeline repeats the error of each attempt, so viewers get it from the masked run.
            var timeline = FlowRunTimeline.Build(CanOperate(http) ? run : Security.ManifestSecretRedactor.Redacted(run));
            IReadOnlyList<FlowEventRecord> page = skip == 0 && take >= timeline.Count
                ? timeline
                : timeline.Skip(skip).Take(take).ToArray();
            await WriteJsonAsync(http.Response, page);
        });

        group.MapGet("/api/runs/{runId:guid}/control", async (HttpContext http, IServiceProvider services, Guid runId) =>
        {
            var controlStore = services.GetService<IFlowRunControlStore>();
            if (controlStore is null)
            {
                http.Response.StatusCode = StatusCodes.Status501NotImplemented;
                await WriteJsonAsync(http.Response,new { error = "Run control store is not configured." });
                return;
            }

            var state = await controlStore.GetRunControlAsync(runId);
            if (state is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                await WriteJsonAsync(http.Response,new { error = "Run control state not found." });
                return;
            }

            await WriteJsonAsync(http.Response,state);
        });

        group.MapPost("/api/runs/{runId:guid}/cancel", async (HttpContext http, IFlowRunStore store, IServiceProvider services, Guid runId) =>
        {
            var run = await store.GetRunAsync(runId);
            if (run is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                await WriteJsonAsync(http.Response,new { error = "Run not found." });
                return;
            }

            var controlStore = services.GetService<IFlowRunControlStore>();
            if (controlStore is null)
            {
                http.Response.StatusCode = StatusCodes.Status501NotImplemented;
                await WriteJsonAsync(http.Response,new { error = "Run control store is not configured." });
                return;
            }

            string? reason = null;
            if (http.Request.ContentLength is > 0)
            {
                var maxBodyBytes = ResolveMaxBodyBytes(http);
                if (http.Request.ContentLength > maxBodyBytes)
                {
                    http.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                    await WriteJsonAsync(http.Response,new { error = $"Request body exceeds the configured cap of {maxBodyBytes} bytes." });
                    return;
                }

                JsonElement payload;
                try
                {
                    payload = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body);
                }
                catch (JsonException)
                {
                    http.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(http.Response, new { error = "Invalid JSON payload." });
                    return;
                }

                if (payload.ValueKind == JsonValueKind.Object
                    && payload.TryGetProperty("reason", out var reasonProp)
                    && reasonProp.ValueKind == JsonValueKind.String)
                {
                    // The run is cancelled all the same, and the reason is kept as it was sent.
                    reason = ReadText(reasonProp) ?? reasonProp.GetRawText().Trim('"');
                }
            }

            var accepted = await controlStore.RequestCancelAsync(runId, reason);

            // If the run has no active steps (zombie / stuck before first dispatch / orphaned
            // by host crash), no engine worker will ever check the cancel flag — close it
            // immediately. We do this even when `accepted == false`, because
            // `RequestCancelAsync` returns false in TWO cases:
            //   (a) cancel was already requested previously (legitimate "already cancelled")
            //   (b) no FlowRunControls row exists for this run (old runs created before the
            //       control store was wired, or runs whose row insertion failed)
            // For (b), the cancel flag UPDATE is a no-op but the user's intent is clear.
            // For (a), force-closing a stuck-Running run is also the right thing to do.
            var closedImmediately = false;
            if (run.Status == "Running")
            {
                var runtimeStore = services.GetService<IFlowRunRuntimeStore>();
                var hasActiveSteps = false;
                if (runtimeStore is not null)
                {
                    var statuses = await runtimeStore.GetStepStatusesAsync(runId);
                    hasActiveSteps = statuses.Values.Any(s =>
                        s is StepStatus.Running or StepStatus.Pending);
                }

                if (!hasActiveSteps)
                {
                    // Refused when a step has started since, or the run is over: then the engine acts on the cancel.
                    closedImmediately = await store.TryCompleteRunAsync(new RunCompletion(runId, "Cancelled") { IgnoresUnstartedSteps = true });
                }
            }

            if (closedImmediately)
                await RunCompletionAnnouncement.PublishAsync(services, runId, "Cancelled");
            else
                await WakeParksAsync(http, runId);

            await WriteJsonAsync(http.Response,new
            {
                success = true,
                accepted = accepted || closedImmediately,
                closedImmediately,
                message = closedImmediately
                    ? $"Run '{runId}' cancelled and closed immediately (no active steps)."
                    : accepted
                        ? $"Cancellation requested for run '{runId}'."
                        : $"Run '{runId}' was already cancelled."
            });
        });

        group.MapPost("/api/runs/{runId:guid}/steps/{stepKey}/retry", async (HttpContext http, IFlowRunStore store, Guid runId, string stepKey) =>
        {
            var run = await store.GetRunDetailAsync(runId);
            if (run is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                await WriteJsonAsync(http.Response,new { error = "Run not found." });
                return;
            }

            var step = run.Steps?.FirstOrDefault(s => s.StepKey == stepKey);
            if (step is null || step.Status != "Failed")
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(http.Response,new { error = "Step not found or is not in Failed state." });
                return;
            }

            // The check above is a stale read, so it is only the cheap answer: the engine's reset is a
            // compare-and-swap on Failed and decides. The engine dispatches the new attempt through the runtime
            // and returns; the handler never runs inside this request (RFC 2.0 S4). No request token is passed:
            // everything after the engine's durable reset must outlive a client that disconnects.
            var engine = http.RequestServices.GetRequiredService<IFlowOrchestrator>();
            var outcome = await engine.RetryStepAsync(run.FlowId, runId, stepKey);
            if (outcome is StepRetryResult { Outcome: StepRetryOutcome.ManifestUnavailable })
            {
                await WriteUnavailableAsync(http, $"The manifest version that run '{runId}' is pinned to is not available on this host. Nothing was changed; try again later.");
                return;
            }

            if (outcome is StepRetryResult { Accepted: false } rejected)
            {
                var notFailed = rejected.Outcome == StepRetryOutcome.NotFailed;
                http.Response.StatusCode = notFailed ? StatusCodes.Status400BadRequest : StatusCodes.Status409Conflict;
                await WriteJsonAsync(http.Response, new
                {
                    error = notFailed
                        ? "Step not found or is not in Failed state."
                        : $"Step '{stepKey}' is already being retried."
                });
                return;
            }

            await WriteJsonAsync(http.Response,new { success = true, message = $"Step '{stepKey}' retry enqueued." });
        });

        // The signals a run waits for. The name of one can be an expression, or left out, and the inputs of the step show it as it is written: only the waiter has the real one.
        // One point read for each parked WaitForSignal step; ?stepKey= looks at one step only.
        // A viewer gets the names that the manifest of the run has as a text, and an approver the name of each signal that they may send. The value of an expression comes from the payload or an output,
        // where it is masked for the others.
        group.MapGet("/api/runs/{runId:guid}/signals", async (HttpContext http, IFlowRunStore runStore, Guid runId) =>
        {
            var run = await runStore.GetRunDetailAsync(runId);
            if (run is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                await WriteJsonAsync(http.Response, new { error = "Run not found." });
                return;
            }

            string? stepKey = http.Request.Query.TryGetValue("stepKey", out var wanted) ? wanted.ToString() : null;
            var waiting = new List<object>();
            RunManifest? manifest = null;
            if (http.RequestServices.GetService<IFlowSignalStore>() is { } signalStore)
            {
                var parked = (run.Steps ?? []).Where(step =>
                    string.Equals(step.StepType, WaitForSignalHandler.StepTypeName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(step.Status, nameof(StepStatus.Pending), StringComparison.OrdinalIgnoreCase)
                    && (stepKey is null || string.Equals(step.StepKey, stepKey, StringComparison.Ordinal)));
                foreach (var step in parked)
                {
                    var waiter = await signalStore.GetWaiterAsync(runId, step.StepKey, http.RequestAborted);
                    if (waiter is not { DeliveredAt: null })
                        continue;

                    var isShown = CanOperate(http);
                    if (!isShown)
                    {
                        var registry = http.RequestServices.GetService<FlowRegistry>() ?? FlowRegistry.Empty;
                        manifest ??= await ResolveRunManifestAsync(http, registry, runId, run.FlowId);
                        isShown = await MayReadSignalNameAsync(http, registry, run.FlowId, manifest, waiter, options.Authorization.UnregisteredFlowSignals);
                    }

                    waiting.Add(new { stepKey = step.StepKey, signalName = isShown ? waiter.SignalName : Security.ManifestSecretRedactor.Mask, waitingSince = waiter.CreatedAt, expiresAt = waiter.ExpiresAt });
                }
            }

            await WriteJsonAsync(http.Response, waiting);
        });

        // Per-signal authorization. The access filter lets every signed-in identity through to this endpoint
        // (PerSignalAuthorizationMetadata) and the endpoint decides, before any durable write:
        //   - a restricted signal (its WaitForSignal step declares allowedRoles / authorizationPolicy) needs an
        //     identity signed in through FlowDashboard:Authorization that satisfies it. Basic Auth and anonymous
        //     callers never do, and the operator role does not bypass it;
        //   - an unrestricted signal needs the operator role, as before.
        // Existence is not leaked beyond what it was: only an operator is told a run does not exist (404);
        // every other caller gets the same 403 for a missing run as for a signal it may not deliver.
        // Authorization runs before the run-status and body checks, so only a caller already allowed to
        // deliver learns whether the run is still active or why its body was rejected.
        group.MapPost("/api/runs/{runId:guid}/signals/{signalName}", async (HttpContext http, IFlowRunStore runStore, IFlowSignalDispatcher signals, Guid runId, string signalName, [Microsoft.AspNetCore.Mvc.FromServices] FlowOrchestratorTelemetry? telemetry) =>
        {
            // Same inbound-traceparent extraction as the webhook endpoint — keeps signal delivery
            // on the caller's trace so APMs can show "approval came in here, run continued there".
            using var ingressActivity = telemetry is null ? null : InboundTraceContext.StartActivity(
                telemetry.ActivitySource,
                "flow.signal.deliver",
                ActivityKind.Server,
                http.Request.Headers.TryGetValue(InboundTraceContext.TraceparentHeaderName, out var tp) ? tp.FirstOrDefault() : null,
                http.Request.Headers.TryGetValue(InboundTraceContext.TracestateHeaderName, out var ts) ? ts.FirstOrDefault() : null);
            ingressActivity?.SetTag("flow.run_id", runId.ToString());
            ingressActivity?.SetTag("flow.signal_name", signalName);

            if (string.IsNullOrWhiteSpace(signalName))
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(http.Response, new { error = "Signal name is required." });
                return;
            }

            // One normalized name for the authorization decision AND the delivery below (see
            // SignalAuthorization.TryNormalizeRequested): otherwise a compatibility spelling could be judged
            // unrestricted here and still be folded onto a restricted waiter by the store.
            if (!Security.SignalAuthorization.TryNormalizeRequested(signalName, out var normalizedSignalName)
                || normalizedSignalName.Length == 0)
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(http.Response, new { error = "Signal name is not valid." });
                return;
            }

            signalName = normalizedSignalName;

            var access = http.Items[Security.DashboardAccess.ItemKey] as Security.DashboardAccess ?? Security.DashboardAccess.Unprotected;
            var authLogger = http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("FlowOrchestrator.Dashboard.Auth");

            var run = await runStore.GetRunAsync(runId);
            if (run is null)
            {
                // Only an operator learns that the run does not exist — the answer every caller got before
                // signals were authorized per step. Anyone else gets the 403 a refused delivery gets.
                if (!access.CanOperate)
                {
                    await DenySignalAsync(http, authLogger, access, runId, signalName, new Security.SignalAccessDecision(false, [], false, "run not found"));
                    return;
                }
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                await WriteJsonAsync(http.Response, new { error = "Run not found." });
                return;
            }

            // Registry resolved with a fallback, per the dashboard DI rule. Restrictions are read from the flows
            // registered in THIS host; a run whose flow it does not register is refused unless the host opted in
            // to the operator rule (UnregisteredFlowSignals). Same decision as run detail's canSignal. A pinned run is judged by its own version too.
            var registry = http.RequestServices.GetService<FlowRegistry>() ?? FlowRegistry.Empty;
            var decision = await Security.SignalAuthorization.DecideForRunAsync(
                http,
                access,
                registry.TryGetFlow(run.FlowId, out var flow) ? flow : null,
                await ResolveRunManifestAsync(http, registry, runId, run.FlowId),
                signalName,
                options.Authorization.UnregisteredFlowSignals);
            var isActive = string.Equals(run.Status, "Running", StringComparison.OrdinalIgnoreCase);
            if (decision.IsUnavailable && isActive)
            {
                // Not 403: a sender takes that as final and drops the approval.
                if (authLogger is not null)
                    Security.DashboardAuthLog.SignalRestrictionUnavailable(authLogger, ForLog(signalName), runId, ForLog(decision.DenialReason) ?? "unknown");
                await WriteUnavailableAsync(http, UnavailableRestrictionMessage + " The signal was not delivered; send it again later.");
                return;
            }

            if (!decision.Allowed && !decision.IsUnavailable)
            {
                await DenySignalAsync(http, authLogger, access, runId, signalName, decision);
                return;
            }

            if (!isActive)
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(http.Response, new { error = $"Run is not active (status: {run.Status})." });
                return;
            }

            // Stored with the waiter and handed to the step, so it has the same cap as the payload of a trigger.
            var maxBodyBytes = ResolveMaxBodyBytes(http);
            if (await TryReadBodyAsync(http.Request, maxBodyBytes) is not { } content)
            {
                http.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                await WriteJsonAsync(http.Response, new { error = $"Request body exceeds the configured cap of {maxBodyBytes} bytes." });
                return;
            }

            string body;
            using (content)
            using (var reader = new StreamReader(content, Encoding.UTF8))
            {
                body = await reader.ReadToEndAsync();
            }

            if (string.IsNullOrWhiteSpace(body))
            {
                body = "{}";
            }

            try
            {
                using var _ = JsonDocument.Parse(body);
            }
            catch (JsonException)
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(http.Response, new { error = "Request body must be valid JSON." });
                return;
            }

            // The dispatcher performs the durable write and the resume nudge with CancellationToken.None, so a
            // caller that disconnects here cannot strand the step; the request token is not honoured past it.
            var result = await signals.DispatchAsync(runId, signalName, body, http.RequestAborted);
            switch (result.Status)
            {
                case SignalDeliveryStatus.Delivered:
                    if (decision.IsRestricted && authLogger is not null)
                        Security.DashboardAuthLog.RestrictedSignalDelivered(authLogger, ForLog(signalName), ForLog(result.StepKey), runId, ForLog(access.UserName));
                    await WriteJsonAsync(http.Response, new
                    {
                        delivered = true,
                        stepKey = result.StepKey,
                        deliveredAt = result.DeliveredAt
                    });
                    return;
                case SignalDeliveryStatus.AlreadyDelivered:
                    http.Response.StatusCode = StatusCodes.Status409Conflict;
                    await WriteJsonAsync(http.Response, new { error = "Signal already delivered.", stepKey = result.StepKey });
                    return;
                case SignalDeliveryStatus.Expired:
                    // 410 Gone, not 404: the waiter existed but its timeoutSeconds deadline passed, so the step
                    // has timed out (or is about to be failed by its safety-net invocation) and no retry of this
                    // signal can resume it. Nothing was written.
                    http.Response.StatusCode = StatusCodes.Status410Gone;
                    await WriteJsonAsync(http.Response, new { error = $"The wait for signal '{signalName}' timed out; the signal was not delivered.", stepKey = result.StepKey });
                    return;
                default:
                    http.Response.StatusCode = StatusCodes.Status404NotFound;
                    await WriteJsonAsync(http.Response, new { error = $"No waiter registered for signal '{signalName}' on this run." });
                    return;
            }
        }).WithMetadata(Security.PerSignalAuthorizationMetadata.Instance);

        group.MapPost("/api/runs/{runId:guid}/rerun", async (HttpContext http, IFlowRunStore runStore, FlowRegistry flows, IFlowOrchestrator engine, Guid runId) =>
        {
            // Resolve options from RequestServices with a fallback default so the endpoint does
            // not require integration-test DI containers to register FlowRunControlOptions when
            // they bypass AddFlowOrchestrator. Minimal-API parameter binding would otherwise
            // 400 the request with "no service of type … registered."
            var runControlOptions = http.RequestServices.GetService<FlowOrchestrator.Core.Configuration.FlowRunControlOptions>()
                                    ?? new FlowOrchestrator.Core.Configuration.FlowRunControlOptions();

            var run = await runStore.GetRunAsync(runId);
            if (run is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                await WriteJsonAsync(http.Response, new { error = "Run not found." });
                return;
            }

            if (!flows.TryGetFlow(run.FlowId, out var flow))
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                await WriteJsonAsync(http.Response, new { error = "Flow for this run is no longer registered." });
                return;
            }

            object? data = null;
            if (!string.IsNullOrWhiteSpace(run.TriggerDataJson))
            {
                try { data = JsonDocument.Parse(run.TriggerDataJson).RootElement.Clone(); }
                catch (JsonException) { data = null; }
            }

            // Strip the caller-supplied idempotency header from the rehydrated headers.
            // Without this, replaying a webhook trigger that originally carried an
            // Idempotency-Key would hit the engine's dedup path, return the original
            // RunId, and silently drop the rerun (the user would see the success message
            // but no new run would actually start).
            // Headers live in IOutputsRepository (run detail reads them from there too); no store fills
            // FlowRunRecord.TriggerHeaders from GetRunAsync, so reading only the record replayed none and
            // every @triggerHeaders() input of the rerun resolved null. Resolved with a fallback per the
            // dashboard DI rule.
            var originalHeaders = run.TriggerHeaders;
            if (originalHeaders is null && http.RequestServices.GetService<IOutputsRepository>() is { } outputs)
                originalHeaders = await outputs.GetTriggerHeadersAsync(runId);
            var rehydratedHeaders = StripIdempotencyHeader(originalHeaders, runControlOptions.IdempotencyHeaderName);

            var triggerKey = string.IsNullOrWhiteSpace(run.TriggerKey) ? "manual" : run.TriggerKey!;
            var ctx = new TriggerContext
            {
                Flow = flow,
                PrincipalId = UserOf(http),
                Trigger = new Trigger(triggerKey, triggerKey, data, rehydratedHeaders),
                SourceRunId = runId  // lineage — links the new run back to the one being re-run
            };
            // Same reasoning as the manual trigger: a rerun of a flow that has since been disabled
            // must not report a new run id that nothing backs, and the lineage link would dangle.
            var rerunResult = await engine.TriggerAsync(ctx) as FlowTriggerResult;
            if (rerunResult is { Disabled: true })
            {
                http.Response.StatusCode = StatusCodes.Status409Conflict;
                await WriteJsonAsync(http.Response, new { runId = rerunResult.RunId, sourceRunId = runId, disabled = true, message = $"Flow '{flow.GetType().Name}' is disabled; run '{runId}' was not re-triggered." });
                return;
            }

            var rerunId = rerunResult?.RunId ?? ctx.RunId;
            await WriteJsonAsync(http.Response, new { runId = rerunId, sourceRunId = runId, message = $"Run '{runId}' re-triggered as '{rerunId}'." });
        });

        group.MapGet("/api/runs/{runId:guid}/lineage", async (HttpContext http, IFlowRunStore store, Guid runId) =>
        {
            var run = await store.GetRunAsync(runId);
            if (run is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                await WriteJsonAsync(http.Response, new { error = "Run not found." });
                return;
            }

            // Source — the run this one was re-run from (if any).
            FlowRunRecord? source = null;
            if (run.SourceRunId is { } sourceId)
            {
                source = await store.GetRunAsync(sourceId);
            }

            // Derived — runs that were re-run from THIS run (children).
            var derived = await store.GetDerivedRunsAsync(runId);

            await WriteJsonAsync(http.Response, new
            {
                runId,
                source = source is null ? null : new
                {
                    id = source.Id,
                    status = source.Status,
                    startedAt = source.StartedAt,
                    completedAt = source.CompletedAt,
                    flowName = source.FlowName
                },
                derived = derived.Select(d => new
                {
                    id = d.Id,
                    status = d.Status,
                    startedAt = d.StartedAt,
                    completedAt = d.CompletedAt,
                    flowName = d.FlowName
                })
            });
        });

        // ── Schedule management endpoints ──

        group.MapGet("/api/schedules", async (HttpContext http, IFlowStore store, IFlowScheduleStateStore scheduleStateStore, IRecurringTriggerInspector inspector) =>
        {
            var recurringJobs = await inspector.GetJobsAsync();

            var flows = await store.GetAllAsync();
            var flowLookup = flows.ToDictionary(f => f.Id);
            var states = await scheduleStateStore.GetAllAsync();
            var stateLookup = states.ToDictionary(s => s.JobId, StringComparer.Ordinal);

            // Up to 2.3 a row could be written under an id with an upper-case GUID. Whether it is that of the job, the store knows: SQL Server finds it under the right id, too, PostgreSQL does not.
            var spellings = stateLookup.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var jobId in recurringJobs.Select(j => j.Id).Where(id => !stateLookup.ContainsKey(id) && spellings.Contains(id)).ToList())
            {
                var found = await scheduleStateStore.GetAsync(jobId);
                if (found is not null)
                {
                    stateLookup[jobId] = found;
                }
            }

            // Without PersistOverrides an override lasts until the host restarts, and its row is left over then.
            var persistsOverrides = PersistsOverrides(http);

            var activeJobs = recurringJobs
                .Where(j => j.Id.StartsWith(RecurringTriggerJobId.Prefix, StringComparison.Ordinal))
                .Select(j =>
                {
                    RecurringTriggerJobId.TryParse(j.Id, out var flowId, out var triggerKey);
                    flowLookup.TryGetValue(flowId, out var flow);
                    stateLookup.TryGetValue(j.Id, out var state);
                    // On Service Bus a host knows the cron of a job only as far as it was told: another host may have taken the change.
                    var cron = !persistsOverrides ? j.Cron
                        : !string.IsNullOrWhiteSpace(state?.CronOverride) ? state.CronOverride
                        : flow?.ManifestJson is { } json && ExtractCronExpression(json, triggerKey) is { } manifestCron ? manifestCron
                        : j.Cron;
                    return new
                    {
                        jobId = j.Id,
                        flowId,
                        flowName = flow?.Name ?? "Unknown",
                        triggerKey,
                        cron,
                        nextExecution = j.NextExecution,
                        lastExecution = j.LastExecution,
                        lastJobId = j.LastJobId,
                        lastJobState = j.LastJobState,
                        timeZoneId = j.TimeZoneId,
                        paused = false
                    };
                })
                .ToList();

            var activeJobIds = activeJobs.Select(x => x.jobId).ToHashSet(StringComparer.Ordinal);
            var pausedJobs = states
                .Where(s => s.IsPaused && !activeJobIds.Contains(s.JobId))
                .Select(s => new
            {
                jobId = s.JobId,
                flowId = s.FlowId,
                flowName = s.FlowName,
                triggerKey = s.TriggerKey,
                cron = s.CronOverride ?? (flowLookup.TryGetValue(s.FlowId, out var flow) && flow.ManifestJson is { } manifest ? ExtractCronExpression(manifest, s.TriggerKey) : null) ?? "",
                nextExecution = default(DateTime?),
                lastExecution = default(DateTime?),
                // Casts to string? are load-bearing for NRT — keep anonymous-type member shape
                // identical to activeJobs (whose source IRecurringJobInfo has nullable strings),
                // otherwise the Concat below fails CS8620. CodeQL strips NRT annotations and
                // reports these as "cast-to-self"; they are not. False positives.
                lastJobId = (string?)"",
                lastJobState = (string?)"Paused",
                timeZoneId = (string?)"",
                paused = true
            });

            var result = activeJobs.Concat(pausedJobs).ToList();
            await WriteJsonAsync(http.Response,result);
        });

        group.MapPost("/api/schedules/{jobId}/trigger", async (HttpContext http, IRecurringTriggerDispatcher triggerDispatcher, IFlowScheduleStateStore scheduleStateStore, string jobId) =>
        {
            TryParseJobId(ref jobId, out _, out _);
            try
            {
                var state = await scheduleStateStore.GetAsync(jobId);
                if (state?.IsPaused == true)
                {
                    await triggerDispatcher.EnqueueTriggerAsync(state.FlowId, state.TriggerKey);
                    await WriteJsonAsync(http.Response,new { success = true, message = $"Job '{jobId}' triggered." });
                    return;
                }
                triggerDispatcher.TriggerOnce(jobId);
                await WriteJsonAsync(http.Response,new { success = true, message = $"Job '{jobId}' triggered." });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(http.Response,new { error = ex.Message });
            }
        });

        // One change of a schedule after the other: each reads the stored state, writes it, tells the runtime, and may put it back.
        // Many gates, picked by the id of the job, so that a runtime that hangs over one schedule hardly ever keeps an operator from pausing another one.
        var scheduleGates = Array.ConvertAll(new SemaphoreSlim[64], static _ => new SemaphoreSlim(1, 1));

        group.MapPost("/api/schedules/{jobId}/pause", async (HttpContext http, IRecurringTriggerDispatcher triggerDispatcher, IFlowStore store, IFlowScheduleStateStore scheduleStateStore, string jobId) =>
        {
            var sentId = jobId;
            if (!TryParseJobId(ref jobId, out var flowId, out var triggerKey))
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(http.Response,new { error = "Invalid job ID format." });
                return;
            }

            var flow = await store.GetByIdAsync(flowId);
            var flowName = flow?.Name ?? "Unknown";
            using var turn = await EnterAsync(scheduleGates, jobId, http.RequestAborted);
            var existing = await scheduleStateStore.GetAsync(jobId);

            await scheduleStateStore.SaveAsync(new FlowScheduleState
            {
                JobId = jobId,
                FlowId = flowId,
                FlowName = flowName,
                TriggerKey = triggerKey,
                IsPaused = true,
                CronOverride = OverrideOf(await CurrentCronAsync(http, jobId) ?? existing?.CronOverride, flow?.ManifestJson, triggerKey)
            });
            // When the runtime fails here, the schedule stays stored as paused. It can have removed the job all the same, and the page shows a schedule without a job only when it is paused.
            triggerDispatcher.Remove(jobId);
            if (!string.Equals(sentId, jobId, StringComparison.Ordinal))
            {
                // Up to 2.3 an id in upper case made a job of its own, which Hangfire keeps. The page still lists it, and this is how to stop it.
                triggerDispatcher.Remove(sentId);
            }

            await WriteJsonAsync(http.Response,new { success = true, message = $"Job '{jobId}' paused." });
        });

        group.MapPost("/api/schedules/{jobId}/resume", async (HttpContext http, IRecurringTriggerDispatcher triggerDispatcher, IFlowStore store, IFlowScheduleStateStore scheduleStateStore, string jobId) =>
        {
            if (!TryParseJobId(ref jobId, out var flowId, out var triggerKey))
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(http.Response,new { error = "Invalid job ID format." });
                return;
            }

            var flow = await store.GetByIdAsync(flowId);
            if (flow?.ManifestJson is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                await WriteJsonAsync(http.Response,new { error = "Flow not found." });
                return;
            }

            using var turn = await EnterAsync(scheduleGates, jobId, http.RequestAborted);
            var existing = await scheduleStateStore.GetAsync(jobId);

            // An override persisted by an older version may not parse (the cron endpoint did not validate it).
            // Fall back to the manifest cron and clear the override — what startup sync does for the same row —
            // instead of failing every Resume with a 500 until someone PUTs a valid expression.
            var cronOverride = OverrideOf(await CurrentCronAsync(http, jobId) ?? existing?.CronOverride, flow.ManifestJson, triggerKey);
            if (cronOverride is not null && !Schedules.CronExpressionValidator.IsValid(cronOverride))
            {
                cronOverride = null;
            }

            var cronExpr = cronOverride ?? ExtractCronExpression(flow.ManifestJson, triggerKey);
            if (cronExpr is null || !Schedules.CronExpressionValidator.IsValid(cronExpr))
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(http.Response,new { error = "No valid cron expression found for this trigger." });
                return;
            }

            await SaveThenRegisterAsync(
                scheduleStateStore,
                new FlowScheduleState
                {
                    JobId = jobId,
                    FlowId = flowId,
                    FlowName = flow.Name,
                    TriggerKey = triggerKey,
                    IsPaused = false,
                    CronOverride = cronOverride
                },
                existing,
                () => triggerDispatcher.RegisterOrUpdate(jobId, flowId, triggerKey, cronExpr));
            await WriteJsonAsync(http.Response,new { success = true, message = $"Job '{jobId}' resumed with cron '{cronExpr}'." });
        });

        group.MapPut("/api/schedules/{jobId}/cron", async (HttpContext http, IRecurringTriggerDispatcher triggerDispatcher, IFlowStore store, IFlowScheduleStateStore scheduleStateStore, string jobId) =>
        {
            if (!TryParseJobId(ref jobId, out var flowId, out var triggerKey))
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(http.Response,new { error = "Invalid job ID format." });
                return;
            }

            // The same capped reader as the manual-trigger endpoint: it enforces MaxBodyBytes while streaming,
            // so a chunked body (no Content-Length) is bounded too, and maps malformed JSON to a status
            // instead of an unhandled JsonException (500).
            var maxBodyBytes = ResolveMaxBodyBytes(http);
            var (bodyStatus, body) = await TryReadJsonBodyAsync(http.Request, maxBodyBytes);
            if (bodyStatus == ReadBodyStatus.TooLarge)
            {
                http.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                await WriteJsonAsync(http.Response,new { error = $"Request body exceeds the configured cap of {maxBodyBytes} bytes." });
                return;
            }
            if (bodyStatus == ReadBodyStatus.InvalidJson)
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(http.Response,new { error = "Invalid JSON payload." });
                return;
            }

            // A non-object body or a non-string cronExpression used to throw from TryGetProperty / GetString (500).
            if (body is not JsonElement { ValueKind: JsonValueKind.Object } bodyObject
                || !bodyObject.TryGetProperty("cronExpression", out var cronProp)
                || cronProp.ValueKind != JsonValueKind.String
                || ReadText(cronProp) is not { } cronText || string.IsNullOrWhiteSpace(cronText))
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(http.Response,new { error = "cronExpression is required and must be a string." });
                return;
            }
            var newCron = cronText.Trim();

            // Reject an unparseable expression BEFORE anything is persisted or scheduled: a persisted bad
            // override is re-applied on every restart, and the in-memory runtime used to stop every cron job
            // in the process on the first fire of one.
            if (!Schedules.CronExpressionValidator.IsValid(newCron))
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(http.Response,new { error = "cronExpression is not a valid 5-field or 6-field cron expression." });
                return;
            }

            var flow = await store.GetByIdAsync(flowId);
            if (flow?.ManifestJson is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                await WriteJsonAsync(http.Response,new { error = "Flow not found." });
                return;
            }

            using var turn = await EnterAsync(scheduleGates, jobId, http.RequestAborted);
            var existing = await scheduleStateStore.GetAsync(jobId);
            // Without PersistOverrides the row can say paused although a restart, or enabling the flow, has started the schedule again. A job that is there is then not paused.
            var paused = existing?.IsPaused == true && await CurrentCronAsync(http, jobId) is null;

            var changed = new FlowScheduleState
            {
                JobId = jobId,
                FlowId = flowId,
                FlowName = flow.Name,
                TriggerKey = triggerKey,
                IsPaused = paused,
                CronOverride = OverrideOf(newCron, flow.ManifestJson, triggerKey)
            };
            if (paused)
            {
                // Usually there is no job. A pause that the runtime failed to make has left it, on the old cron.
                // Before the state is stored: when the runtime fails, nothing has changed, and a job that another host makes for a resume right after it is not removed.
                triggerDispatcher.Remove(jobId);
                await scheduleStateStore.SaveAsync(changed);
            }
            else
            {
                try
                {
                    await SaveThenRegisterAsync(scheduleStateStore, changed, existing, () => triggerDispatcher.RegisterOrUpdate(jobId, flowId, triggerKey, newCron));
                }
                catch (Exception ex) when (ex is ArgumentException or FormatException)
                {
                    http.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(http.Response,new { error = "The runtime rejected cronExpression as an invalid cron expression." });
                    return;
                }
            }

            await WriteJsonAsync(http.Response,new { success = true, message = $"Cron updated to '{newCron}'." });
        });

        return endpoints;
    }

    /// <summary>
    /// Endpoint filter that turns a client disconnect into a quiet, correctly-logged response instead of
    /// an unhandled exception, on every dashboard endpoint and the webhook receiver.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="OperationCanceledException"/> is swallowed only when <see cref="HttpContext.RequestAborted"/>
    /// fired — a cancellation from any other source must still surface. No body can reach the caller, but
    /// the status code is still what access logs and <c>http.server.request.duration</c> record: leaving it
    /// at the default 200 would file an abandoned request as a success. 499 is nginx's "client closed
    /// request": not an IANA code, but the conventional one.
    /// </para>
    /// <para>
    /// <see cref="BadHttpRequestException"/> is what Kestrel throws from the request body when the client
    /// stops sending mid-upload ("Unexpected end of request content") or exceeds the server's body limit.
    /// It becomes its own status (400 / 413) with a short JSON error when the caller is still connected,
    /// and 499 with no body when it is not.
    /// </para>
    /// <para>
    /// Status writes are guarded because the status is immutable once the response has started, which is
    /// the normal case for the SSE stream.
    /// </para>
    /// </remarks>
    /// <summary>Seconds a client is asked to wait before retrying a request refused for a storage outage.</summary>
    private const string StorageOutageRetryAfterSeconds = "5";

    /// <summary>
    /// Endpoint filter that answers a transient storage outage with 503 and <c>Retry-After</c>, logged once as a
    /// warning, instead of letting the driver exception reach the server as an unhandled fault (#304).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="StorageOutage.IsTransient"/> decides what counts as an outage. A repeated request whose first run has not begun is answered the same way. Anything else — including a
    /// non-transient database error, which is a bug — propagates unchanged. Webhook providers treat 5xx as
    /// "deliver again later", and the replay and idempotency ledgers already make a redelivery safe.
    /// </para>
    /// <para>
    /// Nothing is swallowed once the caller has gone (<see cref="HttpContext.RequestAborted"/>): the disconnect
    /// filter outside this one answers that case. A response that has already started (the SSE stream) cannot
    /// change status, so it is ended quietly after the warning.
    /// </para>
    /// </remarks>
    private static async ValueTask<object?> StorageOutageFilter(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var http = ctx.HttpContext;
        try
        {
            return await next(ctx);
        }
        catch (Exception ex) when (!http.RequestAborted.IsCancellationRequested && (StorageOutage.IsTransient(ex) || StorageOutage.IsRetryLater(ex)))
        {
            var logger = http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("FlowOrchestrator.Dashboard.StorageOutage");
            if (logger is not null)
            {
                DashboardStorageLog.StorageUnavailable(logger, http.Request.Method, http.Request.Path.Value ?? string.Empty, ex);
            }

            if (http.Response.HasStarted)
            {
                return Results.Empty;
            }

            http.Response.Headers.RetryAfter = StorageOutageRetryAfterSeconds;
            return Results.Json(
                new { error = StorageOutage.IsRetryLater(ex) ? "The first request with this key has not started its run yet. Retry later." : "Flow storage is temporarily unavailable. Retry later." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>Reads a string of a request body.</summary>
    /// <param name="text">An element of the kind <see cref="JsonValueKind.String"/>.</param>
    /// <returns>The text; <see langword="null"/> when it is none: JSON can escape half of a surrogate pair (<c>\ud83d</c>), which is left when a page cuts a text in the middle of an emoji.</returns>
    private static string? ReadText(JsonElement text)
    {
        try
        {
            return text.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static async ValueTask<object?> ClientDisconnectFilter(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var http = ctx.HttpContext;
        try
        {
            return await next(ctx);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            if (!http.Response.HasStarted)
                http.Response.StatusCode = 499;
            return Results.Empty;
        }
        catch (BadHttpRequestException ex)
        {
            if (http.Response.HasStarted)
                return Results.Empty;
            if (http.RequestAborted.IsCancellationRequested)
            {
                http.Response.StatusCode = 499;
                return Results.Empty;
            }

            http.Response.StatusCode = ex.StatusCode;
            try
            {
                await WriteJsonAsync(http.Response, new { error = "The request body could not be read." });
            }
            catch (Exception writeFailure) when (writeFailure is IOException or OperationCanceledException)
            {
                // The client went away while we answered; nothing more to do.
            }
            return Results.Empty;
        }
    }

    // We deliberately avoid HttpResponse.WriteAsJsonAsync — that helper writes
    // through HttpResponse.BodyWriter (a PipeWriter), and ASP.NET Core TestHost's
    // ResponseBodyPipeWriter did not implement PipeWriter.UnflushedBytes until
    // .NET 10, breaking the integration test suite under net8/net9.
    //
    // JsonSerializer.SerializeAsync(Stream, ...) sidesteps that problem — it
    // writes through a pooled byte-buffer writer directly to the response Stream,
    // never touching the PipeWriter. This was previously implemented as
    // `WriteAsync(JsonSerializer.Serialize(value))` which round-tripped through
    // an intermediate UTF-16 string of size O(payload). For a typical
    // /api/runs response (~60 KB JSON) that intermediate alloc dominated the
    // request's GC pressure. Switching to SerializeAsync writes directly into
    // the response Stream and reduces per-request allocation by an order of
    // magnitude on the larger endpoints.
    //
    // Wire format is byte-identical: the same JsonSerializerOptions instance
    // is used in both paths.
    private static readonly JsonSerializerOptions _camelCaseOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>
    /// Writes <paramref name="value"/> as camelCase JSON, transparently
    /// negotiating Brotli or Gzip per the request's <c>Accept-Encoding</c>
    /// header. Sets <c>Vary: Accept-Encoding</c> on every response so any
    /// cache (CDN, browser, reverse proxy) keys the variants correctly.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Per-request compression uses <see cref="System.IO.Compression.CompressionLevel.Fastest"/>
    /// rather than <see cref="System.IO.Compression.CompressionLevel.Optimal"/>: the dashboard
    /// auto-refreshes every 5 s and a typical /api/runs response is
    /// 5-60 KB, so CPU per request matters more than the last few percent
    /// of compression ratio. Fastest gives ~70% reduction at a fraction of
    /// the CPU; Optimal would give ~90% but at 5-10× the CPU cost per
    /// request — net loss under realistic load.
    /// </para>
    /// <para>
    /// Wire format is byte-identical to the uncompressed variant — same
    /// <see cref="JsonSerializerOptions"/>, same camelCase policy, only
    /// the transfer encoding differs.
    /// </para>
    /// </remarks>
    internal static async Task WriteJsonAsync<T>(HttpResponse response, T value)
    {
        response.ContentType = "application/json; charset=utf-8";
        response.Headers.Vary = "Accept-Encoding";

        var accept = response.HttpContext.Request.Headers.AcceptEncoding.ToString();

        if (AcceptEncoding.Has(accept, "br"))
        {
            response.Headers.ContentEncoding = "br";
            await using var brotli = new System.IO.Compression.BrotliStream(
                response.Body, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true);
            await JsonSerializer.SerializeAsync(brotli, value, _camelCaseOptions).ConfigureAwait(false);
            return;
        }

        if (AcceptEncoding.Has(accept, "gzip"))
        {
            response.Headers.ContentEncoding = "gzip";
            await using var gzip = new System.IO.Compression.GZipStream(
                response.Body, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true);
            await JsonSerializer.SerializeAsync(gzip, value, _camelCaseOptions).ConfigureAwait(false);
            return;
        }

        await JsonSerializer.SerializeAsync(response.Body, value, _camelCaseOptions).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes a dynamically rendered text body (e.g. the Mermaid export), negotiating Brotli or Gzip per
    /// the request's <c>Accept-Encoding</c> header and setting <c>Vary: Accept-Encoding</c> on every response.
    /// </summary>
    /// <param name="response">The response to write.</param>
    /// <param name="text">The body; encoded as UTF-8.</param>
    /// <param name="contentType">The <c>Content-Type</c> header value, including the charset.</param>
    /// <remarks>
    /// <see cref="System.IO.Compression.CompressionLevel.Fastest"/>, as for <see cref="WriteJsonAsync{T}"/>:
    /// the body is rendered on every request, so encoder CPU per request outweighs the last few percent of
    /// ratio.
    /// </remarks>
    internal static async Task WriteTextAsync(HttpResponse response, string text, string contentType)
    {
        response.ContentType = contentType;
        response.Headers.Vary = "Accept-Encoding";

        var accept = response.HttpContext.Request.Headers.AcceptEncoding.ToString();
        var bytes = Encoding.UTF8.GetBytes(text);

        if (AcceptEncoding.Has(accept, "br"))
        {
            response.Headers.ContentEncoding = "br";
            await using var brotli = new System.IO.Compression.BrotliStream(
                response.Body, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true);
            await brotli.WriteAsync(bytes).ConfigureAwait(false);
            return;
        }

        if (AcceptEncoding.Has(accept, "gzip"))
        {
            response.Headers.ContentEncoding = "gzip";
            await using var gzip = new System.IO.Compression.GZipStream(
                response.Body, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true);
            await gzip.WriteAsync(bytes).ConfigureAwait(false);
            return;
        }

        await response.Body.WriteAsync(bytes).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the dashboard root HTML to the response, picking the best
    /// pre-compressed buffer for the client's <c>Accept-Encoding</c> header.
    /// </summary>
    /// <remarks>
    /// Brotli is preferred when advertised; Gzip is the universal fallback;
    /// the raw UTF-8 string is served when neither is supported.
    /// <c>Vary: Accept-Encoding</c> is set on every response so any cache
    /// (CDN, browser, reverse proxy) keys the variant correctly.
    /// </remarks>
    private static Task WriteCompressedHtmlAsync(HttpContext http, PrecompressedDashboardPage page)
    {
        http.Response.ContentType = "text/html; charset=utf-8";
        http.Response.Headers.Vary = "Accept-Encoding";

        var accept = http.Request.Headers.AcceptEncoding.ToString();

        if (AcceptEncoding.Has(accept, "br"))
        {
            http.Response.Headers.ContentEncoding = "br";
            return http.Response.Body.WriteAsync(page.BrotliBytes, 0, page.BrotliBytes.Length);
        }

        if (AcceptEncoding.Has(accept, "gzip"))
        {
            http.Response.Headers.ContentEncoding = "gzip";
            return http.Response.Body.WriteAsync(page.GzipBytes, 0, page.GzipBytes.Length);
        }

        return http.Response.WriteAsync(page.Html);
    }

    /// <summary>
    /// Default cap (1 MiB) applied to dashboard control-plane request bodies (manual trigger,
    /// cancel reason, cron update) when no <see cref="FlowDashboardOptions"/> override is configured.
    /// </summary>
    /// <remarks>
    /// Mirrors <see cref="Webhooks.WebhookSecurityOptions.MaxBodyBytes"/>. These endpoints previously
    /// read the body with no cap, so an unauthenticated-but-reachable caller could stream an
    /// arbitrarily large payload and exhaust server memory; the cap closes that gap while staying
    /// generous for normal small JSON bodies.
    /// </remarks>
    private const long DefaultControlPlaneMaxBodyBytes = 1_048_576;

    /// <summary>
    /// Resolves the maximum allowed control-plane request body size from
    /// <see cref="FlowDashboardOptions.WebhookSecurity"/> (reusing the webhook cap so a single
    /// knob governs all dashboard ingress), falling back to <see cref="DefaultControlPlaneMaxBodyBytes"/>.
    /// </summary>
    /// <remarks>
    /// Resolved from <see cref="HttpContext.RequestServices"/> with a default rather than taken as a
    /// handler parameter — the integration <c>DashboardTestServer</c> bypasses <c>AddFlowOrchestrator</c>
    /// and does not register <see cref="FlowDashboardOptions"/>, so a required parameter would 400 the request.
    /// </remarks>
    private static long ResolveMaxBodyBytes(HttpContext http) =>
        http.RequestServices.GetService<IOptions<FlowDashboardOptions>>()?.Value.WebhookSecurity.MaxBodyBytes
            ?? DefaultControlPlaneMaxBodyBytes;

    /// <summary>Reads a request body into memory, up to a cap.</summary>
    /// <param name="request">The request.</param>
    /// <param name="maxBodyBytes">The cap; it also holds for a chunked body, which declares no length.</param>
    /// <returns>The body, at its beginning; <see langword="null"/> when it is larger.</returns>
    private static async ValueTask<MemoryStream?> TryReadBodyAsync(HttpRequest request, long maxBodyBytes)
    {
        // On the declared length, before a single byte is read.
        if (request.ContentLength > maxBodyBytes)
        {
            return null;
        }

        var buffered = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(buffer.AsMemory(), request.HttpContext.RequestAborted).ConfigureAwait(false)) > 0)
        {
            if (buffered.Length + read > maxBodyBytes)
            {
                return null;
            }

            buffered.Write(buffer, 0, read);
        }

        buffered.Position = 0;
        return buffered;
    }

    /// <summary>
    /// Reads and deserialises a JSON request body, enforcing <paramref name="maxBodyBytes"/>.
    /// </summary>
    /// <param name="request">Incoming HTTP request.</param>
    /// <param name="maxBodyBytes">Hard cap on body size in bytes; bodies exceeding it return <see cref="ReadBodyStatus.TooLarge"/>.</param>
    /// <returns>
    /// A tuple of (<see cref="ReadBodyStatus"/>, deserialised body). The body is <see langword="null"/>
    /// for empty payloads and for any non-<see cref="ReadBodyStatus.Ok"/> status.
    /// </returns>
    private static async ValueTask<(ReadBodyStatus Status, object? Body)> TryReadJsonBodyAsync(HttpRequest request, long maxBodyBytes)
    {
        try
        {
            using var buffered = await TryReadBodyAsync(request, maxBodyBytes).ConfigureAwait(false);
            if (buffered is null)
            {
                return (ReadBodyStatus.TooLarge, null);
            }

            if (buffered.Length == 0)
            {
                return (ReadBodyStatus.Ok, null);
            }

            // System.Text.Json accepts invalid UTF-8 inside a JSON string and only fails when the string is
            // transcoded — later, in the engine, as a 500. Reject it here as the malformed body it is.
            if (!System.Text.Unicode.Utf8.IsValid(buffered.GetBuffer().AsSpan(0, (int)buffered.Length)))
            {
                return (ReadBodyStatus.InvalidJson, null);
            }

            buffered.Position = 0;
            var body = await JsonSerializer.DeserializeAsync<object>(buffered).ConfigureAwait(false);
            return (ReadBodyStatus.Ok, body);
        }
        catch (JsonException)
        {
            return (ReadBodyStatus.InvalidJson, null);
        }
    }

    /// <summary>Outcome of <see cref="TryReadJsonBodyAsync(HttpRequest, long)"/>.</summary>
    private enum ReadBodyStatus
    {
        /// <summary>Body read and parsed successfully (or empty/absent body).</summary>
        Ok,

        /// <summary>Body bytes are not valid JSON.</summary>
        InvalidJson,

        /// <summary>Declared or streamed body length exceeded the configured cap.</summary>
        TooLarge,
    }

    /// <summary>
    /// Fails fast when a registered flow's webhook trigger names a signature scheme that nothing can verify — an
    /// unknown name, or <c>Custom</c> with an unregistered payload strategy — instead of rejecting every delivery
    /// to it at run time.
    /// </summary>
    /// <param name="services">The root service provider.</param>
    /// <param name="webhookSecurity">The host's webhook security options.</param>
    /// <exception cref="InvalidOperationException">A webhook trigger names an unverifiable scheme.</exception>
    private static void ValidateWebhookSignatureSchemes(IServiceProvider services, WebhookSecurityOptions webhookSecurity)
    {
        // Off verifies nothing by design, so a scheme name cannot matter there. Flows are read from the root
        // provider, like the restricted-signal check; a host that registers its FlowRegistry per scope still
        // gets the request-time rejection.
        if (webhookSecurity.EnforcementMode == WebhookEnforcementMode.Off || services.GetService<FlowRegistry>() is not { } registry)
            return;

        var customVerifiers = services.GetService<WebhookCustomVerifierRegistry>();
        var checkStrategies = services.GetService<IWebhookSignatureVerifier>() is HmacSignatureVerifier;
        var customSchemes = webhookSecurity.CustomSchemes.Count == 0
            ? null
            : new Dictionary<string, WebhookSignatureSpec>(webhookSecurity.CustomSchemes, StringComparer.OrdinalIgnoreCase);
        foreach (var flow in registry.Flows)
        {
            foreach (var (key, trigger) in flow.Manifest.Triggers)
            {
                if (trigger.Type != TriggerType.Webhook)
                    continue;

                var inputs = WebhookTriggerInputs.Read(flow.Id, key, trigger.Inputs);
                // As the pipeline reads it: what is no text names no scheme that can be verified.
                if (inputs.GetValueOrDefault("webhookSignatureScheme")?.ToString() is not { } scheme
                    || customVerifiers?.Contains(scheme) == true)
                    continue;

                var spec = WebhookSignatureSpecResolver.Resolve(inputs, customSchemes);
                if (WebhookSecurityPipeline.DescribeUnverifiableScheme(scheme, spec, webhookSecurity, checkStrategies) is { } problem)
                    throw new InvalidOperationException(
                        $"Flow '{flow.GetType().Name}' ({flow.Id}), webhook trigger '{key}', sets webhookSignatureScheme to {problem}. " +
                        $"Its deliveries could never be verified and would all be rejected. Use a built-in scheme name, or register the scheme before mapping the dashboard.");
            }
        }
    }

    /// <summary>
    /// Fails fast when a registered webhook trigger is less protected than it says: it has a key that nothing checks, or an IP
    /// list that cannot be read. Such an endpoint used to be open to everybody, without a word in the log.
    /// </summary>
    /// <param name="services">The root service provider.</param>
    /// <param name="webhookSecurity">The host's webhook security options.</param>
    /// <exception cref="InvalidOperationException">A webhook trigger has such a key or list.</exception>
    /// <remarks>
    /// In <see cref="WebhookEnforcementMode.Off"/> only <c>webhookSecret</c> is looked at, as it is the only thing that is checked then.
    /// A host that registers its <see cref="FlowRegistry"/> per scope gets the request-time rejection.
    /// </remarks>
    private static void ValidateWebhookProtection(IServiceProvider services, WebhookSecurityOptions webhookSecurity)
    {
        if (services.GetService<FlowRegistry>() is not { } registry)
            return;

        var logger = services.GetService<ILoggerFactory>()?.CreateLogger("FlowOrchestrator.Dashboard.Webhooks");
        var hostVerifiers = services.GetService<WebhookCustomVerifierRegistry>();
        var runsGates = webhookSecurity.EnforcementMode != WebhookEnforcementMode.Off;
        foreach (var flow in registry.Flows)
        {
            foreach (var (key, trigger) in flow.Manifest.Triggers.Where(t => t.Value.Type == TriggerType.Webhook))
            {
                var inputs = WebhookTriggerInputs.Read(flow.Id, key, trigger.Inputs);
                var problem = WebhookTriggerInputs.DescribeUncheckedKey(inputs, checksSignatures: runsGates, hostVerifiers)
                    ?? (runsGates ? Webhooks.Network.WebhookIpRules.Read(inputs).Problem : null);
                if (problem is not null)
                    throw new InvalidOperationException($"Flow '{flow.GetType().Name}' ({flow.Id}), webhook trigger '{key}', {problem}.");
                if (runsGates && logger is not null && WebhookTriggerInputs.IsOpenToEverybody(inputs))
                    WebhookLog.WebhookIsOpen(logger, flow.Id, key);
            }
        }
    }

    /// <summary>
    /// Fails fast when identity-based access names a scheme the host never registered, and warns about
    /// unprotected dashboards and Basic Auth set-ups that are not fit for production.
    /// </summary>
    /// <param name="services">The root service provider.</param>
    /// <param name="options">The dashboard options.</param>
    /// <param name="environment">The host environment, when one is registered.</param>
    /// <param name="isDevelopment">Whether <paramref name="environment"/> is Development.</param>
    private static void ValidateAndReportAccessConfiguration(
        IServiceProvider services,
        FlowDashboardOptions options,
        Microsoft.Extensions.Hosting.IHostEnvironment? environment,
        bool isDevelopment)
    {
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger("FlowOrchestrator.Dashboard.Auth");
        var authorization = options.Authorization;
        var basic = options.BasicAuth;

        if (!authorization.IsEnabled && authorization.EffectiveAdditionalSchemes.Count > 0)
            throw new InvalidOperationException(
                "FlowDashboard:Authorization:AdditionalAuthenticationSchemes is set but AuthenticationScheme is not. Set AuthenticationScheme (for an API-only dashboard it can be the bearer scheme itself).");

        // Restricted WaitForSignal steps: a malformed restriction or an unknown policy fails here, like an
        // unknown ViewPolicy / OperatePolicy, rather than as a 403 on the first approval. Flows are read from
        // the root provider; a host that registers its FlowRegistry per scope is checked per request instead.
        var startupRegistry = services.GetService<FlowRegistry>();
        var restrictedSignals = startupRegistry is { } registry
            ? Security.SignalAuthorization.ValidateFlows(registry, services)
            : 0;
        // A limit of a webhook that cannot be read fails here rather than being ignored on every delivery. In Off there are no limits.
        if (startupRegistry is not null && options.WebhookSecurity.EnforcementMode != WebhookEnforcementMode.Off)
            WebhookSecurityPipeline.ValidateTriggerInputs(startupRegistry);
        if (restrictedSignals > 0 && !authorization.IsEnabled && logger is not null)
            Security.DashboardAuthLog.RestrictedSignalsWithoutIdentitySignIn(logger, restrictedSignals);
        if (authorization.UnregisteredFlowSignals == UnregisteredFlowSignalMode.OperatorRule && logger is not null)
            Security.DashboardAuthLog.UnregisteredFlowSignalsUseOperatorRule(logger);

        if (authorization.IsEnabled)
        {
            var schemes = services.GetService<Microsoft.AspNetCore.Authentication.IAuthenticationSchemeProvider>()
                ?? throw new InvalidOperationException(
                    "FlowDashboard:Authorization:AuthenticationScheme is set but no authentication is registered. Call services.AddAuthentication(...) with that scheme.");
            foreach (var name in authorization.EffectiveAdditionalSchemes.Prepend(authorization.EffectiveChallengeScheme!).Prepend(authorization.AuthenticationScheme!))
            {
                // Startup-only, once per scheme: the provider's lookup is a dictionary read wrapped in a Task.
                if (schemes.GetSchemeAsync(name).GetAwaiter().GetResult() is null)
                    throw new InvalidOperationException(
                        $"FlowDashboard:Authorization names the authentication scheme '{name}', which is not registered. Register it with AddAuthentication().Add…(\"{name}\").");
            }
            foreach (var policy in new[] { authorization.ViewPolicy, authorization.OperatePolicy }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!))
            {
                // Resolved in a scope: a host may register a scoped IAuthorizationPolicyProvider.
                using var policyScope = services.CreateScope();
                var policies = policyScope.ServiceProvider.GetService<Microsoft.AspNetCore.Authorization.IAuthorizationPolicyProvider>();
                if (policies?.GetPolicyAsync(policy).GetAwaiter().GetResult() is null)
                    throw new InvalidOperationException(
                        $"FlowDashboard:Authorization names the authorization policy '{policy}', which is not registered. Register it with AddAuthorization(o => o.AddPolicy(\"{policy}\", …)).");
            }
            if (logger is not null)
                Security.DashboardAuthLog.IdentityAccessEnabled(logger, authorization.AuthenticationScheme!, authorization.EffectiveChallengeScheme!, basic.IsEnabled ? "also enabled" : "disabled");
        }

        if (logger is null)
            return;

        if (!basic.IsEnabled && !authorization.IsEnabled)
        {
            // An unprotected dashboard: say so loudly outside Development, where it is now read-only
            // (or, opted back in, open to anonymous operators), and remind in Development.
            if (isDevelopment)
                Security.DashboardAuthLog.UnprotectedInDevelopment(logger);
            else if (options.AllowAnonymousOperators)
                Security.DashboardAuthLog.UnprotectedAnonymousOperators(logger, environment?.EnvironmentName ?? "unknown");
            else
                Security.DashboardAuthLog.UnprotectedReadOnly(logger, environment?.EnvironmentName ?? "unknown");
            return;
        }

        if (!basic.IsEnabled)
            return;

        if (!authorization.IsEnabled && environment is not null && !isDevelopment)
            Security.DashboardAuthLog.BasicAuthOutsideDevelopment(logger, environment.EnvironmentName);
        if (IsWeakBasicAuthPassword(basic))
            Security.DashboardAuthLog.WeakBasicAuthPassword(logger);
    }

    /// <summary>
    /// <see langword="true"/> for a Basic Auth password that is a well-known default, shorter than 12
    /// characters, or equal to the user name.
    /// </summary>
    internal static bool IsWeakBasicAuthPassword(FlowDashboardBasicAuthOptions basic)
    {
        var password = basic.Password ?? string.Empty;
        string[] wellKnown = ["admin", "password", "changeme", "secret", "123456", "12345678", "dashboard", "flows"];
        return password.Length < 12
            || string.Equals(password, basic.Username, StringComparison.OrdinalIgnoreCase)
            || Array.Exists(wellKnown, w => string.Equals(w, password, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Webhook delivery rows as stored for operators; without the body excerpt and with secret headers masked for viewers.</summary>
    private static IReadOnlyList<WebhookRejectionRecord> WebhookRowsForCaller(HttpContext http, IReadOnlyList<WebhookRejectionRecord> rows)
        => CanOperate(http) ? rows : rows.Select(Security.ManifestSecretRedactor.Redacted).ToList();

    /// <summary>Run list rows as stored for operators; without the trigger body for viewers.</summary>
    /// <remarks>
    /// Allocation-free for operators and unprotected dashboards (the common poll); viewers get a copied row
    /// and no JSON parsing.
    /// </remarks>
    private static IReadOnlyList<FlowRunRecord> RunsForCaller(HttpContext http, IReadOnlyList<FlowRunRecord> runs)
        => CanOperate(http) ? runs : runs.Select(Security.ManifestSecretRedactor.RedactedListRow).ToList();

    /// <summary>
    /// Answers a refused signal delivery with <c>403</c> and records the refusal (EventId 4108).
    /// </summary>
    /// <param name="http">The request.</param>
    /// <param name="logger">The dashboard auth logger, when logging is registered.</param>
    /// <param name="access">Who the caller is.</param>
    /// <param name="runId">The addressed run.</param>
    /// <param name="signalName">The addressed signal.</param>
    /// <param name="decision">The refusal; its reason goes to the log, its restrictions to readers' messages.</param>
    /// <remarks>
    /// The body is the same for a missing run and for any refusal when the caller may not read runs, so the
    /// endpoint does not tell such a caller which run ids exist. A viewer or operator could read the
    /// restriction from run detail anyway, so they are told which roles or policy would let them in.
    /// </remarks>
    private static Task DenySignalAsync(
        HttpContext http,
        ILogger? logger,
        Security.DashboardAccess access,
        Guid runId,
        string signalName,
        Security.SignalAccessDecision decision)
    {
        if (logger is not null)
            Security.DashboardAuthLog.SignalDeliveryDenied(logger, ForLog(signalName), runId, ForLog(access.UserName) ?? "anonymous", access.Method, decision.DenialReason ?? "refused");

        var message = "You are not allowed to deliver this signal.";
        if (access.CanView)
        {
            if (decision.FlowUnregistered)
                message += " " + UnregisteredFlowMessage;
            else if (decision.IsRestricted)
                message += " " + Security.SignalAuthorization.Describe(decision.Requirements);
            else if (!access.CanOperate)
                message += " This signal needs an operator role.";
        }

        http.Response.StatusCode = StatusCodes.Status403Forbidden;
        return WriteJsonAsync(http.Response, new { error = message });
    }

    private const string UnregisteredFlowMessage =
        "This run's flow is not registered on the dashboard host, so its signal restrictions cannot be checked and signals cannot be delivered here.";

    /// <summary>
    /// Describes, for every parked (<c>Pending</c>) <c>WaitForSignal</c> step in <paramref name="run"/> whose
    /// signal is restricted (or whose flow this host does not register, under
    /// <see cref="UnregisteredFlowSignalMode.Deny"/>), who may deliver it and whether this caller may — keyed by
    /// runtime step key; <see langword="null"/> when no such step is parked.
    /// </summary>
    /// <param name="http">The request; supplies the caller and the authorization services.</param>
    /// <param name="run">The run, with its step records.</param>
    /// <param name="unregistered">The host's <see cref="FlowDashboardAuthorizationOptions.UnregisteredFlowSignals"/>.</param>
    /// <returns>
    /// Per step: <c>allowedRoles</c> / <c>policy</c> of the step's own restriction (names only),
    /// <c>requirements</c> (every restricted step the signal name reaches), <c>misconfigured</c>,
    /// <c>flowUnregistered</c>, <c>unavailable</c>, <c>requirement</c> (sentence) and <c>canSignal</c>.
    /// </returns>
    /// <remarks>
    /// <c>canSignal</c> comes from <see cref="Security.SignalAuthorization.DecideForRunAsync"/>, the decision the signal
    /// endpoint makes, for the signal name the step waits on — so steps sharing a name get the endpoint's union
    /// rule and the page never offers a delivery the endpoint refuses. Run detail is polled while open: one pass
    /// over the step records, and one decision per distinct signal name among the parked steps.
    /// </remarks>
    private static async ValueTask<Dictionary<string, object>?> DescribeParkedSignalRestrictionsAsync(
        HttpContext http,
        FlowRunRecord run,
        UnregisteredFlowSignalMode unregistered)
    {
        if (run.Steps is not { Count: > 0 } steps)
            return null;

        RunManifest? manifest = null;
        IFlowDefinition? flow = null;
        Security.DashboardAccess? access = null;
        Dictionary<string, Security.SignalAccessDecision>? decisions = null;
        Dictionary<string, object>? described = null;
        // Per dashboard poll (CLAUDE.md hot path): a plain foreach + continue, not .Where with a closure.
        foreach (var step in steps)
        {
            if (!string.Equals(step.Status, nameof(StepStatus.Pending), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(step.StepType, WaitForSignalHandler.StepTypeName, StringComparison.OrdinalIgnoreCase))
                continue;

            if (manifest is null)
            {
                var registry = http.RequestServices.GetService<FlowRegistry>() ?? FlowRegistry.Empty;
                flow = registry.TryGetFlow(run.FlowId, out var found) ? found : null;
                manifest = await ResolveRunManifestAsync(http, registry, run.Id, run.FlowId);
                access = http.Items[Security.DashboardAccess.ItemKey] as Security.DashboardAccess ?? Security.DashboardAccess.Unprotected;
            }

            var template = manifest.Flow?.Manifest.Steps.FindStep(step.StepKey);
            var signalName = Security.SignalAuthorization.SignalNameOf(step.InputJson, template);
            decisions ??= new(StringComparer.OrdinalIgnoreCase);
            if (!decisions.TryGetValue(signalName, out var decision))
            {
                decision = await Security.SignalAuthorization.DecideForRunAsync(http, access!, flow, manifest, signalName, unregistered);
                decisions[signalName] = decision;
            }

            if (!decision.IsRestricted && !decision.FlowUnregistered && !decision.IsUnavailable)
                continue;   // operator rule: the page's view-only mode already matches it

            // Of a pinned run, the restriction that applies to the step may be the registered one; it is among the requirements.
            var own = template is null || manifest.ManifestHash is not null ? null : Security.SignalAuthorization.Read(step.StepKey, template);
            var shown = own ?? (decision.IsRestricted ? decision.Requirements[0] : null);
            var requirements = new List<object>(decision.Requirements.Count);
            var misconfigured = false;
            foreach (var requirement in decision.Requirements)
            {
                misconfigured |= requirement.Error is not null;
                requirements.Add(new { stepKey = requirement.StepKey, allowedRoles = requirement.AllowedRoles, policy = requirement.Policy });
            }

            (described ??= new(StringComparer.Ordinal))[step.StepKey] = new
            {
                allowedRoles = shown?.AllowedRoles ?? [],
                policy = shown?.Policy,
                requirements,
                misconfigured,
                flowUnregistered = decision.FlowUnregistered,
                unavailable = decision.IsUnavailable,
                canSignal = decision.Allowed,
                requirement = decision.FlowUnregistered ? UnregisteredFlowMessage
                    : decision.IsUnavailable ? UnavailableRestrictionMessage
                    : Security.SignalAuthorization.Describe(decision.Requirements),
            };
        }

        return described;
    }

    /// <summary>Strips line breaks from a caller-supplied value before it is logged, so it cannot forge log lines.</summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(value))]
    private static string? ForLog(string? value)
        => value?.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal);

    /// <summary>The name of the caller, or <see langword="null"/> for an anonymous one.</summary>
    private static string? UserOf(HttpContext http) => (http.Items[Security.DashboardAccess.ItemKey] as Security.DashboardAccess)?.UserName;

    /// <summary>Whether the caller resolved by the access filter may change state (and see secrets).</summary>
    private static bool CanOperate(HttpContext http)
        => (http.Items[Security.DashboardAccess.ItemKey] as Security.DashboardAccess ?? Security.DashboardAccess.Unprotected).CanOperate;

    private static bool SecureEquals(string left, string right)
    {
        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        return CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    /// <summary>
    /// Returns a copy of <paramref name="headers"/> with the configured idempotency header
    /// removed. Used by the rerun endpoint so a replayed webhook trigger does not collide
    /// with the original run's idempotency-key registration in the run-control store.
    /// </summary>
    private static IReadOnlyDictionary<string, string>? StripIdempotencyHeader(
        IReadOnlyDictionary<string, string>? headers,
        string? idempotencyHeaderName)
    {
        if (headers is null || string.IsNullOrWhiteSpace(idempotencyHeaderName))
        {
            return headers;
        }

        if (!headers.ContainsKey(idempotencyHeaderName))
        {
            return headers;
        }

        var copy = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
        copy.Remove(idempotencyHeaderName);
        return copy;
    }

    /// <summary>Stores a change of a schedule, and hands it to the runtime then.</summary>
    /// <param name="store">The store.</param>
    /// <param name="changed">The new state.</param>
    /// <param name="previous">The state before, if there was one.</param>
    /// <param name="register">Registers the schedule with the runtime.</param>
    /// <remarks>
    /// In this order, because the hosts of a Service Bus schedule follow the stored state: a tick of the new cron that comes before the state is stored is dropped as one of a replaced schedule. And when
    /// the store fails, the caller gets an error and the schedule runs on as before. The state is put back when the runtime fails, whatever the reason: it rejects the expression, or, as Hangfire can, does not
    /// reach its own storage. Otherwise the change that the caller was told had failed would come with the next start, and until then the page would show what is not the case.
    /// It is not put back over another change that was made on another host in the meantime; the same change cannot be told from this one.
    /// </remarks>
    private static async Task SaveThenRegisterAsync(IFlowScheduleStateStore store, FlowScheduleState changed, FlowScheduleState? previous, Action register)
    {
        // A copy: a store may hand out the object that it keeps.
        var before = new FlowScheduleState
        {
            JobId = changed.JobId,
            FlowId = changed.FlowId,
            FlowName = changed.FlowName,
            TriggerKey = changed.TriggerKey,
            IsPaused = previous?.IsPaused ?? false,
            CronOverride = previous?.CronOverride,
        };
        await store.SaveAsync(changed);
        try
        {
            register();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (await store.GetAsync(changed.JobId) is not { } stored || (stored.IsPaused == changed.IsPaused && string.Equals(stored.CronOverride, changed.CronOverride, StringComparison.Ordinal)))
            {
                await store.SaveAsync(before);
            }

            throw;
        }
    }

    /// <summary>Reads the id of a schedule that a caller sent, and writes it as every part of the library does.</summary>
    /// <param name="jobId">The id; unchanged when it is none.</param>
    /// <param name="flowId">The flow.</param>
    /// <param name="triggerKey">The cron trigger.</param>
    /// <returns><see langword="true"/> when it is the id of a schedule.</returns>
    /// <remarks>A GUID can come in upper case. The runtimes and some stores compare ids by character, so a change under that spelling made a second schedule beside the first.</remarks>
    private static bool TryParseJobId(ref string jobId, out Guid flowId, out string triggerKey)
    {
        if (!RecurringTriggerJobId.TryParse(jobId, out flowId, out triggerKey))
        {
            return false;
        }

        jobId = RecurringTriggerJobId.Create(flowId, triggerKey);
        return true;
    }

    /// <summary>Waits until nobody else on this host changes the schedule.</summary>
    /// <param name="gates">Semaphores with one place each. Two schedules can share one.</param>
    /// <param name="jobId">The schedule.</param>
    /// <param name="ct">Ends the wait; nothing has been written then.</param>
    /// <returns>Lets the next one in when it is disposed.</returns>
    private static async ValueTask<GateTurn> EnterAsync(SemaphoreSlim[] gates, string jobId, CancellationToken ct)
    {
        var gate = gates[(uint)jobId.GetHashCode(StringComparison.Ordinal) % gates.Length];
        await gate.WaitAsync(ct);
        return new GateTurn(gate);
    }

    private readonly struct GateTurn(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    /// <summary>What to store as the override of a schedule: nothing, when it is the expression of the manifest anyway.</summary>
    /// <param name="cron">The expression that was set, or <see langword="null"/>.</param>
    /// <param name="manifestJson">The manifest of the flow.</param>
    /// <param name="triggerKey">The cron trigger.</param>
    /// <returns>The override, or <see langword="null"/>.</returns>
    /// <remarks>
    /// An override wins over the manifest for good. Pausing used to store the expression of the manifest as one, so that a later deploy with another expression had no effect.
    /// A row from that time is corrected here as long as it has the expression of the current manifest. After a deploy with another one it looks like an override that somebody wanted;
    /// setting the expression of the manifest removes it.
    /// </remarks>
    private static string? OverrideOf(string? cron, string? manifestJson, string triggerKey)
        => string.IsNullOrWhiteSpace(cron) || (manifestJson is not null && string.Equals(cron.Trim(), ExtractCronExpression(manifestJson, triggerKey)?.Trim(), StringComparison.Ordinal)) ? null : cron;

    private static bool PersistsOverrides(HttpContext http) => http.RequestServices.GetService<FlowOrchestrator.Core.Configuration.FlowSchedulerOptions>()?.PersistOverrides != false;

    /// <summary>The expression that a job runs on now, on a host without <c>PersistOverrides</c>: there the stored row can be left over from before a restart, and the job is the truth.</summary>
    /// <param name="http">The request.</param>
    /// <param name="jobId">The job.</param>
    /// <returns>The expression; <see langword="null"/> when the stored row counts, or there is no such job now.</returns>
    private static async Task<string?> CurrentCronAsync(HttpContext http, string jobId)
        => !PersistsOverrides(http) && http.RequestServices.GetService<IRecurringTriggerInspector>() is { } inspector
            ? (await inspector.GetJobsAsync()).FirstOrDefault(job => string.Equals(job.Id, jobId, StringComparison.Ordinal))?.Cron
            : null;

    /// <summary>Whether somebody who is no operator may read the name of the signal that a step waits for.</summary>
    /// <param name="http">The request.</param>
    /// <param name="registry">The flows of this host.</param>
    /// <param name="flowId">The flow of the run.</param>
    /// <param name="manifest">What the run is executed from; it can be older than what this host has.</param>
    /// <param name="waiter">The step that waits.</param>
    /// <param name="unregistered">The rule for flows that this host does not have.</param>
    /// <returns><see langword="true"/> when the manifest has that name as a text, or the caller may send the signal, which needs its name.</returns>
    private static async ValueTask<bool> MayReadSignalNameAsync(
        HttpContext http, FlowRegistry registry, Guid flowId, RunManifest manifest, FlowSignalWaiter waiter, UnregisteredFlowSignalMode unregistered)
    {
        if (manifest.Flow?.Manifest.Steps.FindStep(waiter.StepKey) is { } step
            && Security.SignalAuthorization.TryGetStaticSignalName(step, out var written)
            && string.Equals(written, waiter.SignalName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var access = http.Items[Security.DashboardAccess.ItemKey] as Security.DashboardAccess ?? Security.DashboardAccess.Unprotected;
        return (await Security.SignalAuthorization.DecideForRunAsync(http, access, registry.TryGetFlow(flowId, out var flow) ? flow : null, manifest, waiter.SignalName, unregistered)).Allowed;
    }

    private static string? ExtractCronExpression(string manifestJson, string triggerKey)
    {
        try
        {
            var doc = JsonSerializer.Deserialize<JsonElement>(manifestJson);
            if (doc.ValueKind == JsonValueKind.Object
                && (doc.TryGetProperty("triggers", out var triggers) || doc.TryGetProperty("Triggers", out triggers)) && triggers.ValueKind == JsonValueKind.Object
                && triggers.TryGetProperty(triggerKey, out var trigger) && trigger.ValueKind == JsonValueKind.Object
                && (trigger.TryGetProperty("inputs", out var inputs) || trigger.TryGetProperty("Inputs", out inputs)) && inputs.ValueKind == JsonValueKind.Object
                && inputs.TryGetProperty("cronExpression", out var cron) && cron.ValueKind == JsonValueKind.String)
            {
                return cron.GetString();
            }
        }
        catch (JsonException)
        {
            // best-effort: manifest may not declare cron
        }
        return null;
    }

}
