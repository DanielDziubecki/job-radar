using System.Net;
using System.Net.Sockets;
using JobRadar.Core.Redaction;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
    /// failing the host. Telemetry carries no content: exported logs, span exception events and the console record
    /// an exception's type only, and framework categories' string values are replaced (<see cref="ContentFreeLogging"/>).
    /// Call it after the host's default logging is registered, so the console provider is wrapped.
    /// Returns the builder so a host can add its own instrumentation.
    /// </summary>
    public static IOpenTelemetryBuilder AddJobRadarTelemetry(this IServiceCollection services, string serviceName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);

        // Resolved from the final configuration when the container is built, so settings a host adds
        // after this call (environment, command line, test overrides) still count.
        services.AddSingleton(provider => TelemetryOptions.FromConfiguration(provider.GetRequiredService<IConfiguration>()).Resolve());
        services.AddHostedService<TelemetryStatusLogger>();
        services.TryAddSingleton<TelemetryHostResolver>();
        // The profile is read once, from the optional source; without one, or with blank text, nothing is redacted.
        services.TryAddSingleton(provider => new TelemetryRedaction(
            new ProfileMatcher(provider.GetService<ISensitiveTextSource>()?.GetSensitiveText())));

        // Content-free console: stdout writes exception types only, no framework values and no scopes. Other logger
        // providers are untouched.
        ContentFreeTelemetryRegistration.WrapConsoleLogging(services);

        services.ConfigureOpenTelemetryTracerProvider((provider, tracing) =>
        {
            // First, so its OnEnd rewrites (or withholds) a span before any export processor sees it.
            if (provider.GetRequiredService<TelemetryRedaction>().Matcher is { IsActive: true } matcher)
            {
                tracing.AddProcessor(new ProfileRedactingActivityProcessor(matcher));
            }

            // After the profile redaction, before export: exception events keep only their type.
            tracing.AddProcessor(new ContentFreeActivityProcessor());

            var resolved = provider.GetRequiredService<ResolvedTelemetry>();
            if (resolved.LangfuseTracesEndpoint is { } langfuse)
            {
                var options = HttpProtobuf(langfuse, provider.GetRequiredService<TelemetryHostResolver>());
                options.Headers = $"Authorization={resolved.LangfuseAuthorization}";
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
            // First, so its OnEnd rewrites a log record before the export processor sees it.
            if (provider.GetRequiredService<TelemetryRedaction>().Matcher is { IsActive: true } matcher)
            {
                logging.AddProcessor(new ProfileRedactingLogProcessor(matcher));
            }

            // After the profile redaction, before export: exception type only, no framework values.
            logging.AddProcessor(new ContentFreeLogProcessor());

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
    /// Makes the console logger registered so far content-free (exception types only, no framework values, no scopes),
    /// without adding OpenTelemetry or any exporter: for one-shot worker commands that build a host of their own.
    /// Call it after the host's default logging is registered.
    /// </summary>
    public static IServiceCollection AddJobRadarContentFreeConsole(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        ContentFreeTelemetryRegistration.WrapConsoleLogging(services);
        return services;
    }

    /// <summary>
    /// Exporter options for one signal URL, built here rather than bound from <c>OTEL_EXPORTER_OTLP_*</c>
    /// environment variables, so no header or endpoint from elsewhere reaches an exporter by accident.
    /// Each exporter gets its own HTTP transport that never follows redirects, and a loopback endpoint is
    /// reached directly, never through a proxy: plain HTTP is only allowed on loopback, so a proxy (from
    /// <c>HTTP_PROXY</c> or <see cref="HttpClient.DefaultProxy"/>) would carry the request, Authorization
    /// header included, off the machine in cleartext.
    /// </summary>
    private static OtlpExporterOptions HttpProtobuf(Uri signalEndpoint, TelemetryHostResolver? loopbackOnlyResolver = null)
    {
        var options = new OtlpExporterOptions
        {
            Protocol = OtlpExportProtocol.HttpProtobuf,
            Endpoint = signalEndpoint,
            Headers = null,
        };
        var timeout = TimeSpan.FromMilliseconds(options.TimeoutMilliseconds);
        options.HttpClientFactory = () => new HttpClient(DirectTransport(signalEndpoint, loopbackOnlyResolver), disposeHandler: true) { Timeout = timeout };
        return options;
    }

    /// <summary>
    /// No redirects; no proxy for a loopback endpoint (HTTPS endpoints elsewhere may use one, TLS protects them).
    /// With <paramref name="loopbackOnlyResolver"/> and a plain HTTP endpoint (Langfuse, which sends its Basic
    /// header), the connection goes only to loopback addresses: <see cref="Uri.IsLoopback"/> trusts the name
    /// "localhost", but the resolver decides where it really points, so every address it returns is checked.
    /// </summary>
    private static SocketsHttpHandler DirectTransport(Uri endpoint, TelemetryHostResolver? loopbackOnlyResolver)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = !endpoint.IsLoopback,
        };
        if (loopbackOnlyResolver is not null && endpoint.Scheme == Uri.UriSchemeHttp)
        {
            handler.UseProxy = false;
            handler.ConnectCallback = (context, cancellationToken) =>
                ConnectToLoopbackOnlyAsync(loopbackOnlyResolver, context.DnsEndPoint, cancellationToken);
        }

        return handler;
    }

    /// <summary>Connects to the first reachable loopback address of the endpoint's host; refuses when it has none.</summary>
    private static async ValueTask<Stream> ConnectToLoopbackOnlyAsync(
        TelemetryHostResolver resolver, DnsEndPoint target, CancellationToken cancellationToken)
    {
        var addresses = IPAddress.TryParse(target.Host, out var literal)
            ? [literal]
            : await resolver.ResolveAsync(target.Host, cancellationToken).ConfigureAwait(false);
        var loopback = addresses.Where(IPAddress.IsLoopback).ToList();
        if (loopback.Count == 0)
        {
            throw new HttpRequestException("Plain HTTP export is only allowed to a loopback address; the endpoint host does not resolve to one.");
        }

        SocketException? last = null;
        foreach (var address in loopback)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, target.Port), cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException exception)
            {
                socket.Dispose();
                last = exception;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException("No loopback address of the endpoint host accepted the connection.", last);
    }

    /// <summary>The one matcher both providers share, built from the optional <see cref="ISensitiveTextSource"/>.</summary>
    private sealed record TelemetryRedaction(ProfileMatcher Matcher);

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
