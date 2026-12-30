using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using FlowOrchestrator.StressHarness.Cli;
using FlowOrchestrator.StressHarness.Flows;
using FlowOrchestrator.StressHarness.Scenarios;

namespace FlowOrchestrator.StressHarness.Replicas;

/// <summary>
/// The coordinator's view of N worker processes sharing one database: start, kill, restart, and
/// HTTP calls routed round-robin to whichever replicas are alive (failing over on transport errors,
/// which is what a load balancer in front of them would do).
/// </summary>
internal sealed class ReplicaSet : IAsyncDisposable
{
    private HarnessOptions _options;
    private readonly string _flowSet;
    private readonly string _connectionString;
    private readonly ReplicaProcess?[] _replicas;
    private readonly Lock _gate = new();
    private readonly ConcurrentQueue<ReplicaStop> _stops = new();
    private readonly HttpClient _http;
    private int _roundRobin;

    private ReplicaSet(HarnessOptions options, string flowSet, string connectionString, int count)
    {
        _options = options;
        _flowSet = flowSet;
        _connectionString = connectionString;
        _replicas = new ReplicaProcess?[count];
        _http = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = 64, ConnectTimeout = TimeSpan.FromSeconds(5) })
        {
            Timeout = TimeSpan.FromSeconds(60),
        };
    }

    /// <summary>Error-level log lines forwarded by workers, grouped (replica id stripped).</summary>
    public ConcurrentDictionary<string, int> WorkerErrors { get; } = new(StringComparer.Ordinal);

    /// <summary>Replica count.</summary>
    public int Count => _replicas.Length;

    /// <summary>Starts <paramref name="count"/> workers; the first one alone, so the schema migration does not race.</summary>
    /// <param name="options">Coordinator options.</param>
    /// <param name="flowSet">Worker flow set.</param>
    /// <param name="connectionString">Scenario database.</param>
    /// <param name="count">Replicas.</param>
    /// <returns>The started set.</returns>
    public static async Task<ReplicaSet> StartAsync(HarnessOptions options, string flowSet, string connectionString, int count)
    {
        var set = new ReplicaSet(options, flowSet, connectionString, count);
        await set.StartReplicaAsync(0).ConfigureAwait(false);
        await Task.WhenAll(Enumerable.Range(1, count - 1).Select(set.StartReplicaAsync)).ConfigureAwait(false);
        return set;
    }

    /// <summary>(Re)starts replica <paramref name="id"/>.</summary>
    /// <param name="id">Replica number.</param>
    /// <returns>A task.</returns>
    public async Task StartReplicaAsync(int id)
    {
        var replica = await ReplicaProcess.StartAsync(
            id,
            ReplicaProcess.WorkerArgs(_options, id, _flowSet, _connectionString),
            TimeSpan.FromSeconds(120),
            (rid, line) => WorkerErrors.AddOrUpdate(line, 1, static (_, n) => n + 1)).ConfigureAwait(false);
        lock (_gate)
        {
            _replicas[id] = replica;
        }
    }

    /// <summary>Options used for every later (re)start — e.g. a new <c>--manifest-version</c> for a rolling deploy.</summary>
    /// <param name="options">The options.</param>
    public void UseOptions(HarnessOptions options) => _options = options;

    /// <summary>Gracefully stops replica <paramref name="id"/> (stdin closed, host shuts down).</summary>
    /// <param name="id">Replica number.</param>
    /// <returns>A task.</returns>
    public async Task StopReplicaAsync(int id)
    {
        ReplicaProcess? r;
        lock (_gate)
        {
            r = _replicas[id];
            _replicas[id] = null;
        }

        if (r is not null)
        {
            await StopAsync(r).ConfigureAwait(false);
        }
    }

    private async Task StopAsync(ReplicaProcess replica)
    {
        await replica.DisposeAsync().ConfigureAwait(false);
        if (replica.Stop is { } stop)
        {
            _stops.Enqueue(stop);
        }
    }

    /// <summary>
    /// Surge deploy: starts a new process for every replica, lets old and new work side by side for
    /// <paramref name="overlap"/>, then stops the old ones gracefully. No startup recovery runs after the old ones stop.
    /// </summary>
    /// <param name="overlap">How long both versions run.</param>
    /// <returns>A task.</returns>
    public async Task SurgeAsync(TimeSpan overlap)
    {
        ReplicaProcess?[] old;
        lock (_gate)
        {
            old = [.. _replicas];
        }

        await Task.WhenAll(Enumerable.Range(0, old.Length).Select(StartReplicaAsync)).ConfigureAwait(false);
        await Task.Delay(overlap).ConfigureAwait(false);
        await Task.WhenAll(old.Where(r => r is not null).Select(r => StopAsync(r!))).ConfigureAwait(false);
    }

    /// <summary>Kills every replica hard, at once.</summary>
    /// <returns>Killed pids.</returns>
    public List<int> KillAll() => Enumerable.Range(0, _replicas.Length).Select(Kill).Where(pid => pid != 0).ToList();

    /// <summary>Kills replica <paramref name="id"/> hard.</summary>
    /// <param name="id">Replica number.</param>
    /// <returns>The pid that was killed.</returns>
    public int Kill(int id)
    {
        ReplicaProcess? r;
        lock (_gate)
        {
            r = _replicas[id];
        }

        if (r is null)
        {
            return 0;
        }

        r.Kill();
        return r.Pid;
    }

    /// <summary>Ids of replicas currently alive.</summary>
    /// <returns>The ids.</returns>
    public List<int> AliveIds()
    {
        lock (_gate)
        {
            return _replicas.Where(r => r is { IsAlive: true }).Select(r => r!.ReplicaId).ToList();
        }
    }

    /// <summary>Sends a POST to the next live replica, failing over on transport errors.</summary>
    /// <param name="path">Relative path.</param>
    /// <param name="json">JSON body.</param>
    /// <param name="headers">Extra headers.</param>
    /// <returns>Status and body, or (<see langword="null"/>, <see langword="null"/>) when no replica answered.</returns>
    public Task<(HttpStatusCode? Status, string? Body)> PostAsync(string path, string json, IReadOnlyDictionary<string, string>? headers = null)
        => SendAsync(HttpMethod.Post, path, json, headers);

    /// <summary>Sends a request with <paramref name="method"/> to the next live replica, failing over on transport errors.</summary>
    /// <param name="method">HTTP method.</param>
    /// <param name="path">Relative path.</param>
    /// <param name="json">JSON body.</param>
    /// <param name="headers">Extra headers.</param>
    /// <returns>Status and body, or (<see langword="null"/>, <see langword="null"/>) when no replica answered.</returns>
    public async Task<(HttpStatusCode? Status, string? Body)> SendAsync(HttpMethod method, string path, string json, IReadOnlyDictionary<string, string>? headers = null)
    {
        for (var attempt = 0; attempt < 3 * _replicas.Length; attempt++)
        {
            Uri? baseAddress;
            lock (_gate)
            {
                var alive = _replicas.Where(r => r is { IsAlive: true, BaseAddress: not null }).ToArray();
                baseAddress = alive.Length == 0 ? null : alive[(int)((uint)Interlocked.Increment(ref _roundRobin) % alive.Length)]!.BaseAddress;
            }

            if (baseAddress is null)
            {
                await Task.Delay(250).ConfigureAwait(false);
                continue;
            }

            try
            {
                using var request = new HttpRequestMessage(method, new Uri(baseAddress, path))
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
                foreach (var (k, v) in headers ?? new Dictionary<string, string>())
                {
                    request.Headers.Add(k, v);
                }

                using var response = await _http.SendAsync(request).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if ((int)response.StatusCode >= 500)
                {
                    continue;
                }

                return (response.StatusCode, body);
            }
            catch (HttpRequestException)
            {
                // Replica died between selection and send — fail over.
            }
            catch (TaskCanceledException)
            {
                // Request timeout on a dying replica — fail over.
            }
        }

        return (null, null);
    }

    /// <summary>Triggers <paramref name="flow"/> with an idempotency key so a failed-over retry cannot start a second run.</summary>
    /// <param name="flow">Flow.</param>
    /// <param name="requestId">Idempotency key, also stored in the body.</param>
    /// <param name="body">Extra body fields.</param>
    /// <returns>The run id, or <see langword="null"/> when no replica accepted the trigger.</returns>
    public async Task<Guid?> TriggerAsync(StressFlow flow, string requestId, Dictionary<string, object?>? body = null)
    {
        body ??= [];
        body["requestId"] = requestId;
        var (status, text) = await PostAsync($"flows/api/flows/{flow.Id}/trigger", JsonSerializer.Serialize(body),
            new Dictionary<string, string> { ["Idempotency-Key"] = requestId }).ConfigureAwait(false);
        if (status != HttpStatusCode.OK || text is null)
        {
            return null;
        }

        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.TryGetProperty("runId", out var r) && r.TryGetGuid(out var g) ? g : null;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        ReplicaProcess?[] all;
        lock (_gate)
        {
            all = _replicas.ToArray();
        }

        await Task.WhenAll(all.Where(r => r is not null).Select(r => r!.DisposeAsync().AsTask())).ConfigureAwait(false);
        _http.Dispose();
    }

    /// <summary>
    /// Stops every replica gracefully, then reports and judges what the workers themselves went through: Error-level log
    /// lines, and stops that failed or had to be forced. Call it last: no replica is alive afterwards.
    /// </summary>
    /// <param name="result">Target.</param>
    /// <param name="errorsExpected">Whether the scenario makes the library log Errors; they are then only reported.</param>
    /// <param name="failureExpected">The end of the one line that the engine logs for a step that the scenario makes fail (EventId 2002, <c>Step … failed: …</c>). Any other Error still fails the scenario.</param>
    /// <returns>A task.</returns>
    /// <remarks>
    /// Both are invariants because a scenario can end with every run finished while its workers crash on shutdown. That
    /// was the first sign of a stalled delayed-job queue, and the report still said PASS.
    /// </remarks>
    public async Task ReportWorkersAsync(Reporting.ScenarioResult result, bool errorsExpected = false, string? failureExpected = null)
    {
        await Task.WhenAll(Enumerable.Range(0, _replicas.Length).Select(StopReplicaAsync)).ConfigureAwait(false);
        var stops = _stops.ToArray();
        var unclean = stops.Where(s => !s.IsClean).ToArray();
        result.Metrics["replicaStops"] = stops;
        if (stops.Length > 0)
        {
            result.Line();
            result.Line(ScenarioSupport.Inv($"Graceful replica stops: {stops.Length}, slowest {stops.Max(s => s.Seconds):0.0} s."));
        }

        ReportWorkerErrors(result);
        if (!errorsExpected)
        {
            var expected = failureExpected is null ? 0 : WorkerErrors.Where(kv => kv.Key.EndsWith("#2002|-|" + failureExpected, StringComparison.Ordinal)).Sum(kv => kv.Value);
            var other = WorkerErrors.Values.Sum() - expected;
            result.Check("no Error-level log lines from workers", other == 0, ScenarioSupport.Inv($"{other}, and {expected} for the steps that the scenario makes fail"));
        }

        result.Check(
            "every replica stopped by itself without failing",
            unclean.Length == 0,
            string.Join(", ", unclean.Select(s => ScenarioSupport.Inv($"r{s.ReplicaId}: {(s.ExitCode is { } code ? $"exit code {code}" : "killed")} after {s.Seconds:0.0} s"))));
    }

    /// <summary>Formats a grouped error table for a scenario report.</summary>
    /// <param name="result">Target.</param>
    private void ReportWorkerErrors(Reporting.ScenarioResult result)
    {
        result.Metrics["workerErrorLogs"] = WorkerErrors.ToDictionary(kv => kv.Key, kv => kv.Value);
        result.Line();
        result.Line(ScenarioSupport.Inv($"### Worker Error-level log lines: {WorkerErrors.Values.Sum()}"));
        foreach (var (line, n) in WorkerErrors.OrderByDescending(kv => kv.Value).Take(15))
        {
            result.Line(ScenarioSupport.Inv($"- ×{n} `{line.Replace("`", "'", StringComparison.Ordinal)}`"));
        }
    }
}
