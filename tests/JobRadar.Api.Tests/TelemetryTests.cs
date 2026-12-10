using System.Diagnostics;
using System.Net;
using System.Text;
using JobRadar.Api.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace JobRadar.Api.Tests;

/// <summary>OpenTelemetry in the API host: startup logs, in-memory spans and OTLP export to loopback receivers.</summary>
[Collection(ApiHosts.Name)]
public sealed partial class TelemetryTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string PublicKey = "pk-lf-synthetic-api-public-51b0";
    private const string SecretKey = "sk-lf-synthetic-api-secret-c4e2";
    private static readonly Uri HealthUri = new("/health", UriKind.Relative);
    private static readonly string Authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{PublicKey}:{SecretKey}"));
    private static readonly string EncodedCredentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{PublicKey}:{SecretKey}"));

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithoutTelemetrySettingsTheApiStartsServesHealthAndLogsBothExportsDisabled()
    {
        var logs = new CollectingLoggerProvider();
        await using var factory = CreateFactory(await postgres.GetConnectionStringAsync(), logs, new Dictionary<string, string?>());
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(HealthUri);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        HealthAssertions.AssertExactBody(await response.Content.ReadAsStringAsync(), "Healthy");
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Information && e.Message.StartsWith("Langfuse export is disabled", StringComparison.Ordinal));
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Information && e.Message.StartsWith("OTLP export is disabled", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InMemorySpansCaptureExactlyOneServerSpanForAHealthRequest()
    {
        var spans = new InMemorySpans();
        await using var factory = CreateFactory(await postgres.GetConnectionStringAsync(), new CollectingLoggerProvider(), [], spans);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(HealthUri);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await spans.WaitForAsync(s => s.Activity.Kind == ActivityKind.Server);

        var server = Assert.Single(spans.Spans, s => s.Activity.Kind == ActivityKind.Server);
        Assert.Equal("/health", server.Tag("http.route"));
        Assert.Equal("GET", server.Tag("http.request.method"));
        Assert.Equal("job-radar-api", server.ServiceName);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LangfuseExportsTheHealthSpanWithBasicAuthAndNoSecretInLogs()
    {
        await using var receiver = new OtlpTestReceiver();
        var logs = new CollectingLoggerProvider();
        var factory = CreateFactory(await postgres.GetConnectionStringAsync(), logs, LangfuseSettings($"{receiver.BaseUrl}/api/public/otel"));
        await using (factory)
        {
            using var client = factory.CreateClient();
            using var response = await client.GetAsync(HealthUri);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            FlushTelemetry(factory.Services);
        }

        await receiver.WaitUntilAsync(r => Otlp.Spans(r.Where(x => x.Path == "/api/public/otel/v1/traces")).Any(IsHealthServerSpan));
        var traces = receiver.On("/api/public/otel/v1/traces");
        Assert.NotEmpty(traces);
        Assert.All(traces, r => Assert.Equal("POST", r.Method));
        Assert.All(traces, r => Assert.Equal(Authorization, r.Headers["Authorization"]));
        var span = Assert.Single(Otlp.Spans(traces), IsHealthServerSpan);
        Assert.Equal("job-radar-api", span.ServiceName);
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Information
            && e.Message == $"Langfuse export is enabled: http://127.0.0.1:{receiver.Port}/api/public/otel");
        AssertNoLogContains(logs, SecretKey, EncodedCredentials);
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(null)]
    public async Task FailingLangfuseExportNeverBreaksRequestsOrShutdownAndLeaksNoSecret(HttpStatusCode? receiverStatus)
    {
        await using var receiver = new OtlpTestReceiver(receiverStatus ?? HttpStatusCode.OK);
        using var exportFailures = new OtlpExportFailures();
        var endpoint = receiverStatus is null
            ? $"http://127.0.0.1:{OtlpTestReceiver.FreeLoopbackPort()}"
            : receiver.BaseUrl;
        var spans = new InMemorySpans();
        var logs = new CollectingLoggerProvider();
        var factory = CreateFactory(await postgres.GetConnectionStringAsync(), logs, LangfuseSettings(endpoint), spans);
        await using (factory)
        {
            using var client = factory.CreateClient();
            var tracing = factory.Services.GetRequiredService<TracerProvider>();

            using var first = await client.GetAsync(HealthUri);
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            // The server span ends just after the response; only once it has ended is it queued for export.
            await spans.WaitForAsync(s => s.Activity.Kind == ActivityKind.Server);
            Assert.Contains(spans.Spans, s => s.Activity.Kind == ActivityKind.Server);
            if (receiverStatus is { } status)
            {
                // Flush until the first request's span was exported and answered with 503.
                var failedExport = await receiver.WaitUntilAsync(r =>
                {
                    tracing.ForceFlush();
                    return r.Any(x => x.Path == "/v1/traces" && x.Answered == status && Otlp.Spans([x]).Any(IsHealthServerSpan));
                });
                Assert.True(failedExport, "the first health span was never exported to the failing receiver");
            }
            else
            {
                // Flush until the exporter reports that the closed port could not be reached.
                var failedExport = await exportFailures.WaitForFailureAsync($"{endpoint}/v1/traces", () => tracing.ForceFlush());
                Assert.True(failedExport, "no export to the closed port was attempted before the second request");
            }

            using var second = await client.GetAsync(HealthUri);
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        }

        AssertNoLogContains(logs, SecretKey, EncodedCredentials, Authorization);
    }

    public static TheoryData<string, string> RejectedEndpointForms => new()
    {
        { "userinfo", "Telemetry:Langfuse:Endpoint" },
        { "query", "Telemetry:Langfuse:Endpoint" },
        { "fragment", "Telemetry:Langfuse:Endpoint" },
        { "userinfo", "Telemetry:Otlp:Endpoint" },
        { "query", "Telemetry:Otlp:Endpoint" },
        { "fragment", "Telemetry:Otlp:Endpoint" },
    };

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(RejectedEndpointForms))]
    public async Task RejectedEndpointNeverReceivesARequestAndItsMarkersNeverReachLogs(string form, string setting)
    {
        await using var receiver = new OtlpTestReceiver();
        var userMarker = $"user-{Guid.NewGuid():N}";
        var passwordMarker = $"pw-{Guid.NewGuid():N}";
        var queryMarker = $"query-{Guid.NewGuid():N}";
        var fragmentMarker = $"fragment-{Guid.NewGuid():N}";
        var endpoint = form switch
        {
            "userinfo" => $"http://{userMarker}:{passwordMarker}@127.0.0.1:{receiver.Port}",
            "query" => $"{receiver.BaseUrl}?{queryMarker}",
            _ => $"{receiver.BaseUrl}#{fragmentMarker}",
        };
        var settings = setting == "Telemetry:Langfuse:Endpoint"
            ? LangfuseSettings(endpoint)
            : new Dictionary<string, string?> { [setting] = endpoint };
        var logs = new CollectingLoggerProvider();
        var factory = CreateFactory(await postgres.GetConnectionStringAsync(), logs, settings);
        await using (factory)
        {
            using var client = factory.CreateClient();
            using var response = await client.GetAsync(HealthUri);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            FlushTelemetry(factory.Services);
        }

        await Task.Delay(TimeSpan.FromSeconds(1)); // room for any late background export to show up
        Assert.Empty(receiver.Requests);
        AssertNoLogContains(logs, userMarker, passwordMarker, queryMarker, fragmentMarker);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GenericOtlpExportsApiTracesMetricsAndLogs()
    {
        await using var receiver = new OtlpTestReceiver();
        var message = $"telemetry test message {Guid.NewGuid():N}";
        var factory = CreateFactory(
            await postgres.GetConnectionStringAsync(),
            new CollectingLoggerProvider(),
            new Dictionary<string, string?> { ["Telemetry:Otlp:Endpoint"] = receiver.BaseUrl });
        await using (factory)
        {
            using var client = factory.CreateClient();
            using var response = await client.GetAsync(HealthUri);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("JobRadar.Api.Tests");
            LogTestMessage(logger, message);
            FlushTelemetry(factory.Services);
        }

        await receiver.WaitUntilAsync(r =>
            Otlp.Spans(r.Where(x => x.Path == "/v1/traces")).Any(IsHealthServerSpan)
            && Otlp.Metrics(r.Where(x => x.Path == "/v1/metrics")).Any(m => m.Name == "http.server.request.duration")
            && Otlp.Logs(r.Where(x => x.Path == "/v1/logs")).Any(l => l.Attributes.Values.Contains(message)));
        var traces = receiver.On("/v1/traces");
        var metrics = receiver.On("/v1/metrics");
        var logRecords = receiver.On("/v1/logs");
        Assert.Contains(Otlp.Spans(traces), s => s.ServiceName == "job-radar-api" && IsHealthServerSpan(s));
        Assert.Contains(Otlp.Metrics(metrics), m => m.ServiceName == "job-radar-api" && m.Name == "http.server.request.duration");
        Assert.Contains(Otlp.Logs(logRecords), l => l.ServiceName == "job-radar-api" && l.Attributes.Values.Contains(message));
        Assert.All(receiver.Requests, r => Assert.Equal("POST", r.Method));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LangfuseGetsOnlyAuthenticatedTracesWhileTheGenericReceiverGetsEverySignalWithoutCredentials()
    {
        await using var langfuse = new OtlpTestReceiver();
        await using var generic = new OtlpTestReceiver();
        var settings = LangfuseSettings(langfuse.BaseUrl);
        settings["Telemetry:Otlp:Endpoint"] = generic.BaseUrl;
        var factory = CreateFactory(await postgres.GetConnectionStringAsync(), new CollectingLoggerProvider(), settings);
        await using (factory)
        {
            using var client = factory.CreateClient();
            using var response = await client.GetAsync(HealthUri);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            FlushTelemetry(factory.Services);
        }

        await langfuse.WaitUntilAsync(r => Otlp.Spans(r).Any(IsHealthServerSpan));
        await generic.WaitUntilAsync(r =>
            Otlp.Spans(r.Where(x => x.Path == "/v1/traces")).Any(IsHealthServerSpan)
            && r.Any(x => x.Path == "/v1/metrics") && r.Any(x => x.Path == "/v1/logs"));
        Assert.Contains(Otlp.Spans(langfuse.Requests), IsHealthServerSpan);
        Assert.All(langfuse.Requests, r => Assert.Equal("/v1/traces", r.Path));
        Assert.All(langfuse.Requests, r => Assert.Equal(Authorization, r.Headers["Authorization"]));
        Assert.NotEmpty(generic.On("/v1/traces"));
        Assert.NotEmpty(generic.On("/v1/metrics"));
        Assert.NotEmpty(generic.On("/v1/logs"));
        Assert.All(generic.Requests, r => Assert.False(r.Headers.ContainsKey("Authorization")));
        Assert.All(generic.Requests, r =>
        {
            var everything = string.Join("\n", r.Headers.Select(h => $"{h.Key}: {h.Value}")) + Encoding.UTF8.GetString(r.Body);
            Assert.DoesNotContain(PublicKey, everything, StringComparison.Ordinal);
            Assert.DoesNotContain(SecretKey, everything, StringComparison.Ordinal);
            Assert.DoesNotContain(EncodedCredentials, everything, StringComparison.Ordinal);
        });
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LowerPriorityTelemetrySettingsNeverEnableAnExporterInATestHost()
    {
        await using var ambient = new OtlpTestReceiver();
        var logs = new CollectingLoggerProvider();
        var live = new Dictionary<string, string?>
        {
            ["Telemetry:Langfuse:PublicKey"] = PublicKey,
            ["Telemetry:Langfuse:SecretKey"] = SecretKey,
            ["Telemetry:Langfuse:Endpoint"] = ambient.BaseUrl,
            ["Telemetry:Otlp:Endpoint"] = ambient.BaseUrl,
        };
        var factory = CreateFactory(await postgres.GetConnectionStringAsync(), logs, [], ambientSettings: live);
        await using (factory)
        {
            using var client = factory.CreateClient();
            using var response = await client.GetAsync(HealthUri);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            FlushTelemetry(factory.Services);
        }

        Assert.Contains(logs.Entries, e => e.Message == "Langfuse export is disabled (not configured)");
        Assert.Contains(logs.Entries, e => e.Message == "OTLP export is disabled (not configured)");
        Assert.Empty(ambient.Requests);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AHalfConfiguredTestHostNeverPicksUpTheMissingLangfuseKeyFromLowerPrioritySettings()
    {
        await using var ambient = new OtlpTestReceiver();
        var logs = new CollectingLoggerProvider();
        var live = new Dictionary<string, string?>
        {
            ["Telemetry:Langfuse:SecretKey"] = SecretKey,
            ["Telemetry:Langfuse:Endpoint"] = ambient.BaseUrl,
        };
        var settings = new Dictionary<string, string?> { ["Telemetry:Langfuse:PublicKey"] = PublicKey };
        var factory = CreateFactory(await postgres.GetConnectionStringAsync(), logs, settings, ambientSettings: live);
        await using (factory)
        {
            using var client = factory.CreateClient();
            using var response = await client.GetAsync(HealthUri);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            FlushTelemetry(factory.Services);
        }

        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Langfuse configuration is incomplete", StringComparison.Ordinal));
        Assert.Empty(ambient.Requests);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AGenericOnlyTestHostNeverExportsToALangfuseEndpointFromLowerPrioritySettings()
    {
        await using var ambientLangfuse = new OtlpTestReceiver();
        await using var generic = new OtlpTestReceiver();
        var live = new Dictionary<string, string?>
        {
            ["Telemetry:Langfuse:PublicKey"] = PublicKey,
            ["Telemetry:Langfuse:SecretKey"] = SecretKey,
            ["Telemetry:Langfuse:Endpoint"] = ambientLangfuse.BaseUrl,
        };
        var settings = new Dictionary<string, string?> { ["Telemetry:Otlp:Endpoint"] = generic.BaseUrl };
        var factory = CreateFactory(await postgres.GetConnectionStringAsync(), new CollectingLoggerProvider(), settings, ambientSettings: live);
        await using (factory)
        {
            using var client = factory.CreateClient();
            using var response = await client.GetAsync(HealthUri);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            FlushTelemetry(factory.Services);
        }

        Assert.True(await generic.WaitUntilAsync(r => Otlp.Spans(r).Any(IsHealthServerSpan)), "the generic receiver never got the health span");
        Assert.Empty(ambientLangfuse.Requests);
    }

    private static bool IsHealthServerSpan(Otlp.Span span) =>
        span.Kind == Otlp.SpanKindServer && span.Attributes.GetValueOrDefault("http.route") == "/health";

    private static Dictionary<string, string?> LangfuseSettings(string endpoint) => new()
    {
        ["Telemetry:Langfuse:PublicKey"] = PublicKey,
        ["Telemetry:Langfuse:SecretKey"] = SecretKey,
        ["Telemetry:Langfuse:Endpoint"] = endpoint,
    };

    private static WebApplicationFactory<Program> CreateFactory(
        string connectionString,
        CollectingLoggerProvider logs,
        Dictionary<string, string?> settings,
        InMemorySpans? spans = null,
        Dictionary<string, string?>? ambientSettings = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:JobRadar", connectionString);
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                // Stands in for live settings from the environment or user secrets, below the test's own layer.
                if (ambientSettings is not null)
                {
                    configuration.AddInMemoryCollection(ambientSettings);
                }

                // Last layer: every telemetry setting cleared, then only this test's values.
                configuration.AddInMemoryCollection(TelemetryIsolation.Settings(settings));
            });

            builder.ConfigureLogging(logging => logging.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
            if (spans is not null)
            {
                builder.ConfigureTestServices(spans.AttachTo);
            }
        });

    /// <summary>Exports everything recorded so far, synchronously, before the host is stopped.</summary>
    private static void FlushTelemetry(IServiceProvider services)
    {
        services.GetRequiredService<TracerProvider>().ForceFlush();
        services.GetRequiredService<MeterProvider>().ForceFlush();
        services.GetRequiredService<LoggerProvider>().ForceFlush();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Message}")]
    private static partial void LogTestMessage(ILogger logger, string message);

    private static void AssertNoLogContains(CollectingLoggerProvider logs, params string[] forbidden) =>
        Assert.All(logs.Entries, entry => Assert.All(entry.AllText(), text =>
            Assert.All(forbidden, value => Assert.DoesNotContain(value, text, StringComparison.Ordinal))));
}
