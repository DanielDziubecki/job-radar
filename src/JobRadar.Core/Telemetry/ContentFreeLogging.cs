using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace JobRadar.Core.Telemetry;

/// <summary>
/// The rules that keep content out of telemetry sinks (exported logs and the console). An exception is reduced to
/// its type name: its message and stack trace can carry request data, profile or CV text. In framework categories
/// (<c>Microsoft.*</c>, <c>System.*</c>, <c>Npgsql*</c>) every structured value that is not a number, bool, enum,
/// date, time span or Guid is replaced by <see cref="Placeholder"/>: framework logs can carry SQL, URLs, headers and
/// bodies. JobRadar's own categories keep their values; their templates are written to log no content.
/// </summary>
public static partial class ContentFreeLogging
{
    /// <summary>What replaces a framework category's structured value.</summary>
    public const string Placeholder = "[omitted]";

    /// <summary>The OpenTelemetry semantic-convention attribute that carries an exception's type.</summary>
    public const string ExceptionTypeAttribute = "exception.type";

    /// <summary>The state key of a log call's message template.</summary>
    public const string OriginalFormatKey = "{OriginalFormat}";

    /// <summary>True for a framework category, whose structured values are replaced.</summary>
    public static bool IsFrameworkCategory(string? category) =>
        category is not null
        && (category.StartsWith("Microsoft.", StringComparison.Ordinal)
            || category.StartsWith("System.", StringComparison.Ordinal)
            || category.StartsWith("Npgsql", StringComparison.Ordinal));

    /// <summary>True when <paramref name="value"/> can't carry text: null, numbers, bool, enums, dates, time spans, Guids.</summary>
    public static bool IsContentFree(object? value) =>
        value is null or bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal
            or Enum or DateTime or DateTimeOffset or DateOnly or TimeOnly or TimeSpan or Guid;

    /// <summary>The value to keep for a structured value in <paramref name="category"/>.</summary>
    public static object? Sanitize(string? category, string key, object? value) =>
        key == OriginalFormatKey || !IsFrameworkCategory(category) || IsContentFree(value) ? value : Placeholder;

    /// <summary>
    /// The name an exception is recorded by: its type's full name, never its message or stack. For an
    /// <see cref="TypeOnlyException"/> stand-in it is the original exception's type, so a sink downstream of another
    /// sanitizer still records what actually failed.
    /// </summary>
    public static string ExceptionTypeName(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is TypeOnlyException typeOnly)
        {
            return typeOnly.OriginalTypeName;
        }

        var type = exception.GetType();
        return type.FullName ?? type.Name;
    }

    /// <summary>
    /// Renders <paramref name="template"/> with the values in <paramref name="values"/> by hole name, alignment and
    /// format kept; a hole with no value renders as <see cref="Placeholder"/>.
    /// </summary>
    internal static string Render(string template, IReadOnlyDictionary<string, object?> values) =>
        TemplateHole().Replace(template, match =>
        {
            if (match.Value == "{{")
            {
                return "{";
            }

            if (match.Value == "}}")
            {
                return "}";
            }

            var name = match.Groups["name"].Value.TrimStart('@', '$');
            if (!values.TryGetValue(name, out var value))
            {
                return Placeholder;
            }

            var format = match.Groups["format"].Success ? match.Groups["format"].Value : null;
            var text = value switch
            {
                null => "(null)",
                IFormattable formattable => formattable.ToString(format, CultureInfo.InvariantCulture),
                _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
            };
            if (match.Groups["align"].Success
                && int.TryParse(match.Groups["align"].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var width))
            {
                text = width < 0 ? text.PadRight(-width) : text.PadLeft(width);
            }

            return text;
        });

    [GeneratedRegex(@"\{\{|\}\}|\{(?<name>[^{}:,]+)(,(?<align>-?\d+))?(:(?<format>[^{}]*))?\}", RegexOptions.CultureInvariant)]
    private static partial Regex TemplateHole();
}

/// <summary>
/// Stands in for an exception on the way to a log sink: its <see cref="ToString"/> and <see cref="Message"/> are the
/// original exception's type name, so a formatter writes the type and nothing else. It carries no stack, inner
/// exception or message of the original, and <see cref="ContentFreeLogging.ExceptionTypeName"/> reads the original's
/// type from it, so wrapping it again keeps that type.
/// </summary>
public sealed class TypeOnlyException : Exception
{
    private readonly string _typeName;

