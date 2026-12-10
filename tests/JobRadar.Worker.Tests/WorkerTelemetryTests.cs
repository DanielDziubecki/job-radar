using System.Diagnostics;
using System.Net;
using System.Text;
using JobRadar.Api.Tests.Support;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace JobRadar.Worker.Tests;

/// <summary>OpenTelemetry in the worker host: startup logs, the heartbeat span and OTLP export.</summary>
[Collection(WorkerHosts.Name)]
public sealed class WorkerTelemetryTests
{
    private const string HeartbeatTemplate = "Worker heartbeat at {Timestamp}";
    private const string PublicKey = "pk-lf-synthetic-worker-public-8d21";
    private const string SecretKey = "sk-lf-synthetic-worker-secret-e60b";
    private static readonly string EncodedCredentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{PublicKey}:{SecretKey}"));
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task WithoutTelemetrySettingsTheWorkerBeatsAndLogsBothExportsDisabled()
    {
        var logs = new CollectingLoggerProvider();
        var time = new FakeTimeProvider();
        using var host = BuildHost([], time, logs);

        await host.StartAsync();
        time.Advance(TimeSpan.FromMinutes(1));
        await WaitForHeartbeatLog(logs);
        await host.StopAsync();

        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Information && e.Message.StartsWith("Langfuse export is disabled", StringComparison.Ordinal));
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Information && e.Message.StartsWith("OTLP export is disabled", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task InMemorySpansCaptureAHeartbeatSpanFromTheJobRadarSource()
    {
        var spans = new InMemorySpans();
        var time = new FakeTimeProvider();
        using var host = BuildHost([], time, new CollectingLoggerProvider(), spans);

        await host.StartAsync();
        time.Advance(TimeSpan.FromMinutes(1));
        await spans.WaitForAsync(IsHeartbeat);
        await host.StopAsync();

        var heartbeat = Assert.Single(spans.Spans, IsHeartbeat);
        Assert.Equal("job-radar-worker", heartbeat.ServiceName);
        Assert.Equal(ActivityStatusCode.Unset, heartbeat.Activity.Status);
    }

    [Fact]
    public async Task AFailingHeartbeatEndsItsSpanWithErrorStatusAndStillStopsTheHostAsBefore()
    {
        var spans = new InMemorySpans();
        var logs = new CollectingLoggerProvider();
        var time = new ThrowingClockTimeProvider();
        using var host = BuildHost([], time, logs, spans);
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        await host.StartAsync();

        time.FailClockReads = true;
        time.Advance(TimeSpan.FromMinutes(1));
        await spans.WaitForAsync(IsHeartbeat);
        await WaitUntil(() => lifetime.ApplicationStopping.IsCancellationRequested);
        await host.StopAsync();

        var heartbeat = Assert.Single(spans.Spans, IsHeartbeat);
        Assert.Equal(ActivityStatusCode.Error, heartbeat.Activity.Status);
        Assert.Equal("job-radar-worker", heartbeat.ServiceName);

        // The host's default for a failed BackgroundService, unchanged by telemetry: log the exception, stop the host.
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.Exception is ClockReadException);
        Assert.DoesNotContain(logs.Entries, e => e.Template == HeartbeatTemplate);
    }

