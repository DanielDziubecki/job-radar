using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace JobRadar.Worker.Tests;

/// <summary>One captured log call.</summary>
public sealed record CapturedLogEntry(
    string Category,
    LogLevel Level,
    string Message,
    IReadOnlyList<KeyValuePair<string, object?>> State)
{
    /// <summary>The message template, from the structured state.</summary>
    public string? Template =>
        State.FirstOrDefault(p => p.Key == "{OriginalFormat}").Value as string;
}

/// <summary>Collects every log entry for assertions.</summary>
public sealed class CollectingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<CapturedLogEntry> _entries = new();

    public IReadOnlyCollection<CapturedLogEntry> Entries => _entries.ToArray();

    public ILogger CreateLogger(string categoryName) => new CollectingLogger(categoryName, _entries);

    public void Dispose()
    {
    }

    private sealed class CollectingLogger(string category, ConcurrentQueue<CapturedLogEntry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var pairs = state as IEnumerable<KeyValuePair<string, object?>>;
            entries.Enqueue(new CapturedLogEntry(category, logLevel, formatter(state, exception), pairs?.ToList() ?? []));
        }
    }
}
