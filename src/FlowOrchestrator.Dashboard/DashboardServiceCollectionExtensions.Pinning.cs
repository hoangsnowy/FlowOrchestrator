using System.Text.Json;
using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Dashboard;

/// <summary>The endpoints about runs that are pinned to the manifest version they started on.</summary>
/// <remarks>
/// Every service is resolved with a fallback, per the dashboard DI rule. A host that does not call <c>UseManifestPinning()</c> makes no additional store call
/// for any endpoint that existed before.
/// </remarks>
public static partial class DashboardServiceCollectionExtensions
{
    private const int BlockedRunsLimit = 200;

    private const string UnavailableRestrictionMessage =
        "This run is pinned to a manifest version whose signal restrictions cannot be checked on this host right now.";

    private static void MapPinningEndpoints(RouteGroupBuilder group)
    {
        // Parked steps of all runs, the oldest first. By default only those that have been parked long enough to be reported.
        group.MapGet("/api/runs/blocked", async (HttpContext http) =>
        {
            var includeUnreported = http.Request.Query.TryGetValue("all", out var all) && bool.TryParse(all, out var parsed) && parsed;
            var page = http.RequestServices.GetService<IFlowManifestPinStore>() is { } store
                ? await store.GetBlockedRunsAsync(includeUnreported, BlockedRunsLimit, runId: null, http.RequestAborted)
                : new BlockedRunPage { TotalCount = 0, Items = [] };
            await WriteJsonAsync(http.Response, new
            {
                totalCount = page.TotalCount,
                items = page.Items.Select(step => new
                {
                    runId = step.RunId,
                    flowId = step.FlowId,
                    stepKey = step.StepKey,
                    reason = step.Reason.ToString(),
                    detail = BlockedDetail(http, step),
                    since = step.FirstParkedAt,
                    reported = step.IsReported
                })
            });
        });

        // The manifest a run is executed from: its own version when it is pinned, else the registered one. In the format of GET /api/flows.
        group.MapGet("/api/runs/{runId:guid}/manifest", async (HttpContext http, IFlowRunStore store, Guid runId) =>
        {
            if (await store.GetRunAsync(runId) is not { } run)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                await WriteJsonAsync(http.Response, new { error = "Run not found." });
                return;
            }

            var registry = http.RequestServices.GetService<FlowRegistry>() ?? FlowRegistry.Empty;
            var manifest = await ResolveRunManifestAsync(http, registry, runId, run.FlowId);
            if (manifest.Status == RunManifestStatus.FlowNotRegistered)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                await WriteJsonAsync(http.Response, new { error = "The flow of this run is not registered on the dashboard host." });
                return;
            }

            if (manifest.Flow is not { } flow)
            {
                await WriteUnavailableAsync(http, "The manifest version that this run is pinned to is not available on this host.");
                return;
            }

            var canOperate = CanOperate(http);
            var json = JsonSerializer.Serialize(flow.Manifest, _manifestJsonOptions);
            await WriteJsonAsync(http.Response, new
            {
                flowId = run.FlowId,
                flowVersion = flow.Version,
                pinned = manifest.ManifestHash is not null,
                manifestHash = canOperate ? manifest.ManifestHash : null,
                manifestJson = canOperate ? json : Security.ManifestSecretRedactor.RedactJson(json)
            });
        });

        // The versions of a flow that were pinned, the newest first, with their runs in flight: tells when an old step handler can go.
        group.MapGet("/api/flows/{id:guid}/versions", async (HttpContext http, Guid id) =>
        {
            var versions = http.RequestServices.GetService<IFlowManifestPinStore>() is { } store
                ? await store.GetVersionUsageAsync(id, http.RequestAborted)
                : [];
            var canOperate = CanOperate(http);
            await WriteJsonAsync(http.Response, versions.Select(version => new
            {
                flowVersion = version.FlowVersion,
                manifestHash = canOperate ? version.ManifestHash : null,
                createdAt = version.CreatedAt,
                activeRuns = version.ActiveRuns
            }));
        });

        // Operators only, as every POST. The caller names the version it has seen, so that nobody releases a run they did not look at.
        group.MapPost("/api/runs/{runId:guid}/unpin", async (HttpContext http, Guid runId) =>
        {
            if (http.RequestServices.GetService<IFlowRunPinService>() is not { } pins || http.RequestServices.GetService<IFlowManifestPinStore>() is null)
            {
                http.Response.StatusCode = StatusCodes.Status501NotImplemented;
                await WriteJsonAsync(http.Response, new { error = "The storage backend of this host does not pin runs." });
                return;
            }

            var maxBodyBytes = ResolveMaxBodyBytes(http);
            var (status, body) = await TryReadJsonBodyAsync(http.Request, maxBodyBytes);
            if (status == ReadBodyStatus.TooLarge)
            {
                http.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                await WriteJsonAsync(http.Response, new { error = $"Request body exceeds the configured cap of {maxBodyBytes} bytes." });
                return;
            }

            var expected = status == ReadBodyStatus.Ok && body is JsonElement { ValueKind: JsonValueKind.Object } json
                && json.TryGetProperty("expectedManifestHash", out var hash) && hash.ValueKind == JsonValueKind.String
                    ? hash.GetString()
                    : null;
            if (string.IsNullOrWhiteSpace(expected))
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(http.Response, new { error = "The body must be {\"expectedManifestHash\": \"…\"} with the manifestHash of the run." });
                return;
            }

            var access = http.Items[Security.DashboardAccess.ItemKey] as Security.DashboardAccess ?? Security.DashboardAccess.Unprotected;
            var result = await pins.UnpinAsync(runId, expected, ForLog(access.UserName), http.RequestAborted);
            var (code, error) = result switch
            {
                UnpinRunResult.Unpinned or UnpinRunResult.AlreadyUnpinned => (StatusCodes.Status200OK, null),
                UnpinRunResult.NotFound => (StatusCodes.Status404NotFound, "Run not found."),
                UnpinRunResult.NotRunning => (StatusCodes.Status409Conflict, "The run is over."),
                _ => (StatusCodes.Status409Conflict, "The run is pinned to another manifest version than the one given.")
            };
            http.Response.StatusCode = code;
            await WriteJsonAsync(http.Response, error is null ? (object)new { success = true, result = result.ToString() } : new { error });
        });
    }

    /// <summary>The options that <c>FlowDefinitionRecord.ManifestJson</c> is written with, so that the page reads both alike.</summary>
    private static readonly JsonSerializerOptions _manifestJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>What a run is executed from. The registered flow, without a store call, on a host that does not honour pins.</summary>
    private static async ValueTask<RunManifest> ResolveRunManifestAsync(HttpContext http, FlowRegistry registry, Guid runId, Guid flowId)
    {
        if (http.RequestServices.GetService<IRunManifestResolver>() is { } resolver)
            return await resolver.ResolveAsync(runId, flowId, http.RequestAborted);

        return registry.TryGetFlow(flowId, out var flow)
            ? new RunManifest { Status = RunManifestStatus.Resolved, Flow = flow }
            : new RunManifest { Status = RunManifestStatus.FlowNotRegistered };
    }

    /// <summary>
    /// The properties run detail has in addition when the run is pinned or one of its steps is parked, or <see langword="null"/>.
    /// </summary>
    /// <remarks>Run detail is polled while it is open: one keyed read when this host honours pins, one more while a step is parked, and none otherwise.</remarks>
    private static async ValueTask<Dictionary<string, object?>?> DescribePinAsync(HttpContext http, Guid runId)
    {
        if (http.RequestServices.GetService<ManifestPinningOptions>() is not { Enabled: true } || http.RequestServices.GetService<IFlowManifestPinStore>() is not { } store)
            return null;

        var pin = await store.GetRunPinAsync(runId, http.RequestAborted);
        if (pin.ManifestHash is null && !pin.HasParks)
            return null;

        var described = new Dictionary<string, object?> { ["pinned"] = pin.ManifestHash is not null };
        if (pin.ManifestHash is not null)
        {
            described["flowVersion"] = pin.FlowVersion;
            if (CanOperate(http))
                described["manifestHash"] = pin.ManifestHash;
        }

        if (pin.HasParks)
        {
            var blocked = await store.GetBlockedRunsAsync(includeUnreported: true, BlockedRunsLimit, runId, http.RequestAborted);
            described["blocked"] = blocked.Items
                .Select(step => new { stepKey = step.StepKey, reason = step.Reason.ToString(), detail = BlockedDetail(http, step), since = step.FirstParkedAt, reported = step.IsReported })
                .ToList();
        }

        return described;
    }

    /// <summary>A pushed event without the hash of a manifest version, see <see cref="BlockedDetail"/>, and without the text of an exception.</summary>
    private static FlowLifecycleEvent EventForViewer(FlowLifecycleEvent evt) => evt switch
    {
        RunBlockedEvent { Reason: not RunBlockedReason.MissingHandler } blocked => blocked with { Detail = null },
        RunUnpinnedEvent unpinned => unpinned with { ManifestHash = string.Empty },
        StepCompletedEvent completed => completed with { FailedReason = Security.ManifestSecretRedactor.RedactError(Security.ManifestSecretRedactor.HideSignalName(completed.FailedReason, null)) },
        _ => evt
    };

    /// <summary>What is missing. For a version that is its hash, which a viewer could use to check a guess at a masked value.</summary>
    private static string? BlockedDetail(HttpContext http, BlockedStep step)
        => step.Reason == RunBlockedReason.MissingHandler || CanOperate(http) ? step.Detail : null;

    /// <summary>Lets the parked steps of a cancelled run go at once, so that the run ends within seconds instead of minutes.</summary>
    private static async Task WakeParksAsync(HttpContext http, Guid runId)
    {
        if (http.RequestServices.GetService<IFlowManifestPinStore>() is not { } store)
            return;

        try
        {
            // CancellationToken.None: the cancel request is durable already.
            await store.WakeParksAsync(runId, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The run was cancelled, whatever happens here. The timeout sweep of the engine wakes them too.
            if (http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("FlowOrchestrator.Dashboard.Pinning") is { } logger)
                DashboardPinningLog.ParksNotWoken(logger, runId, ex);
        }
    }

    /// <summary>Answers 503 with <c>Retry-After</c>: the same request can succeed later, or on another host.</summary>
    private static Task WriteUnavailableAsync(HttpContext http, string error)
    {
        http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        http.Response.Headers.RetryAfter = PinUnavailableRetryAfterSeconds;
        return WriteJsonAsync(http.Response, new { error });
    }

    /// <summary>Seconds a client is asked to wait when a version is missing: that takes a deploy, or a store that catches up.</summary>
    private const string PinUnavailableRetryAfterSeconds = "30";
}

/// <summary>Source-generated log messages of the dashboard's pinning endpoints. EventIds 4210–4219.</summary>
internal static partial class DashboardPinningLog
{
    /// <summary>Logs that the parked steps of a cancelled run could not be made due at once.</summary>
    [LoggerMessage(EventId = 4210, Level = LogLevel.Warning, Message = "Run {RunId} was cancelled, but its parked steps could not be woken. It ends when they are tried again.")]
    public static partial void ParksNotWoken(ILogger logger, Guid runId, Exception exception);
}
