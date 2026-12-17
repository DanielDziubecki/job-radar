using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JobRadar.Api.Logging;

/// <summary>
/// Keeps request URLs, which carry feedback tokens in their query, out of every log provider. ASP.NET Core's hosting
/// diagnostics log each request's full URL at Information/Debug ("Request starting …?token=…"). A filter rule can
/// be outranked by a provider-specific rule in configuration, so the cap sits in the logger factory itself: loggers
/// of that category pass on only warnings and above, whatever the filter rules say.
/// </summary>
internal static class RequestUrlSafeLogging
{
    /// <summary>The ASP.NET Core category that logs request URLs.</summary>
    public const string HostingDiagnosticsCategory = "Microsoft.AspNetCore.Hosting.Diagnostics";

    /// <summary>Replaces the <see cref="ILoggerFactory"/> with one that caps <see cref="HostingDiagnosticsCategory"/> at warnings.</summary>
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
            return categoryName.StartsWith(HostingDiagnosticsCategory, StringComparison.Ordinal)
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
}