    public TypeOnlyException(Exception original)
        : base(ContentFreeLogging.ExceptionTypeName(original)) => _typeName = ContentFreeLogging.ExceptionTypeName(original);

    /// <summary>The full type name of the exception this stands in for.</summary>
    public string OriginalTypeName => _typeName;

    public TypeOnlyException()
        : this(new InvalidOperationException())
    {
    }

    public TypeOnlyException(string message)
        : this(new InvalidOperationException(message))
    {
    }

    public TypeOnlyException(string message, Exception innerException)
        : this(innerException)
    {
    }

    /// <inheritdoc />
    public override string? StackTrace => null;

    /// <inheritdoc />
    public override string ToString() => _typeName;
}

/// <summary>
/// Wraps the console logger provider (hence the <c>Console</c> alias, so <c>Logging:Console</c> rules still apply).
/// What reaches the console's formatter is content-free: an exception becomes its type name (the formatter and the
/// log call's own formatter only ever see the type-only stand-in), and a framework category's structured values and
/// rendered message use <see cref="ContentFreeLogging.Placeholder"/>. Scopes never reach the console: the inner
/// provider gets an empty scope provider, so <c>IncludeScopes</c> writes nothing, while other providers still read the
/// shared scopes.
/// </summary>
[ProviderAlias("Console")]
internal sealed class ContentFreeConsoleLoggerProvider(ILoggerProvider inner) : ILoggerProvider, ISupportExternalScope
{
    public ILogger CreateLogger(string categoryName) => new ContentFreeLogger(categoryName, inner.CreateLogger(categoryName));

    public void SetScopeProvider(IExternalScopeProvider scopeProvider)
    {
        if (inner is ISupportExternalScope scoped)
        {
            scoped.SetScopeProvider(NoScopes.Instance);
        }
    }

    public void Dispose() => inner.Dispose();

    private sealed class ContentFreeLogger(string category, ILogger inner) : ILogger
    {
        private readonly bool _framework = ContentFreeLogging.IsFrameworkCategory(category);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!inner.IsEnabled(logLevel))
            {
                return;
            }

            var typeOnly = exception is null ? null : new TypeOnlyException(exception);
            if (!_framework)
            {
                inner.Log(logLevel, eventId, state, typeOnly, (s, _) => formatter(s, typeOnly));
                return;
            }

            var pairs = (state as IEnumerable<KeyValuePair<string, object?>>)?.ToList() ?? [];
            var sanitized = pairs
                .Select(p => new KeyValuePair<string, object?>(p.Key, ContentFreeLogging.Sanitize(category, p.Key, p.Value)))
                .ToList();
            var template = pairs.FirstOrDefault(p => p.Key == ContentFreeLogging.OriginalFormatKey).Value as string;
            var byName = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (key, value) in sanitized)
            {
                byName[key] = value;
            }

            var message = template is null ? ContentFreeLogging.Placeholder : ContentFreeLogging.Render(template, byName);
            var sanitizedState = new SanitizedState(sanitized, message);
            inner.Log(logLevel, eventId, sanitizedState, typeOnly, static (s, _) => s.ToString());
        }
    }

    /// <summary>A scope provider that holds no scopes, for the console only.</summary>
    private sealed class NoScopes : IExternalScopeProvider
    {
        public static readonly NoScopes Instance = new();

        public void ForEachScope<TState>(Action<object?, TState> callback, TState state)
        {
        }

        public IDisposable Push(object? state) => Empty.Instance;

        private sealed class Empty : IDisposable
        {
            public static readonly Empty Instance = new();

            public void Dispose()
            {
            }
        }
    }

    /// <summary>The sanitized pairs, rendering as the sanitized message (what a JSON formatter prints as state).</summary>
    private sealed class SanitizedState(IReadOnlyList<KeyValuePair<string, object?>> pairs, string message)
        : IReadOnlyList<KeyValuePair<string, object?>>
    {
        public int Count => pairs.Count;

        public KeyValuePair<string, object?> this[int index] => pairs[index];

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => pairs.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() => message;
    }
}
