using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.StressHarness.Instrumentation;

/// <summary>
/// Logger provider that keeps every Warning+ entry the host emits, grouped by
/// (level, category, event id, exception type). Client-disconnect asserts on it: an aborted
/// request must not surface as an Error-level "unhandled exception" (CLAUDE.md).
/// </summary>
internal sealed class LogCapture : ILoggerProvider
{
    private readonly ConcurrentDictionary<string, CapturedLogGroup> _groups = new(StringComparer.Ordinal);
    private long _errors;
    private long _warnings;

    /// <summary>Optional sink for Error+ entries as they happen (worker processes forward them to the coordinator over stdout).</summary>
    public Action<string>? Echo { get; set; }

    /// <summary>Error + Critical entries captured since the last reset.</summary>
    public long Errors => Interlocked.Read(ref _errors);

    /// <summary>Warning entries captured since the last reset.</summary>
    public long Warnings => Interlocked.Read(ref _warnings);

    /// <summary>Grouped entries, most frequent first.</summary>
    /// <returns>The groups.</returns>
    public IReadOnlyList<CapturedLogGroup> Groups()
        => _groups.Values.OrderByDescending(g => g.Count).ToList();

    /// <summary>Forgets everything captured so far.</summary>
    public void Reset()
    {
        _groups.Clear();
        Interlocked.Exchange(ref _errors, 0);
        Interlocked.Exchange(ref _warnings, 0);
    }

    /// <summary>Records an entry that did not come through <see cref="ILogger"/> (unobserved task / AppDomain exceptions).</summary>
    /// <param name="level">Severity.</param>
    /// <param name="category">Source label.</param>
    /// <param name="exception">The exception, if any.</param>
    /// <param name="message">Message text.</param>
    public void Add(LogLevel level, string category, Exception? exception, string message)
    {
        if (level >= LogLevel.Error)
        {
            Interlocked.Increment(ref _errors);
            Echo?.Invoke($"{level}|{category}|{exception?.GetType().FullName ?? "-"}|{Truncate(message)?.ReplaceLineEndings(" ")}");
        }
        else
        {
            Interlocked.Increment(ref _warnings);
        }

        var exceptionType = exception?.GetType().FullName ?? "-";
        var key = $"{level}|{category}|{exceptionType}";
        var group = _groups.GetOrAdd(key, _ => new CapturedLogGroup(level.ToString(), category, exceptionType, Truncate(message), Truncate(exception?.Message)));
        Interlocked.Increment(ref group.CountField);
    }

    /// <inheritdoc/>
    public ILogger CreateLogger(string categoryName) => new CapturingLogger(this, categoryName);

    /// <inheritdoc/>
    public void Dispose()
    {
    }

    private static string? Truncate(string? s) => s is null ? null : s.Length <= 300 ? s : s[..300] + "…";

    private sealed class CapturingLogger(LogCapture owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var label = eventId.Id != 0 ? $"{category}#{eventId.Id}" : category;
            owner.Add(logLevel, label, exception, formatter(state, exception));
        }
    }
}

/// <summary>One group of identical log entries.</summary>
/// <param name="Level">Severity.</param>
/// <param name="Category">Logger category, with <c>#eventId</c> when present.</param>
/// <param name="ExceptionType">Full type name of the attached exception, or <c>-</c>.</param>
/// <param name="FirstMessage">Message of the first entry in the group.</param>
/// <param name="FirstExceptionMessage">Exception message of the first entry in the group.</param>
internal sealed record CapturedLogGroup(string Level, string Category, string ExceptionType, string? FirstMessage, string? FirstExceptionMessage)
{
    /// <summary>Backing counter, incremented with <see cref="Interlocked"/>.</summary>
    internal long CountField;

    /// <summary>Entries in this group.</summary>
    public long Count => Interlocked.Read(ref CountField);
}
