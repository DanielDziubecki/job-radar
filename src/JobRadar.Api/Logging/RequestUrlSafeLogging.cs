using System.Globalization;
using System.Text.RegularExpressions;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JobRadar.Api.Logging;

/// <summary>
/// Keeps request URLs and sign-in protocol values out of every log provider. ASP.NET Core's hosting diagnostics log
/// each request's full URL at Information/Debug ("Request starting …?token=…", "/signin-oidc?code=…&amp;state=…"), and
/// the authentication handlers and IdentityModel can log protocol messages (code, state, tokens, error bodies). A
/// filter rule can be outranked by a provider-specific rule in configuration, so the cap sits in the logger factory
/// itself, whatever the filter rules say:
/// <list type="bullet">
/// <item>hosting diagnostics and the Npgsql driver pass on only warnings and above;</item>
/// <item>authentication and IdentityModel categories pass on only warnings and above, with every string value
/// replaced by <see cref="ContentFreeLogging.Placeholder"/>, exceptions reduced to their type name, and no scopes of
/// their own, for every provider.</item>
/// </list>
/// </summary>
internal static partial class RequestUrlSafeLogging
{
    /// <summary>The ASP.NET Core category that logs request URLs.</summary>
    public const string HostingDiagnosticsCategory = "Microsoft.AspNetCore.Hosting.Diagnostics";

    /// <summary>
    /// The Npgsql driver's categories. Since the driver logs through the host (#61), its Trace/Debug connection and
    /// command logs carry the database host, port and name and the SQL text; the API's health probes must not.
    /// </summary>
    public const string NpgsqlCategoryPrefix = "Npgsql";

    /// <summary>The prefixes of the categories that can log sign-in protocol values.</summary>
    public static readonly IReadOnlyList<string> AuthenticationCategoryPrefixes =
        ["Microsoft.AspNetCore.Authentication", "Microsoft.IdentityModel"];

    /// <summary>Replaces the <see cref="ILoggerFactory"/> with one that applies the caps above.</summary>
    public static IServiceCollection AddRequestUrlSafeLogging(this IServiceCollection services)
    {
        services.AddLogging();
        services.Replace(ServiceDescriptor.Singleton<ILoggerFactory>(
            provider => new CappedLoggerFactory(ActivatorUtilities.CreateInstance<LoggerFactory>(provider))));
        return services;
    }

    private sealed class CappedLoggerFactory(ILoggerFactory inner) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName)
        {
            var logger = inner.CreateLogger(categoryName);
            if (AuthenticationCategoryPrefixes.Any(prefix => categoryName.StartsWith(prefix, StringComparison.Ordinal)))
            {
                return new ProtocolSafeLogger(logger);
            }

            return categoryName.StartsWith(HostingDiagnosticsCategory, StringComparison.Ordinal)
                || categoryName.StartsWith(NpgsqlCategoryPrefix, StringComparison.Ordinal)
                ? new WarningAndAboveLogger(logger)
                : logger;
        }

        public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

        public void Dispose() => inner.Dispose();
    }

    private sealed class WarningAndAboveLogger(ILogger inner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning && inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                inner.Log(logLevel, eventId, state, exception, formatter);
            }
        }
    }

    /// <summary>Warnings and above only; string values, exception details and the category's own scopes never pass.</summary>
    private sealed class ProtocolSafeLogger(ILogger inner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning && inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel < LogLevel.Warning || !inner.IsEnabled(logLevel))
            {
                return;
            }

            var pairs = (state as IEnumerable<KeyValuePair<string, object?>>)?.ToList() ?? [];
            var sanitized = pairs
                .Select(p => new KeyValuePair<string, object?>(
                    p.Key,
                    p.Key == ContentFreeLogging.OriginalFormatKey || ContentFreeLogging.IsContentFree(p.Value) ? p.Value : ContentFreeLogging.Placeholder))
                .ToList();
            var template = pairs.FirstOrDefault(p => p.Key == ContentFreeLogging.OriginalFormatKey).Value as string;
            var message = template is null ? ContentFreeLogging.Placeholder : Render(template, sanitized);
            var typeOnly = exception is null ? null : new ExceptionTypeName(exception);
            inner.Log(logLevel, eventId, new SanitizedState(sanitized, message), typeOnly, static (s, _) => s.ToString());
        }

        private static string Render(string template, List<KeyValuePair<string, object?>> values) =>
            TemplateHole().Replace(template, match =>
            {
                var name = match.Groups["name"].Value.TrimStart('@', '$');
                var value = values.FirstOrDefault(p => p.Key == name).Value ?? ContentFreeLogging.Placeholder;
                return Convert.ToString(value, CultureInfo.InvariantCulture) ?? ContentFreeLogging.Placeholder;
            });
    }

    /// <summary>Stands in for an exception: its message and text are the original's type name, with no stack or inner exception.</summary>
    private sealed class ExceptionTypeName : Exception
    {
        private readonly string _typeName;

        public ExceptionTypeName(Exception original)
            : base(ContentFreeLogging.ExceptionTypeName(original)) => _typeName = ContentFreeLogging.ExceptionTypeName(original);

        public ExceptionTypeName()
            : this(new InvalidOperationException())
        {
        }

        public ExceptionTypeName(string message)
            : this(new InvalidOperationException(message))
        {
        }

        public ExceptionTypeName(string message, Exception innerException)
            : this(innerException)
        {
        }

        public override string? StackTrace => null;

        public override string ToString() => _typeName;
    }

    /// <summary>The sanitized pairs, rendering as the sanitized message.</summary>
    private sealed class SanitizedState(IReadOnlyList<KeyValuePair<string, object?>> pairs, string message)
        : IReadOnlyList<KeyValuePair<string, object?>>
    {
        public int Count => pairs.Count;

        public KeyValuePair<string, object?> this[int index] => pairs[index];

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => pairs.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() => message;
    }

    [GeneratedRegex(@"\{(?<name>[^{}:,]+)(,-?\d+)?(:[^{}]*)?\}", RegexOptions.CultureInvariant)]
    private static partial Regex TemplateHole();
}