    [Fact]
    public async Task LangfuseExportsTheHeartbeatSpanWithBasicAuthAndNoSecretInLogs()
    {
        await using var receiver = new OtlpTestReceiver();
        var logs = new CollectingLoggerProvider();
        var time = new FakeTimeProvider();
        var settings = new Dictionary<string, string?>
        {
            ["Telemetry:Langfuse:PublicKey"] = PublicKey,
            ["Telemetry:Langfuse:SecretKey"] = SecretKey,
            ["Telemetry:Langfuse:Endpoint"] = receiver.BaseUrl,
        };
        using (var host = BuildHost(settings, time, logs))
        {
            await host.StartAsync();
            time.Advance(TimeSpan.FromMinutes(1));
            await WaitForHeartbeatLog(logs);
            await host.StopAsync();
        }

        await receiver.WaitUntilAsync(r => Otlp.Spans(r).Any(s => s.Name == "worker.heartbeat"));
        var traces = receiver.On("/v1/traces");
        Assert.NotEmpty(traces);
        Assert.All(traces, r => Assert.Equal("POST", r.Method));
        Assert.All(traces, r => Assert.Equal($"Basic {EncodedCredentials}", r.Headers["Authorization"]));
        var heartbeat = Assert.Single(Otlp.Spans(traces), s => s.Name == "worker.heartbeat");
        Assert.Equal("job-radar-worker", heartbeat.ServiceName);
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Information
            && e.Message == $"Langfuse export is enabled: http://127.0.0.1:{receiver.Port}/");
        AssertNoLogContains(logs, SecretKey, EncodedCredentials);
    }

    [Fact]
    public async Task GenericOtlpExportsTheHeartbeatSpanCounterAndLogRecord()
    {
        await using var receiver = new OtlpTestReceiver();
        var time = new FakeTimeProvider();
        var logs = new CollectingLoggerProvider();
        using (var host = BuildHost(new Dictionary<string, string?> { ["Telemetry:Otlp:Endpoint"] = receiver.BaseUrl }, time, logs))
        {
            await host.StartAsync();
            time.Advance(TimeSpan.FromMinutes(1));
            await WaitForHeartbeatLog(logs);
            await host.StopAsync();
        }

        await receiver.WaitUntilAsync(r =>
            Otlp.Spans(r.Where(x => x.Path == "/v1/traces")).Any(s => s.Name == "worker.heartbeat")
            && Otlp.Metrics(r.Where(x => x.Path == "/v1/metrics")).Any(m => m.Name == "jobradar.worker.heartbeats")
            && Otlp.Logs(r.Where(x => x.Path == "/v1/logs")).Any(l => l.Body == HeartbeatTemplate));
        Assert.Contains(Otlp.Spans(receiver.On("/v1/traces")), s => s.ServiceName == "job-radar-worker" && s.Name == "worker.heartbeat");
        Assert.Contains(Otlp.Metrics(receiver.On("/v1/metrics")), m => m.ServiceName == "job-radar-worker" && m.Name == "jobradar.worker.heartbeats");
        Assert.Contains(Otlp.Logs(receiver.On("/v1/logs")), l => l.ServiceName == "job-radar-worker" && l.Body == HeartbeatTemplate);
        Assert.All(receiver.Requests, r => Assert.Equal("POST", r.Method));
        Assert.All(receiver.Requests, r => Assert.False(r.Headers.ContainsKey("Authorization")));
    }

    [Fact]
    public async Task OnlyTheLangfusePublicKeyStartsTheWorkerWithAnIncompleteWarningAndNoKey()
    {
        var logs = new CollectingLoggerProvider();
        var time = new FakeTimeProvider();
        using var host = BuildHost(new Dictionary<string, string?> { ["Telemetry:Langfuse:PublicKey"] = PublicKey }, time, logs);

        await host.StartAsync();
        time.Advance(TimeSpan.FromMinutes(1));
        await WaitForHeartbeatLog(logs);
        await host.StopAsync();

        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Langfuse configuration is incomplete", StringComparison.Ordinal));
        AssertNoLogContains(logs, PublicKey);
    }

    [Fact]
    public async Task LowerPriorityTelemetrySettingsNeverEnableAnExporterInAWorkerTestHost()
    {
        await using var ambient = new OtlpTestReceiver();
        var logs = new CollectingLoggerProvider();
        var time = new FakeTimeProvider();
        var live = new Dictionary<string, string?>
        {
            ["Telemetry:Langfuse:PublicKey"] = PublicKey,
            ["Telemetry:Langfuse:SecretKey"] = SecretKey,
            ["Telemetry:Langfuse:Endpoint"] = ambient.BaseUrl,
            ["Telemetry:Otlp:Endpoint"] = ambient.BaseUrl,
        };
        using (var host = BuildHost([], time, logs, ambientSettings: live))
        {
            await host.StartAsync();
            time.Advance(TimeSpan.FromMinutes(1));
            await WaitForHeartbeatLog(logs);
            await host.StopAsync();
        }

        Assert.Contains(logs.Entries, e => e.Message == "Langfuse export is disabled (not configured)");
        Assert.Contains(logs.Entries, e => e.Message == "OTLP export is disabled (not configured)");
        Assert.Empty(ambient.Requests);
    }

    [Fact]
    public async Task AHalfConfiguredWorkerTestHostNeverPicksUpTheMissingLangfuseKeyFromLowerPrioritySettings()
    {
        await using var ambient = new OtlpTestReceiver();
        var logs = new CollectingLoggerProvider();
        var time = new FakeTimeProvider();
        var live = new Dictionary<string, string?>
        {
            ["Telemetry:Langfuse:SecretKey"] = SecretKey,
            ["Telemetry:Langfuse:Endpoint"] = ambient.BaseUrl,
        };
        var settings = new Dictionary<string, string?> { ["Telemetry:Langfuse:PublicKey"] = PublicKey };
        using (var host = BuildHost(settings, time, logs, ambientSettings: live))
        {
            await host.StartAsync();
            time.Advance(TimeSpan.FromMinutes(1));
            await WaitForHeartbeatLog(logs);
            await host.StopAsync();
        }

        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Langfuse configuration is incomplete", StringComparison.Ordinal));
        Assert.Empty(ambient.Requests);
    }

    private static bool IsHeartbeat(CapturedSpan span) =>
        span.Activity.Source.Name == "JobRadar" && span.Activity.OperationName == "worker.heartbeat";

    private static IHost BuildHost(
        Dictionary<string, string?> settings,
        TimeProvider time,
        CollectingLoggerProvider logs,
        InMemorySpans? spans = null,
        Dictionary<string, string?>? ambientSettings = null)
    {
        var builder = WorkerHost.CreateBuilder([]);
        // Stands in for live settings from the environment or user secrets, below the test's own layer.
        builder.Configuration.AddInMemoryCollection(ambientSettings ?? []);
        // Last layer: every telemetry setting cleared, then only this test's values.
        builder.Configuration.AddInMemoryCollection(TelemetryIsolation.Settings(settings));

        builder.Services.AddSingleton(time);
        // Providers are kept, not cleared: the OpenTelemetry logger provider is one of them.
        builder.Logging.AddProvider(logs).SetMinimumLevel(LogLevel.Trace);
        spans?.AttachTo(builder.Services);
        return builder.Build();
    }

    private static Task WaitForHeartbeatLog(CollectingLoggerProvider logs) =>
        WaitUntil(() => logs.Entries.Any(e => e.Template == HeartbeatTemplate));

    private static async Task WaitUntil(Func<bool> condition)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(stopwatch.Elapsed < WaitLimit, "condition not met in time");
            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }
    }

    private static void AssertNoLogContains(CollectingLoggerProvider logs, params string[] forbidden) =>
        Assert.All(logs.Entries, entry => Assert.All(entry.AllText(), text =>
            Assert.All(forbidden, value => Assert.DoesNotContain(value, text, StringComparison.Ordinal))));

    private sealed class ClockReadException() : Exception("synthetic clock failure");

    /// <summary>A fake clock whose reads throw once armed, so the heartbeat's work fails inside its span.</summary>
    private sealed class ThrowingClockTimeProvider : FakeTimeProvider
    {
        public bool FailClockReads { get; set; }

        public override DateTimeOffset GetUtcNow() =>
            FailClockReads
                ? throw new ClockReadException()
                : base.GetUtcNow();
    }
}
