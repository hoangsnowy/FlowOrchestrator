using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.StressHarness.Cli;
using FlowOrchestrator.StressHarness.Flows;
using FlowOrchestrator.StressHarness.Hosting;
using FlowOrchestrator.StressHarness.Instrumentation;
using FlowOrchestrator.StressHarness.Reporting;
using static FlowOrchestrator.StressHarness.Scenarios.ScenarioSupport;

namespace FlowOrchestrator.StressHarness.Scenarios;

/// <summary>
/// Trigger, webhook and signal requests aborted by the client at random points — mid-upload, while
/// the server processes, or on a timer — then retried with the same <c>Idempotency-Key</c>, the way
/// a well-behaved client recovers. Invariants: no request id ends with zero runs (lost) or two runs
/// (duplicated), every run finishes, every step runs once, and no aborted request surfaces as an
/// Error-level log or an exception escaping the endpoint.
/// </summary>
internal sealed class ClientDisconnectScenario : IScenario
{
    private const int ChunkBytes = 4096;
    private const int MaxAttempts = 4;

    /// <inheritdoc/>
    public string Name => "client-disconnect";

    /// <inheritdoc/>
    public async Task RunAsync(HarnessOptions options, ScenarioResult result, CancellationToken ct)
    {
        var flow = StressFlows.Disconnect();
        var instruments = new Instruments();
        result.Parameters["requests"] = options.Requests;
        result.Parameters["bodyKiB"] = options.BodyKiB;
        result.Parameters["abortFraction"] = options.AbortFraction;
        result.Parameters["httpConcurrency"] = options.Concurrency;
        result.Parameters["flow"] = "a → wait(WaitForSignal \"go\") → b; manual trigger + webhook \"stress-disconnect\"";

        await using var host = await HarnessHost.StartAsync(options, new HostProfile([flow], ConnectionString: await Databases.CreateFreshAsync(options, "disconnect", ct).ConfigureAwait(false)), instruments, ct).ConfigureAwait(false);
        using var http = HttpClients.Create(host.BaseAddress, options.Concurrency);
        var rng = new Random(options.Seed);
        var payloadPad = new string('x', options.BodyKiB * 1024);

        // ── Calibration: un-aborted latency, so timer aborts land inside the request's lifetime ──
        var calibration = new LatencyRecorder();
        var outcomes = new ConcurrentBag<RequestOutcome>();
        for (var i = 0; i < 30; i++)
        {
            var id = $"calib-{i}";
            var start = Stopwatch.GetTimestamp();
            var (status, runId, _) = await SendTriggerAsync(http, flow, id, i % 2 == 0, payloadPad, AbortPlan.None, ct).ConfigureAwait(false);
            calibration.AddElapsedMs(start);
            outcomes.Add(new RequestOutcome(id, i % 2 == 0 ? "trigger" : "webhook", "none", false, status, runId, 1));
        }

        var baseline = calibration.Summarize("ms");
        var windowMs = Math.Max(1.0, baseline.P90 * 1.5);
        result.Metrics["calibrationLatencyMs"] = baseline;
        result.Parameters["timerAbortWindowMs"] = Math.Round(windowMs, 2);

        // ── Phase A: triggers + webhooks, aborted at random points, retried with the same key ──
        var plans = new AbortPlan[options.Requests];
        var chunks = Math.Max(2, (options.BodyKiB * 1024) / ChunkBytes);
        for (var i = 0; i < plans.Length; i++)
        {
            plans[i] = rng.NextDouble() >= options.AbortFraction
                ? AbortPlan.None
                : rng.Next(3) switch
                {
                    0 => AbortPlan.MidUpload(rng.Next(1, chunks)),
                    1 => AbortPlan.AfterUpload(rng.Next(0, (int)(windowMs * 1000))),
                    _ => AbortPlan.Timer(rng.NextDouble() * windowMs),
                };
        }

        var phaseA = Stopwatch.GetTimestamp();
        await Parallel.ForEachAsync(
            Enumerable.Range(0, options.Requests),
            new ParallelOptions { MaxDegreeOfParallelism = options.Concurrency, CancellationToken = ct },
            async (i, token) =>
            {
                var id = $"req-{i}";
                var webhook = i % 2 == 1;
                var plan = plans[i];
                var (status, runId, aborted) = await SendTriggerAsync(http, flow, id, !webhook, payloadPad, plan, token).ConfigureAwait(false);
                var attempts = 1;
                while ((aborted || status is null || (int)status >= 500) && attempts < MaxAttempts)
                {
                    attempts++;
                    (status, runId, aborted) = await SendTriggerAsync(http, flow, id, !webhook, payloadPad, AbortPlan.None, token).ConfigureAwait(false);
                }

                outcomes.Add(new RequestOutcome(id, webhook ? "webhook" : "trigger", plan.Kind, plan.Kind != "none", status, runId, attempts));
            }).ConfigureAwait(false);
        await QuiesceAsync(instruments, options, ct).ConfigureAwait(false);
        var phaseASeconds = Stopwatch.GetElapsedTime(phaseA).TotalSeconds;

        // ── Reconcile: every request id → the runs that carry it in their trigger body ──
        var runStore = host.Services.GetRequiredService<IFlowRunStore>();
        var (runs, total) = await runStore.GetRunsPageAsync(flow.Id, null, 0, 1_000_000, null).ConfigureAwait(false);
        var runsByRequest = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
        var orphanRuns = 0;
        foreach (var run in runs)
        {
            var requestId = ReadRequestId(run.TriggerDataJson);
            if (requestId is null)
            {
                orphanRuns++;
                continue;
            }

            if (!runsByRequest.TryGetValue(requestId, out var list))
            {
                runsByRequest[requestId] = list = [];
            }

            list.Add(run.Id);
        }

        var lost = new List<string>();
        var duplicated = new List<string>();
        var mismatched = new List<string>();
        var failedRequests = new List<string>();
        foreach (var o in outcomes)
        {
            runsByRequest.TryGetValue(o.RequestId, out var found);
            var count = found?.Count ?? 0;
            if (o.FinalStatus != HttpStatusCode.OK)
            {
                failedRequests.Add($"{o.RequestId} ({o.Endpoint}, {o.Plan}) → {(o.FinalStatus is { } s ? ((int)s).ToString(System.Globalization.CultureInfo.InvariantCulture) : "transport error")}");
            }

            if (count == 0 && o.FinalStatus == HttpStatusCode.OK)
            {
                lost.Add($"{o.RequestId} ({o.Endpoint}, {o.Plan})");
            }
            else if (count > 1)
            {
                duplicated.Add($"{o.RequestId} ({o.Endpoint}, {o.Plan}) ×{count}");
            }
            else if (count == 1 && o.RunId is { } answered && answered != found![0])
            {
                mismatched.Add($"{o.RequestId}: answered {answered}, stored {found[0]}");
            }
        }

        var triggerTap = instruments.Http.Statuses;
        var triggerEscaped = instruments.Http.Escaped;
        instruments.Http.Reset();

        // ── Phase B: one signal per run, aborted at random points, retried until answered ──
        // Wait until every run is parked first (logical events: K waiter registrations, then K
        // WaitForSignal executions returned). Without this, a slow backend/runtime is still running
        // step `a` when the signals arrive and they are answered 404 "no waiter" — a harness artefact.
        var runIds = runs.Select(r => r.Id).ToList();
        await instruments.Store.WhenCalls(CountingFlowSignalStore.RegisterWaiterOp, runIds.Count).WaitAsync(options.SettleTimeout, ct).ConfigureAwait(false);
        await instruments.Engine.WhenCompleted(Core.Execution.WaitForSignalHandler.StepTypeName, runIds.Count).WaitAsync(options.SettleTimeout, ct).ConfigureAwait(false);
        var signalCodes = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var signalPad = new string('y', 8 * 1024);
        var signalChunks = Math.Max(2, signalPad.Length / ChunkBytes);
        await Parallel.ForEachAsync(
            runIds,
            new ParallelOptions { MaxDegreeOfParallelism = options.Concurrency, CancellationToken = ct },
            async (runId, token) =>
            {
                AbortPlan plan;
                lock (rng)
                {
                    plan = rng.NextDouble() >= options.AbortFraction
                        ? AbortPlan.None
                        : rng.Next(3) switch
                        {
                            0 => AbortPlan.MidUpload(rng.Next(1, signalChunks)),
                            1 => AbortPlan.AfterUpload(rng.Next(0, (int)(windowMs * 1000))),
                            _ => AbortPlan.Timer(rng.NextDouble() * windowMs),
                        };
                }

                var (status, aborted) = await SendSignalAsync(http, runId, signalPad, plan, token).ConfigureAwait(false);
                var attempts = 1;
                while ((aborted || status is null || (int)status >= 500) && attempts < MaxAttempts)
                {
                    attempts++;
                    (status, aborted) = await SendSignalAsync(http, runId, signalPad, AbortPlan.None, token).ConfigureAwait(false);
                }

                var key = $"{plan.Kind}{(attempts > 1 ? " +retry" : string.Empty)} → {(status is { } s ? (int)s : 0)}";
                signalCodes.AddOrUpdate(key, 1, static (_, n) => n + 1);
            }).ConfigureAwait(false);
        await QuiesceAsync(instruments, options, ct).ConfigureAwait(false);

        var stuck = await AwaitAllAsync(host, runIds, options.SettleTimeout, ct).ConfigureAwait(false);
        var wrongExecutions = 0;
        foreach (var id in runIds)
        {
            if (instruments.Ledger.Executions(id, "a") != 1 || instruments.Ledger.Executions(id, "b") != 1)
            {
                wrongExecutions++;
            }
        }

        UnobservedFaults.Flush();

        // ── Report ──
        var planCounts = outcomes.GroupBy(o => $"{o.Endpoint}/{o.Plan}").OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count());
        result.Metrics["requestsByEndpointAndAbortPlan"] = planCounts;
        result.Metrics["runsStored"] = total;
        result.Metrics["lostRequests"] = lost;
        result.Metrics["duplicatedRequests"] = duplicated;
        result.Metrics["answeredRunIdMismatch"] = mismatched;
        result.Metrics["failedRequests"] = failedRequests;
        result.Metrics["serverStatusesTriggerPhase"] = triggerTap;
        result.Metrics["escapedExceptionsTriggerPhase"] = triggerEscaped;
        result.Metrics["signalOutcomes"] = signalCodes;
        result.Metrics["serverStatusesSignalPhase"] = instruments.Http.Statuses;
        result.Metrics["escapedExceptionsSignalPhase"] = instruments.Http.Escaped;
        result.Metrics["stuckRuns"] = stuck;
        result.Metrics["unobservedTaskExceptions"] = UnobservedFaults.UnobservedTasks;

