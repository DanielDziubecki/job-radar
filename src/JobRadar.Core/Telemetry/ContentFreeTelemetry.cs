using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace JobRadar.Core.Telemetry;

/// <summary>
/// Runs after the profile redaction and before the log export processor. A record's exception is dropped and its
/// type name kept as the <c>exception.type</c> attribute, so the exporter writes no <c>exception.message</c> or
/// <c>exception.stacktrace</c>. In framework categories every structured value that can carry text is replaced by
/// <see cref="ContentFreeLogging.Placeholder"/>, and so is the formatted message.
/// </summary>
public sealed class ContentFreeLogProcessor : BaseProcessor<LogRecord>
{
    /// <inheritdoc />
    public override void OnEnd(LogRecord data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var category = data.CategoryName;
        var framework = ContentFreeLogging.IsFrameworkCategory(category);
        List<KeyValuePair<string, object?>>? rewritten = null;
        if (framework && data.Attributes is { } attributes)
        {
            rewritten = [.. attributes.Select(a => new KeyValuePair<string, object?>(a.Key, ContentFreeLogging.Sanitize(category, a.Key, a.Value)))];
        }

        if (framework && data.FormattedMessage is not null)
        {
            data.FormattedMessage = ContentFreeLogging.Placeholder;
        }

        if (data.Exception is { } exception)
        {
            rewritten ??= [.. data.Attributes ?? []];
            rewritten.Add(new KeyValuePair<string, object?>(ContentFreeLogging.ExceptionTypeAttribute, ContentFreeLogging.ExceptionTypeName(exception)));
            data.Exception = null;
        }

        if (rewritten is not null)
        {
            data.Attributes = rewritten;
        }
    }
}

/// <summary>
/// Gives every exception recorded on a span (<see cref="Activity.AddException(Exception, in TagList, DateTimeOffset)"/>)
/// only its type: the message and stack tags are set first, to the type name and <see cref="ContentFreeLogging.Placeholder"/>,
/// so the defaults that would carry the exception's text are never added. One listener per host, removed on dispose.
/// </summary>
internal sealed class ContentFreeExceptionEvents : IDisposable
{
    private readonly ActivityListener _listener;

    public ContentFreeExceptionEvents()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = static _ => true,
            ExceptionRecorder = static (Activity _, Exception exception, ref TagList tags) =>
            {
                var type = ContentFreeLogging.ExceptionTypeName(exception);
                tags.Add("exception.type", type);
                tags.Add("exception.message", type);
                tags.Add("exception.stacktrace", ContentFreeLogging.Placeholder);
            },
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public void Dispose() => _listener.Dispose();
}

/// <summary>Registers the content-free sinks.</summary>
internal static class ContentFreeTelemetryRegistration
{
    private const string ConsoleProviderTypeName = "Microsoft.Extensions.Logging.Console.ConsoleLoggerProvider";

    /// <summary>
    /// Wraps the console logger provider registered so far in <see cref="ContentFreeConsoleLoggerProvider"/>, so
    /// stdout gets no exception text and no framework structured values. Other providers are left as they are.
    /// </summary>
    public static void WrapConsoleLogging(IServiceCollection services)
    {
        for (var i = 0; i < services.Count; i++)
        {
            var descriptor = services[i];
            if (descriptor.ServiceType != typeof(ILoggerProvider)
                || descriptor.IsKeyedService
                || descriptor.ImplementationType is not { FullName: ConsoleProviderTypeName } consoleType)
            {
                continue;
            }

            services[i] = ServiceDescriptor.Singleton<ILoggerProvider>(provider =>
                new ContentFreeConsoleLoggerProvider((ILoggerProvider)ActivatorUtilities.CreateInstance(provider, consoleType)));
        }
    }
}
