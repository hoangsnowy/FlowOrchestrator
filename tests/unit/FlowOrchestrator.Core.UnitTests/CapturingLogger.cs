using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Core.Tests;

/// <summary>Keeps the lines that are logged, for a test that asserts on what an operator gets to read.</summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    private readonly ConcurrentQueue<(int Id, LogLevel Level, string Message)> _lines = new();

    /// <summary>The lines so far, in order.</summary>
    public IReadOnlyList<(int Id, LogLevel Level, string Message)> Lines => [.. _lines];

    /// <summary>The event ids so far, in order.</summary>
    public IEnumerable<int> Ids => _lines.Select(line => line.Id);

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => _lines.Enqueue((eventId.Id, logLevel, formatter(state, exception)));
}
