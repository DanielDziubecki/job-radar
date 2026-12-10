using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace JobRadar.Core.Telemetry;

/// <summary>The one OpenTelemetry registration both hosts share.</summary>
public static class TelemetryServiceCollectionExtensions
{
    /// <summary>The API's <c>service.name</c>.</summary>
    public const string ApiServiceName = "job-radar-api";

    /// <summary>The worker's <c>service.name</c>.</summary>
    public const string WorkerServiceName = "job-radar-worker";

    /// <summary>
    /// Adds tracing, metrics and logs for <paramref name="serviceName"/> with the JobRadar source and meter
    /// and outgoing HTTP instrumentation. Exporters come from <c>Telemetry</c> settings: Langfuse gets traces
    /// only (OTLP/HTTP protobuf, Basic auth), the generic OTLP endpoint gets traces, metrics and logs. Both are
    /// optional; an incomplete or invalid setting disables its exporter with a Warning at startup instead of
    /// failing the host. Returns the builder so a host can add its own instrumentation.
    /// </summary>
    public static IOpenTelemetryBuilder AddJobRadarTelemetry(this IServiceCollection services, string serviceName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);

        // Resolved from the final configuration when the container is built, so settings a host adds
        // after this call (environment, command line, test overrides) still count.
        services.AddSingleton(provider => TelemetryOptions.FromConfiguration(provider.GetRequiredService<IConfiguration>()).Resolve());
        services.AddHostedService<TelemetryStatusLogger>();

        services.ConfigureOpenTelemetryTracerProvider((provider, tracing) =>
        {
            var resolved = provider.GetRequiredService<ResolvedTelemetry>();
            if (resolved.LangfuseTracesEndpoint is { } langfuse)
            {
                var options = HttpProtobuf(langfuse);
                options.Headers = $"Authorization={resolved.LangfuseAuthorization}";
                var timeout = TimeSpan.FromMilliseconds(options.TimeoutMilliseconds);
                options.HttpClientFactory = () => LangfuseHttpClient(langfuse, timeout);
                tracing.AddProcessor(new BatchActivityExportProcessor(new OtlpTraceExporter(options)));
            }

            if (resolved.OtlpTracesEndpoint is { } otlp)
            {
                tracing.AddProcessor(new BatchActivityExportProcessor(new OtlpTraceExporter(HttpProtobuf(otlp))));
            }
        });
        services.ConfigureOpenTelemetryMeterProvider((provider, metrics) =>
        {
            if (provider.GetRequiredService<ResolvedTelemetry>().OtlpMetricsEndpoint is { } otlp)
            {
                metrics.AddReader(new PeriodicExportingMetricReader(new OtlpMetricExporter(HttpProtobuf(otlp))));
            }
        });
        services.ConfigureOpenTelemetryLoggerProvider((provider, logging) =>
        {
            if (provider.GetRequiredService<ResolvedTelemetry>().OtlpLogsEndpoint is { } otlp)
            {
                logging.AddProcessor(new BatchLogRecordExportProcessor(new OtlpLogExporter(HttpProtobuf(otlp))));
            }
        });

        return services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName))
            .WithTracing(tracing => tracing.AddSource(JobRadarActivitySources.Name).AddHttpClientInstrumentation())
            .WithMetrics(metrics => metrics.AddMeter(JobRadarActivitySources.Name).AddHttpClientInstrumentation())
            .WithLogging();
    }

    /// <summary>
    /// Exporter options for one signal URL, built here rather than bound from <c>OTEL_EXPORTER_OTLP_*</c>
    /// environment variables, so no header or endpoint from elsewhere reaches an exporter by accident.
    /// </summary>
    private static OtlpExporterOptions HttpProtobuf(Uri signalEndpoint) => new()
    {
        Protocol = OtlpExportProtocol.HttpProtobuf,
        Endpoint = signalEndpoint,
        Headers = null,
    };

    /// <summary>
    /// The Langfuse transport. Redirects are never followed, so the Authorization header goes only to the
    /// configured endpoint. A loopback endpoint (allowed over plain HTTP) is always reached directly, never
    /// through a proxy, so the credentials never leave the machine in cleartext.
    /// </summary>
    private static HttpClient LangfuseHttpClient(Uri endpoint, TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false };
        if (endpoint.IsLoopback)
        {
            handler.UseProxy = false;
            handler.Proxy = null;
        }

        return new HttpClient(handler, disposeHandler: true) { Timeout = timeout };
    }

    /// <summary>Logs at startup which exporters are on, through <see cref="ResolvedTelemetry.LogStatus"/>.</summary>
    private sealed class TelemetryStatusLogger(ResolvedTelemetry resolved, ILogger<ResolvedTelemetry> logger) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            resolved.LogStatus(logger);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