        result.Line("## Client disconnects");
        result.Line();
        result.Line(Inv($"Calibration (30 un-aborted triggers, {options.BodyKiB} KiB body): {baseline.Brief()}. Timer aborts fire uniformly in [0, {windowMs:0.0}] ms; after-upload aborts fire 0–{windowMs * 1000:0} µs after the last body byte; mid-upload aborts reset the connection after a random {ChunkBytes / 1024} KiB chunk."));
        result.Line();
        result.Line(Inv($"Phase A: {outcomes.Count} trigger/webhook request ids in {phaseASeconds:0.0} s; {total} runs stored."));
        result.Line();
        result.Line("| Endpoint / abort plan | Request ids |");
        result.Line("|---|---:|");
        foreach (var (k, v) in planCounts)
        {
            result.Line(Inv($"| {k} | {v} |"));
        }

        result.Line();
        result.Line("Server-side final status per endpoint (trigger phase; `499` = the dashboard filter's \"client closed request\"):");
        result.Line();
        foreach (var (k, v) in triggerTap)
        {
            result.Line(Inv($"- `{k}`: {v}"));
        }

        foreach (var (k, v) in triggerEscaped)
        {
            result.Line(Inv($"- **escaped the endpoint:** `{k}`: {v}"));
        }

        result.Line();
        result.Line("Signal phase — client view (`plan [+retry] → final status`):");
        result.Line();
        foreach (var (k, v) in signalCodes.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            result.Line(Inv($"- `{k}`: {v}"));
        }

