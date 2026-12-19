using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace JobRadar.Api.Tests.Support;

/// <summary>
/// One captured log call: category, level, rendered message, state pairs, exception, and the text of every logging
/// scope active when it was written (each scope's ToString and its key/value pairs).
/// </summary>
public sealed record CapturedLogEntry(
    string Category,
    LogLevel Level,
    string Message,
    IReadOnlyList<KeyValuePair<string, object?>> State,
    Exception? Exception,
    IReadOnlyList<string>? Scopes = null,
    EventId EventId = default)
{
    /// <summary>Every piece of text the entry carries: message, state values, active scopes and the full exception chain.</summary>
    public IEnumerable<string> AllText()
    {
        yield return Message;
        foreach (var pair in State)
        {
            yield return pair.Key;
            yield return Convert.ToString(pair.Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        }

        foreach (var scope in Scopes ?? [])
        {
            yield return scope;
        }

        for (var exception = Exception; exception is not null; exception = exception.InnerException)
        {
            yield return exception.Message;
            yield return exception.ToString();
        }
    }
}

/// <summary>
/// Collects every log entry at every level, with the logging scopes active at the time, for asserting what the app
/// would have logged. Scopes come from the logger factory's shared scope provider (as console and OTLP providers
/// read them); without one, the provider keeps its own.
/// </summary>
public sealed class CollectingLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private readonly ConcurrentQueue<CapturedLogEntry> _entries = new();
    private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

    public IReadOnlyCollection<CapturedLogEntry> Entries => _entries.ToArray();

    public ILogger CreateLogger(string categoryName) => new CollectingLogger(categoryName, _entries, () => _scopes);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public void Dispose()
    {
    }

    private sealed class CollectingLogger(
        string category,
        ConcurrentQueue<CapturedLogEntry> entries,
        Func<IExternalScopeProvider> scopes) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => scopes().Push(state);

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
                exception,
                ScopeTexts(),
                eventId));
        }

        private List<string> ScopeTexts()
        {
            var texts = new List<string>();
            scopes().ForEachScope(
                static (scope, list) =>
                {
                    list.Add(Convert.ToString(scope, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);
                    if (scope is IEnumerable<KeyValuePair<string, object?>> pairs)
                    {
                        foreach (var pair in pairs)
                        {
                            list.Add(pair.Key);
                            list.Add(Convert.ToString(pair.Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);
                        }
                    }
                },
                texts);
            return texts;
        }
    }
}
