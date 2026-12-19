using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace JobRadar.Core.Telemetry;

/// <summary>
/// Runs after the profile redaction and before the log export processor. A record's exception is dropped and its
/// type name kept as the <c>exception.type</c> attribute, so the exporter writes no <c>exception.message</c> or
/// <c>exception.stacktrace</c>. In framework categories every structured value that can carry text is replaced by
/// <see cref="ContentFreeLogging.Placeholder"/>, and so is the formatted message; the body is the template, or the
/// placeholder when the record has none.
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

        if (framework)
        {
            // The body is the template when there is one; without one, OpenTelemetry would use the rendered text,
            // which can hold the values and the exception, so a fixed placeholder takes its place.
            var template = data.Attributes?.FirstOrDefault(a => a.Key == ContentFreeLogging.OriginalFormatKey).Value as string;
            data.Body = template ?? ContentFreeLogging.Placeholder;
            if (data.FormattedMessage is not null)
            {
                data.FormattedMessage = ContentFreeLogging.Placeholder;
            }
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
/// Runs after the profile redaction and before the trace export processors. Every exception event on a span keeps
/// only its <c>exception.type</c>: whether it came from <see cref="Activity.AddException(Exception, in TagList, DateTimeOffset)"/>
/// (with or without caller tags) or was built beforehand and added with <see cref="Activity.AddEvent(ActivityEvent)"/>
/// (as OpenTelemetry's <c>RecordException</c> does). An event is an exception event when it is named <c>exception</c>
/// or carries any <c>exception.*</c> attribute. Other events are kept as they are, in order and with their timestamps.
/// Activity has no public way to remove an event, so the events are cleared through its private list and added back;
/// if that list can't be reached (a runtime change), the span is withheld from export instead, as the profile
/// redaction does, so no exception text is ever exported.
/// </summary>
public sealed class ContentFreeActivityProcessor : BaseProcessor<Activity>
{
    private const string ExceptionEventName = "exception";
    private const string ExceptionAttributePrefix = "exception.";

    private static readonly FieldInfo? EventsField =
        typeof(Activity).GetField("_events", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <inheritdoc />
    public override void OnEnd(Activity data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var events = data.Events.ToList();
        if (!events.Any(NeedsRewrite))
        {
            return;
        }

        if (EventsField is null)
        {
            data.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
            return;
        }

        try
        {
            EventsField.SetValue(data, null);
        }
        catch (Exception exception) when (exception is ArgumentException or FieldAccessException or TargetException)
        {
            data.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
            return;
        }

        if (data.Events.Any())
        {
            data.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
            return;
        }

        foreach (var activityEvent in events)
        {
            data.AddEvent(IsExceptionEvent(activityEvent) ? TypeOnly(activityEvent) : activityEvent);
        }
    }

    private static bool IsExceptionEvent(ActivityEvent activityEvent) =>
        string.Equals(activityEvent.Name, ExceptionEventName, StringComparison.Ordinal)
        || activityEvent.Tags.Any(tag => tag.Key.StartsWith(ExceptionAttributePrefix, StringComparison.Ordinal));

    private static bool NeedsRewrite(ActivityEvent activityEvent) =>
        IsExceptionEvent(activityEvent)
        && activityEvent.Tags.Any(tag => !string.Equals(tag.Key, ContentFreeLogging.ExceptionTypeAttribute, StringComparison.Ordinal));

    private static ActivityEvent TypeOnly(ActivityEvent activityEvent)
    {
        var tags = new ActivityTagsCollection();
        foreach (var tag in activityEvent.Tags)
        {
            if (string.Equals(tag.Key, ContentFreeLogging.ExceptionTypeAttribute, StringComparison.Ordinal))
            {
                tags[tag.Key] = tag.Value;
            }
        }

        return new ActivityEvent(activityEvent.Name, activityEvent.Timestamp, tags);
    }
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
