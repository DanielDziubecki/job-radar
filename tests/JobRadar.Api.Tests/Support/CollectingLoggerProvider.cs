using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace JobRadar.Api.Tests.Support;

/// <summary>One captured log call: category, level, rendered message, state pairs and exception.</summary>
public sealed record CapturedLogEntry(
    string Category,
    LogLevel Level,
    string Message,
    IReadOnlyList<KeyValuePair<string, object?>> State,
    Exception? Exception)
{
    /// <summary>Every piece of text the entry carries: message, state values and the full exception chain.</summary>
    public IEnumerable<string> AllText()
    {
        yield return Message;
        foreach (var pair in State)
        {
            yield return pair.Key;
            yield return Convert.ToString(pair.Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        }

        for (var exception = Exception; exception is not null; exception = exception.InnerException)
        {
            yield return exception.Message;
            yield return exception.ToString();
        }
    }
}

/// <summary>Collects every log entry at every level, for asserting what the app would have logged.</summary>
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
            entries.Enqueue(new CapturedLogEntry(
                category,
                logLevel,
                formatter(state, exception),
                pairs?.ToList() ?? [],
                exception));
        }
    }
}
