using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Reasons = JobRadar.Core.Ingestion.SourceFetchFailedException.Reasons;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>
/// A source fetch's hostname, path and query never reach exported traces, metrics or logs, nor the console, while the
/// fetcher's own span and log still show the source and the outcome.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed class FetchTelemetryCanaryTests
{
    private const string SourceName = "canary-feed-source";
    private const string PublicAddressText = "93.184.216.34";

    /// <summary>The success answers 203, so its http.client.request.duration point is told apart from other GETs.</summary>
    private const int SuccessStatus = 203;

    [Fact]
    public async Task FeedHostPathAndQueryNeverReachTelemetryWhileTheFetchersOwnSpanAndLogShowTheOutcome()
    {
        var hostCanary = TelemetryCanary.Create();
        var pathCanary = TelemetryCanary.Create();
        var queryCanary = TelemetryCanary.Create();
        var bodyCanary = TelemetryCanary.Create();
        var publicHost = $"{hostCanary.Value}.jobs.test";
        var privateHost = $"{hostCanary.Value}.private.jobs.test";
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        await using var server = new LoopbackHttpServer(r => r.Path.EndsWith("/slow", StringComparison.Ordinal)
            ? new ServedResponse(200, string.Empty, Mode: ServeMode.NeverAnswer)
            : r.Path.EndsWith("/big", StringComparison.Ordinal)
                ? new ServedResponse(200, $"{bodyCanary.Value} {new string('x', 512)}", Mode: ServeMode.ChunkedThenStall)
                : new ServedResponse(SuccessStatus, "synthetic feed"));
        var resolver = new StrictHostResolver().Map(publicHost, PublicAddressText).Map(privateHost, "10.20.30.40");
        using var output = new CapturedConsole();
        using (var host = BuildHost(langfuse, otlp))
        {
            await host.StartAsync();
            using var fetcher = new PublicSourceFetcher(
                new OfferSourceSettings(SourceName, "Feed", "JobRadarTest/1.0 (+https://example.test/bot)", 60_000, TimeSpan.FromDays(1), null),
                resolver,
                TimeProvider.System,
                host.Services.GetRequiredService<ILoggerFactory>().CreateLogger<PublicSourceFetcher>(),
                new RecordingConnector(),
                new SourceFetchLimits(TimeSpan.FromMilliseconds(500), 5, 256));

            var body = await fetcher.FetchAsync(Url(publicHost, server.Port, pathCanary, queryCanary, "feed"), CancellationToken.None);
            Assert.Equal("synthetic feed", body);
            var refused = await Assert.ThrowsAsync<SourceFetchFailedException>(
                () => fetcher.FetchAsync(Url(privateHost, server.Port, pathCanary, queryCanary, "feed"), CancellationToken.None));
            Assert.Equal(Reasons.NonPublic, refused.Reason);
            var timedOut = await Assert.ThrowsAsync<SourceFetchFailedException>(
                () => fetcher.FetchAsync(Url(publicHost, server.Port, pathCanary, queryCanary, "slow"), CancellationToken.None));
            Assert.Equal(Reasons.Timeout, timedOut.Reason);
            var tooLarge = await Assert.ThrowsAsync<SourceFetchFailedException>(
                () => fetcher.FetchAsync(Url(publicHost, server.Port, pathCanary, queryCanary, "big"), CancellationToken.None));
            Assert.Equal(Reasons.ResponseTooLarge, tooLarge.Reason);

            // The canaries really were sent: the server got them in the request target.
            Assert.Contains(server.Requests, r => r.Target.Contains(pathCanary.Value, StringComparison.Ordinal) && r.Target.Contains(queryCanary.Value, StringComparison.Ordinal));

            host.Services.GetRequiredService<TracerProvider>().ForceFlush();
            host.Services.GetRequiredService<MeterProvider>().ForceFlush();
            host.Services.GetRequiredService<LoggerProvider>().ForceFlush();
            Assert.True(
                await otlp.WaitUntilAsync(r => FetchDurationPoints(r).Any()),
                "no http.client.request.duration point for the synthetic GET fetch was exported");
            Assert.True(
                await otlp.WaitUntilAsync(r => FetchSpans(r).Count() >= 4 && FetchLogs(r).Count() >= 4),
                "the fetcher's own spans and logs were not exported");
            await host.StopAsync();
        }

        foreach (var canary in new[] { hostCanary, pathCanary, queryCanary, bodyCanary })
        {
            canary.AssertAbsentFrom(langfuse, otlp);
            canary.AssertAbsentFrom(output);
        }

        var outcomes = FetchSpans(otlp.Requests).ToList();
        Assert.All(outcomes, s => Assert.Equal(SourceName, s.Attributes["jobradar.source"].Text));
        Assert.Contains(outcomes, s => s.Attributes["jobradar.fetch.outcome"].Text == "success"
            && s.Attributes["http.response.status_code"].Text == SuccessStatus.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Contains(outcomes, s => s.Attributes["jobradar.fetch.outcome"].Text == Reasons.NonPublic);
        Assert.Contains(outcomes, s => s.Attributes["jobradar.fetch.outcome"].Text == Reasons.Timeout);
        Assert.Contains(outcomes, s => s.Attributes["jobradar.fetch.outcome"].Text == Reasons.ResponseTooLarge && s.StatusCode == 2);

        var logs = FetchLogs(otlp.Requests).ToList();
        Assert.All(logs, l => Assert.Equal(SourceName, l.Attributes["Source"].Text));
        Assert.Contains(logs, l => l.Attributes.TryGetValue("Status", out var status) && status.Text == SuccessStatus.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Contains(logs, l => l.Attributes.TryGetValue("Reason", out var reason) && reason.Text == Reasons.NonPublic);
        Assert.Contains(logs, l => l.Attributes.TryGetValue("Reason", out var reason) && reason.Text == Reasons.Timeout);
        Assert.Contains(logs, l => l.Attributes.TryGetValue("Reason", out var reason) && reason.Text == Reasons.ResponseTooLarge);
    }

    private static Uri Url(string host, int port, TelemetryCanary path, TelemetryCanary query, string leaf) =>
        new($"http://{host}:{port}/{path.Value}/{leaf}?q={query.Value}");

    private static IEnumerable<Otlp.DetailedSpan> FetchSpans(IEnumerable<OtlpRequest> requests) =>
        Otlp.DetailedSpans(requests.Where(r => r.Path == "/v1/traces")).Where(s => s.Name == PublicSourceFetcher.ActivityName);

    private static IEnumerable<Otlp.DetailedLog> FetchLogs(IEnumerable<OtlpRequest> requests) =>
        Otlp.DetailedLogs(requests.Where(r => r.Path == "/v1/logs")).Where(l => l.ScopeName == typeof(PublicSourceFetcher).FullName);

    /// <summary>
    /// The http.client.request.duration histogram points with http.request.method GET and the synthetic success status.
    /// ExportMetricsServiceRequest.resource_metrics=1 → scope_metrics=2 → metrics=2; Metric.name=1, histogram=9;
    /// Histogram.data_points=1; HistogramDataPoint.attributes=9; KeyValue.key=1, value=2 (AnyValue string=1, int=3).
    /// </summary>
    private static IEnumerable<Dictionary<string, string>> FetchDurationPoints(IEnumerable<OtlpRequest> requests) =>
        from request in requests.Where(r => r.Path == "/v1/metrics")
        from resource in request.Payload.Messages(1)
        from scope in resource.Messages(2)
        from metric in scope.Messages(2)
        where metric.Text(1) == "http.client.request.duration"
        from histogram in metric.Messages(9)
        from point in histogram.Messages(1)
        let attributes = point.Messages(9).ToDictionary(
            kv => kv.Text(1) ?? string.Empty,
            kv => kv.Message(2)?.Text(1) ?? kv.Message(2)?.Varint(3)?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
            StringComparer.Ordinal)
        where attributes.GetValueOrDefault("http.request.method") == "GET"
            && attributes.GetValueOrDefault("http.response.status_code") == SuccessStatus.ToString(System.Globalization.CultureInfo.InvariantCulture)
        select attributes;

    private static IHost BuildHost(OtlpTestReceiver langfuse, OtlpTestReceiver otlp)
    {
        var keys = SyntheticLangfuseKeys.Create("fetch-canary");
        var builder = WorkerHost.CreateBuilder(["--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(new Dictionary<string, string?>
        {
            [TelemetryTestSettings.LangfusePublicKey] = keys.PublicValue,
            [TelemetryTestSettings.LangfuseSecretKey] = keys.SecretValue,
            [TelemetryTestSettings.LangfuseEndpoint] = langfuse.BaseUrl,
            [TelemetryTestSettings.OtlpEndpoint] = otlp.BaseUrl,
            ["Logging:LogLevel:Default"] = "Trace",
        }));
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        return builder.Build();
    }
}
