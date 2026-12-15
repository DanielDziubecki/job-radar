using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace JobRadar.Api.Tests.Support;

/// <summary>One finished span and the service.name of the tracer provider that recorded it.</summary>
public sealed record CapturedSpan(string ServiceName, Activity Activity)
{
    public string? Tag(string key) => Activity.GetTagItem(key)?.ToString();
}

/// <summary>
/// Captures every span the host's OpenTelemetry tracer provider finishes, in memory, through the same
/// pipeline the exporters use. Attach with <see cref="AttachTo"/> before the host is built.
/// </summary>
public sealed class InMemorySpans
{
    private readonly ConcurrentQueue<CapturedSpan> _spans = new();

    public IReadOnlyCollection<CapturedSpan> Spans => _spans.ToArray();

    /// <summary>
    /// Waits (up to 10 s) until a captured span matches <paramref name="predicate"/>. A server span ends just
    /// after the response is sent, and a job's span ends after its work, so either can land a moment later.
    /// </summary>
    public async Task WaitForAsync(Func<CapturedSpan, bool> predicate)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!Spans.Any(predicate) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }
    }

    public void AttachTo(IServiceCollection services) =>
        services.ConfigureOpenTelemetryTracerProvider(tracing =>
            tracing.AddProcessor(new SimpleActivityExportProcessor(new Exporter(_spans))));

    private sealed class Exporter(ConcurrentQueue<CapturedSpan> spans) : BaseExporter<Activity>
    {
        public override ExportResult Export(in Batch<Activity> batch)
        {
            var service = ParentProvider?.GetResource().Attributes
                .FirstOrDefault(a => a.Key == "service.name").Value?.ToString() ?? string.Empty;
            foreach (var activity in batch)
            {
                spans.Enqueue(new CapturedSpan(service, activity));
            }

            return ExportResult.Success;
        }
    }
}
