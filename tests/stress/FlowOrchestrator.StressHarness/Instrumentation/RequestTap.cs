using System.Collections.Concurrent;

namespace FlowOrchestrator.StressHarness.Instrumentation;

/// <summary>
/// Outermost middleware state: requests in flight (with an "idle" event to wait on), the final
/// status code per endpoint kind as the server recorded it, and every exception that escaped the
/// endpoint — the server-side view of a client disconnect, which the client cannot observe.
/// </summary>
internal sealed class RequestTap
{
    private readonly ConcurrentDictionary<string, long> _statuses = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _escaped = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private int _inFlight;
    private TaskCompletionSource? _idle;

    /// <summary>Requests currently inside the pipeline.</summary>
    public int InFlight => Volatile.Read(ref _inFlight);

    /// <summary>Final status codes, keyed <c>kind status</c> (e.g. <c>webhook 499</c>).</summary>
    public IReadOnlyDictionary<string, long> Statuses => new SortedDictionary<string, long>(_statuses, StringComparer.Ordinal);

    /// <summary>Exceptions that escaped the endpoint, keyed <c>kind ExceptionType aborted=bool</c>.</summary>
    public IReadOnlyDictionary<string, long> Escaped => new SortedDictionary<string, long>(_escaped, StringComparer.Ordinal);

    /// <summary>Total escaped exceptions.</summary>
    public long EscapedCount => _escaped.Values.Sum();

    /// <summary>Clears statuses and escaped-exception counts.</summary>
    public void Reset()
    {
        _statuses.Clear();
        _escaped.Clear();
    }

    /// <summary>Completes when no request is in the pipeline (immediately if none is).</summary>
    /// <returns>The task.</returns>
    public Task WhenIdle()
    {
        lock (_gate)
        {
            if (_inFlight == 0)
            {
                return Task.CompletedTask;
            }

            _idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _idle.Task;
        }
    }

    /// <summary>The middleware body.</summary>
    /// <param name="http">The request.</param>
    /// <param name="next">The rest of the pipeline.</param>
    /// <returns>The pipeline task.</returns>
    public async Task InvokeAsync(HttpContext http, RequestDelegate next)
    {
        lock (_gate)
        {
            _inFlight++;
        }

        var kind = Classify(http.Request.Path);
        try
        {
            await next(http).ConfigureAwait(false);
            _statuses.AddOrUpdate($"{kind} {http.Response.StatusCode}", 1, static (_, n) => n + 1);
        }
        catch (Exception ex) when (RecordEscape(kind, ex, http))
        {
            // Unreachable: RecordEscape always returns false, so the exception keeps propagating
            // to Kestrel exactly as it would without the harness — the filter only observes it.
            throw;
        }
        finally
        {
            lock (_gate)
            {
                if (--_inFlight == 0 && _idle is { } idle)
                {
                    _idle = null;
                    idle.TrySetResult();
                }
            }
        }
    }

    private bool RecordEscape(string kind, Exception ex, HttpContext http)
    {
        _escaped.AddOrUpdate($"{kind} {ex.GetType().Name} aborted={http.RequestAborted.IsCancellationRequested}", 1, static (_, n) => n + 1);
        return false;
    }

    private static string Classify(PathString path)
    {
        var p = path.Value ?? string.Empty;
        if (p.Contains("/api/webhook/", StringComparison.Ordinal)) return "webhook";
        if (p.Contains("/signals/", StringComparison.Ordinal)) return "signal";
        if (p.EndsWith("/trigger", StringComparison.Ordinal)) return "trigger";
        return "other";
    }
}
