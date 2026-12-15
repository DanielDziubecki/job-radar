using System.Collections.Concurrent;
using System.Diagnostics.Tracing;

namespace JobRadar.Api.Tests.Support;

/// <summary>One event the OTLP exporter reported about itself: its name and payload rendered as text.</summary>
public sealed record ExporterEvent(string Name, string Text);

/// <summary>
/// Listens to the OTLP exporter's own diagnostics (its EventSource), so a test can see that an export was
/// attempted and failed (e.g. the collector could not be reached). Event sources are process-wide: use it only
/// in the non-parallel host collection, and dispose it at the end of the test.
/// </summary>
public sealed class OtlpExporterDiagnostics : EventListener
{
    private const string SourceName = "OpenTelemetry-Exporter-OpenTelemetryProtocol";
    private readonly ConcurrentQueue<ExporterEvent> _events = new();

    public IReadOnlyCollection<ExporterEvent> Events => _events.ToArray();

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name == SourceName)
        {
            EnableEvents(eventSource, EventLevel.Verbose);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        var payload = eventData.Payload is null
            ? string.Empty
            : string.Join(" | ", eventData.Payload.Select(p => Convert.ToString(p, System.Globalization.CultureInfo.InvariantCulture)));
        _events.Enqueue(new ExporterEvent(eventData.EventName ?? string.Empty, payload));
    }
}
