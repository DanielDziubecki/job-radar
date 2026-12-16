using System.Diagnostics;
using JobRadar.Api.Tests.Support;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

using JobRadar.Worker;

namespace JobRadar.Worker.Tests;

[Collection(HostTestsGroup.Name)]
public sealed class HeartbeatTests
{
    private const string HeartbeatTemplate = "Worker heartbeat at {Timestamp}";
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task LogsOneHeartbeatPerMinuteWhenIntervalIsUnset()
    {
        await AssertOneHeartbeatPerInterval(configuredInterval: null, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task LogsOneHeartbeatPerConfiguredInterval()
    {
        await AssertOneHeartbeatPerInterval(configuredInterval: "00:00:10", TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-00:00:01")]
    [InlineData("abc")]
    public async Task StartupFailsNamingTheSettingWhenIntervalIsInvalid(string interval)
    {
        var logs = new CollectingLoggerProvider();
        using var host = BuildHost(interval, new FakeTimeProvider(), logs);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync());

        Assert.Contains("Worker:HeartbeatInterval", FullMessage(error), StringComparison.Ordinal);
        Assert.DoesNotContain(logs.Entries, e => e.Template == HeartbeatTemplate);
    }

    [Fact]
    public async Task HeartbeatLoopStopsWithin5SecondsWithoutErrors()
    {
        var logs = new CollectingLoggerProvider();
        var time = new FakeTimeProvider();
        using var host = BuildHost(configuredInterval: null, time, logs);
        await host.StartAsync();
        time.Advance(TimeSpan.FromMinutes(1));
        await WaitForHeartbeats(logs, 1);
        var stopwatch = Stopwatch.StartNew();

        await host.StopAsync();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"stop took {stopwatch.Elapsed}");
        Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task HeartbeatLoopExitsWithoutErrorsWhenCancelledBeforeAnyHeartbeat()
    {
        var logs = new CollectingLoggerProvider();
        using var host = BuildHost(configuredInterval: null, new FakeTimeProvider(), logs);
        await host.StartAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var stopwatch = Stopwatch.StartNew();

        await host.StopAsync(cancelled.Token);

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"stop took {stopwatch.Elapsed}");
        Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Error);
        Assert.DoesNotContain(logs.Entries, e => e.Template == HeartbeatTemplate);
    }

    private static async Task AssertOneHeartbeatPerInterval(string? configuredInterval, TimeSpan interval)
    {
        var logs = new CollectingLoggerProvider();
        var time = new FakeTimeProvider();
        using var host = BuildHost(configuredInterval, time, logs);
        await host.StartAsync();

        time.Advance(interval - TimeSpan.FromTicks(1));
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.Empty(Heartbeats(logs));

        time.Advance(TimeSpan.FromTicks(1));
        await WaitForHeartbeats(logs, 1);
        time.Advance(interval);
        await WaitForHeartbeats(logs, 2);
        time.Advance(interval);
        await WaitForHeartbeats(logs, 3);

        await host.StopAsync();
        var heartbeats = Heartbeats(logs);
        Assert.Equal(3, heartbeats.Count);
        Assert.All(heartbeats, e => Assert.Equal(LogLevel.Information, e.Level));
        Assert.All(heartbeats, e => Assert.Contains(e.State, p => p.Key == "Timestamp"));
        // Besides the heartbeats, only the two telemetry status lines logged at startup (#9 AC2).
        var telemetryStatus = logs.Entries.Where(IsTelemetryDisabledStatus).ToList();
        Assert.Equal(2, telemetryStatus.Count);
        Assert.Contains(telemetryStatus, e => e.Message.StartsWith("Langfuse export is disabled", StringComparison.Ordinal));
        Assert.Contains(telemetryStatus, e => e.Message.StartsWith("OTLP export is disabled", StringComparison.Ordinal));
        // And exactly one LLM status line: no embedding model is configured (#11 AC8).
        Assert.Single(logs.Entries, IsLlmNotConfiguredStatus);
        // And exactly one profile status line: no Profile:Path is set (#16).
        Assert.Single(logs.Entries, IsProfileNotConfiguredStatus);
        Assert.DoesNotContain(logs.Entries, e => e.Category.StartsWith("JobRadar", StringComparison.Ordinal)
            && e.Template != HeartbeatTemplate
            && !IsTelemetryDisabledStatus(e)
            && !IsLlmNotConfiguredStatus(e)
            && !IsProfileNotConfiguredStatus(e));
    }

    private static bool IsTelemetryDisabledStatus(CapturedLogEntry entry) =>
        entry.Category == typeof(JobRadar.Core.Telemetry.ResolvedTelemetry).FullName
        && entry.Level == LogLevel.Information
        && entry.Template == "{Exporter} export is disabled ({Reason})";

    private static bool IsLlmNotConfiguredStatus(CapturedLogEntry entry) =>
        entry.Category.StartsWith("JobRadar", StringComparison.Ordinal)
        && entry.Level == LogLevel.Information
        && entry.Template == "LLM embedding model is not configured";

    private static bool IsProfileNotConfiguredStatus(CapturedLogEntry entry) =>
        entry.Category.StartsWith("JobRadar", StringComparison.Ordinal)
        && entry.Level == LogLevel.Information
        && entry.Template == "Profile is not configured";

    private static IHost BuildHost(string? configuredInterval, TimeProvider time, CollectingLoggerProvider logs)
    {
        var builder = WorkerHost.CreateBuilder(["--environment", "Production"]);
        if (configuredInterval is not null)
        {
            builder.Configuration["Worker:HeartbeatInterval"] = configuredInterval;
        }

        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated());
        builder.Services.AddSingleton(time);
        builder.Logging.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Trace);
        return builder.Build();
    }

    private static List<CapturedLogEntry> Heartbeats(CollectingLoggerProvider logs) =>
        logs.Entries.Where(e => e.Template == HeartbeatTemplate).ToList();

    private static async Task WaitForHeartbeats(CollectingLoggerProvider logs, int count)
    {
        var stopwatch = Stopwatch.StartNew();
        while (Heartbeats(logs).Count < count)
        {
            Assert.True(stopwatch.Elapsed < WaitLimit, $"expected {count} heartbeats, saw {Heartbeats(logs).Count}");
            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }

        Assert.Equal(count, Heartbeats(logs).Count);
    }

    private static string FullMessage(Exception error) =>
        error is AggregateException aggregate
            ? string.Join(" | ", aggregate.Flatten().InnerExceptions.Select(FullMessage))
            : error.InnerException is null ? error.Message : $"{error.Message} | {FullMessage(error.InnerException)}";
}
