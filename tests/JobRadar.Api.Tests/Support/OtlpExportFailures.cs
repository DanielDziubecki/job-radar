using System.Collections.Concurrent;
using System.Diagnostics.Tracing;

namespace JobRadar.Api.Tests.Support;

/// <summary>
/// Records the OTLP exporter's "failed to reach collector" diagnostics (its EventSource), so a test can
/// prove an export to an unreachable endpoint was attempted and failed. Only collector URIs are kept.
/// </summary>
public sealed class OtlpExportFailures : EventListener
{
    private const string ExporterEventSource = "OpenTelemetry-Exporter-OpenTelemetryProtocol";
    private const string FailedToReachCollector = "FailedToReachCollector";
    private readonly ConcurrentQueue<string> _unreachedCollectors = new();

    /// <summary>The collector URIs an export failed to reach, e.g. http://127.0.0.1:1234/v1/traces.</summary>
    public IReadOnlyCollection<string> UnreachedCollectors => _unreachedCollectors.ToArray();

    /// <summary>Waits (up to 15 s) until an export to <paramref name="collectorUri"/> failed. Returns false on timeout.</summary>
    public async Task<bool> WaitForFailureAsync(string collectorUri, Action? beforeEachCheck = null)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            beforeEachCheck?.Invoke();
            if (UnreachedCollectors.Contains(collectorUri, StringComparer.Ordinal))
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20));
        }

        return false;
    }

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name == ExporterEventSource)
        {
            EnableEvents(eventSource, EventLevel.Error);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (eventData.EventName == FailedToReachCollector && eventData.Payload is [{ } uri, ..])
        {
            _unreachedCollectors.Enqueue(Convert.ToString(uri, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);
        }
    }
}