        result.Line();
        result.Line("Signal phase — server view:");
        result.Line();
        foreach (var (k, v) in instruments.Http.Statuses)
        {
            result.Line(Inv($"- `{k}`: {v}"));
        }

        foreach (var (k, v) in instruments.Http.Escaped)
        {
            result.Line(Inv($"- **escaped the endpoint:** `{k}`: {v}"));
        }

        LogSection(result, instruments);

        result.Check("no lost runs (answered 200 but no run stored)", lost.Count == 0, Inv($"{lost.Count}: {string.Join(", ", lost.Take(5))}"));
        result.Check("no duplicated runs per Idempotency-Key", duplicated.Count == 0, Inv($"{duplicated.Count}: {string.Join(", ", duplicated.Take(5))}"));
        result.Check("answered run id is the stored run", mismatched.Count == 0, Inv($"{mismatched.Count}: {string.Join(", ", mismatched.Take(3))}"));
        result.Check("every request id eventually answered 200", failedRequests.Count == 0, Inv($"{failedRequests.Count}: {string.Join(", ", failedRequests.Take(5))}"));
        result.Check("no run without a request id", orphanRuns == 0, Inv($"{orphanRuns}"));
        result.Check("every run finished after its signal", stuck.Count == 0, Inv($"{stuck.Count} stuck: {string.Join(" | ", stuck.Take(3))}"));
        result.Check("each step executed exactly once", wrongExecutions == 0 && instruments.Ledger.Duplicates().Count == 0,
            Inv($"runs with a≠1 or b≠1: {wrongExecutions}; duplicated keys: {instruments.Ledger.Duplicates().Count}"));
        result.Check("no exception escaped an endpoint", triggerEscaped.Count == 0 && instruments.Http.EscapedCount == 0,
            Inv($"trigger phase: {triggerEscaped.Values.Sum()}, signal phase: {instruments.Http.EscapedCount}"));
        result.Check("aborted requests never logged as errors", instruments.Logs.Errors == 0, Inv($"{instruments.Logs.Errors} Error-level entries (see table)"));
        result.Check("no unobserved task exceptions", UnobservedFaults.UnobservedTasks == 0, Inv($"{UnobservedFaults.UnobservedTasks}"));
    }

    private static async Task QuiesceAsync(Instruments instruments, HarnessOptions options, CancellationToken ct)
    {
        // A request the client already abandoned may not have reached the pipeline yet; wait for idle
        // twice around a short grace period. This is a measurement settle, not an assertion timer.
        await instruments.Http.WhenIdle().WaitAsync(options.SettleTimeout, ct).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        await instruments.Http.WhenIdle().WaitAsync(options.SettleTimeout, ct).ConfigureAwait(false);
    }

    private static string? ReadRequestId(string? triggerJson)
    {
        if (string.IsNullOrEmpty(triggerJson))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(triggerJson);
        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("requestId", out var id) ? id.GetString() : null;
    }

    private static async Task<(HttpStatusCode? Status, Guid? RunId, bool Aborted)> SendTriggerAsync(
        HttpClient http, StressFlow flow, string requestId, bool manual, string pad, AbortPlan plan, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { requestId, pad }));
        var url = manual ? $"flows/api/flows/{flow.Id}/trigger" : $"flows/api/webhook/{StressFlows.DisconnectWebhookSlug}";
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Add("Idempotency-Key", requestId);
        var (status, text, aborted) = await SendAsync(http, request, body, plan, ct).ConfigureAwait(false);
        Guid? runId = null;
        if (status == HttpStatusCode.OK && text is not null)
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("runId", out var r) && r.TryGetGuid(out var g))
            {
                runId = g;
            }
        }

        return (status, runId, aborted);
    }

    private static async Task<(HttpStatusCode? Status, bool Aborted)> SendSignalAsync(HttpClient http, Guid runId, string pad, AbortPlan plan, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { pad }));
        using var request = new HttpRequestMessage(HttpMethod.Post, $"flows/api/runs/{runId}/signals/{StressFlows.SignalName}");
        var (status, _, aborted) = await SendAsync(http, request, body, plan, ct).ConfigureAwait(false);
        return (status, aborted);
    }

    private static async Task<(HttpStatusCode? Status, string? Body, bool Aborted)> SendAsync(
        HttpClient http, HttpRequestMessage request, byte[] body, AbortPlan plan, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        request.Content = new AbortingContent(body, plan, cts);
        if (plan.TimerMs is { } ms)
        {
            cts.CancelAfter(TimeSpan.FromMilliseconds(ms));
        }

        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return (response.StatusCode, text, false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, null, true);
        }
        catch (HttpRequestException) when (plan.Kind != "none")
        {
            return (null, null, true);
        }
        catch (HttpRequestException)
        {
            return (null, null, false);
        }
    }

    private sealed record RequestOutcome(string RequestId, string Endpoint, string Plan, bool AbortPlanned, HttpStatusCode? FinalStatus, Guid? RunId, int Attempts);

    /// <summary>Where (if anywhere) the client abandons a request.</summary>
    /// <param name="Kind"><c>none</c>, <c>mid-upload</c>, <c>after-upload</c> or <c>timer</c>.</param>
    /// <param name="AtChunk">Mid-upload: reset the connection before writing this chunk.</param>
    /// <param name="AfterUploadMicros">After-upload: spin this long after the last byte, then cancel.</param>
    /// <param name="TimerMs">Timer: cancel this long after sending starts.</param>
    private sealed record AbortPlan(string Kind, int? AtChunk = null, int? AfterUploadMicros = null, double? TimerMs = null)
    {
        public static readonly AbortPlan None = new("none");

        public static AbortPlan MidUpload(int chunk) => new("mid-upload", AtChunk: chunk);

        public static AbortPlan AfterUpload(int micros) => new("after-upload", AfterUploadMicros: micros);

        public static AbortPlan Timer(double ms) => new("timer", TimerMs: ms);
    }

    /// <summary>Request body written in 4 KiB chunks so the client can abandon the request mid-upload.</summary>
    private sealed class AbortingContent : HttpContent
    {
        private readonly byte[] _body;
        private readonly AbortPlan _plan;
        private readonly CancellationTokenSource _cts;

        public AbortingContent(byte[] body, AbortPlan plan, CancellationTokenSource cts)
        {
            _body = body;
            _plan = plan;
            _cts = cts;
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var chunk = 0;
            for (var offset = 0; offset < _body.Length; offset += ChunkBytes, chunk++)
            {
                if (_plan.AtChunk == chunk)
                {
                    await _cts.CancelAsync().ConfigureAwait(false);
                    throw new OperationCanceledException("Harness: client abandons the request mid-upload.", _cts.Token);
                }

                await stream.WriteAsync(_body.AsMemory(offset, Math.Min(ChunkBytes, _body.Length - offset)), cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                await Task.Yield();
            }

            if (_plan.AfterUploadMicros is { } micros)
            {
                var cts = _cts;
                _ = Task.Run(() =>
                {
                    var until = Stopwatch.GetTimestamp() + (micros * Stopwatch.Frequency / 1_000_000);
                    while (Stopwatch.GetTimestamp() < until)
                    {
                        Thread.SpinWait(50);
                    }

                    try
                    {
                        cts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // The request already finished and disposed its token source.
                    }
                });
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _body.Length;
            return true;
        }
    }
}
