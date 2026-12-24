using System.Diagnostics;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Pipeline;
using JobRadar.Worker.Pipeline;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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

    [Fact]
    public async Task HeartbeatsKeepComingAtEachIntervalWhileALongPipelineRunIsInProgress()
    {
        var logs = new CollectingLoggerProvider();
        var time = new ScheduleClock();
        var pipeline = new BlockingPipeline();
        var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(new Dictionary<string, string?>
        {
            ["Pipeline:RunAt"] = "06:00:00",
            ["Pipeline:TimeZone"] = "UTC",
            // Blank, so RunNowService returns before its own one-shot 1-minute delay could complete Ready.
            ["ConnectionStrings:JobRadar"] = "",
        }));
        builder.Services.AddSingleton<TimeProvider>(time);
        builder.Services.Replace(ServiceDescriptor.Singleton<IDailyPipeline>(pipeline));
        builder.Services.Replace(ServiceDescriptor.Singleton<IPipelineRunGate>(new OpenGate()));
        builder.Logging.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Trace);
        using var host = builder.Build();
        await host.StartAsync();
        // The scheduler arms its delay until RunAt in ExecuteAsync, after StartAsync returns.
        await time.Ready.Task.WaitAsync(WaitLimit);

        time.Advance(TimeSpan.FromMinutes(1));
        await pipeline.Started.Task.WaitAsync(WaitLimit);
        await WaitForHeartbeats(logs, 1);
        for (var beat = 2; beat <= 4; beat++)
        {
            time.Advance(TimeSpan.FromMinutes(1));
            await WaitForHeartbeats(logs, beat);
            Assert.False(pipeline.Finished, $"the run finished before heartbeat {beat}");
        }

        pipeline.Release.SetResult();
        await pipeline.Done.Task.WaitAsync(WaitLimit);
        await host.StopAsync();

        Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Error);
    }

    [Fact]
    public void ScheduleClockIsReadyOnlyForTheOneShotDelayNotTheHeartbeatsPeriodicTimer()
    {
        var time = new ScheduleClock();

        using (time.CreateTimer(_ => { }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1)))
        {
            Assert.False(time.Ready.Task.IsCompleted);
        }

        using (time.CreateTimer(_ => { }, null, TimeSpan.FromMinutes(1), Timeout.InfiniteTimeSpan))
        {
            Assert.True(time.Ready.Task.IsCompleted);
        }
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
        // No profile line: profile.md is read only by an open run that needs it, never at startup (#63).
        Assert.DoesNotContain(logs.Entries, e => e.Category.StartsWith("JobRadar", StringComparison.Ordinal)
            && e.Template != HeartbeatTemplate
            && !IsTelemetryDisabledStatus(e)
            && !IsLlmNotConfiguredStatus(e));
    }

    private static bool IsTelemetryDisabledStatus(CapturedLogEntry entry) =>
        entry.Category == typeof(JobRadar.Core.Telemetry.ResolvedTelemetry).FullName
        && entry.Level == LogLevel.Information
        && entry.Template == "{Exporter} export is disabled ({Reason})";

    private static bool IsLlmNotConfiguredStatus(CapturedLogEntry entry) =>
        entry.Category.StartsWith("JobRadar", StringComparison.Ordinal)
        && entry.Level == LogLevel.Information
        && entry.Template == "LLM embedding model is not configured";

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

    /// <summary>A fake clock that signals when the scheduler's one-shot delay until RunAt (06:00) is armed.</summary>
    private sealed class ScheduleClock : FakeTimeProvider
    {
        public ScheduleClock() : base(new DateTimeOffset(2027, 6, 1, 5, 59, 0, TimeSpan.Zero)) { }

        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            // The heartbeat's periodic timer has the same due time but a 1-minute period.
            if (dueTime == TimeSpan.FromMinutes(1) && period == Timeout.InfiniteTimeSpan)
            {
                Ready.TrySetResult();
            }

            return timer;
        }
    }

    /// <summary>A pipeline run that signals its start and lasts until the test releases it.</summary>
    private sealed class BlockingPipeline : IDailyPipeline
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Finished => Done.Task.IsCompleted;

        public async Task<PipelineRunSummary> RunAsync(DateTimeOffset deadline, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(cancellationToken);
                return new PipelineRunSummary([], 0m, null, null, Delivered: true, OnTime: true, deadline);
            }
            finally
            {
                Done.TrySetResult();
            }
        }
    }

    /// <summary>An always-open run lock, never paused: no database in these tests.</summary>
    private sealed class OpenGate : IPipelineRunGate
    {
        public Task<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken) => Task.FromResult<IAsyncDisposable>(new Released());

        public Task<bool> IsPausedAsync(CancellationToken cancellationToken) => Task.FromResult(false);

        public Task SetPausedAsync(bool paused, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RecordScheduledRunStartAsync(DateTimeOffset startedAt, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<SchedulerStatus> GetStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new SchedulerStatus(false, false, null));

        private sealed class Released : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
