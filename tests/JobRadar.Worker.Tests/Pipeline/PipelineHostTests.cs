using System.Collections.Concurrent;
using System.Diagnostics;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Pipeline;
using JobRadar.Worker.Pipeline;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace JobRadar.Worker.Tests.Pipeline;

/// <summary>The daily pipeline schedule in the real worker host, with a fake clock and a recording pipeline.</summary>
[Collection(HostTestsGroup.Name)]
public sealed class PipelineHostTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(100);

    // ---- AC7: daily at RunAt in the configured zone, across spring-forward -------------------------------

    [Fact]
    public async Task NoRunHappensAtStartupOrBeforeRunAtAndRunsFollowWarsawLocalTimeAcrossSpringForwardAndStopWithTheHost()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 3, 27, 4, 0, 0, TimeSpan.Zero));
        var pipeline = new RecordingPipeline(time);
        using var host = BuildHost(time, pipeline, new() { ["Pipeline:RunAt"] = "06:00:00", ["Pipeline:TimeZone"] = "Europe/Warsaw" });

        await host.StartAsync();
        await Task.Delay(Settle);
        await Task.Delay(Settle);
        Assert.Empty(pipeline.Runs);
        await AdvanceTo(time, new DateTimeOffset(2027, 3, 27, 4, 59, 59, TimeSpan.Zero));
        Assert.Empty(pipeline.Runs);
        await AdvanceTo(time, new DateTimeOffset(2027, 3, 27, 5, 0, 0, TimeSpan.Zero));
        await WaitForRuns(pipeline, 1);
        await AdvanceTo(time, new DateTimeOffset(2027, 3, 28, 3, 59, 59, TimeSpan.Zero));
        Assert.Single(pipeline.Runs);
        await AdvanceTo(time, new DateTimeOffset(2027, 3, 28, 4, 0, 0, TimeSpan.Zero));
        await WaitForRuns(pipeline, 2);
        await host.StopAsync();
        time.Advance(TimeSpan.FromDays(3));
        await Task.Delay(Settle);

        Assert.Equal(
            [new DateTimeOffset(2027, 3, 27, 5, 0, 0, TimeSpan.Zero), new DateTimeOffset(2027, 3, 28, 4, 0, 0, TimeSpan.Zero)],
            pipeline.Runs.Select(r => r.StartedAt));
    }

    // ---- AC8: shipped defaults ------------------------------------------------------------------------------

    [Fact]
    public async Task TheShippedSettingsRunAtSixWithADeadlineOfSevenInWarsawWithFileDeliveryOffAndOnlyThePipelineScheduler()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var pipeline = new RecordingPipeline(time);
        using var host = BuildHost(time, pipeline, ShippedSettings());

        await host.StartAsync();
        await Task.Delay(Settle);
        await host.StopAsync();

        var options = host.Services.GetRequiredService<IOptions<PipelineOptions>>().Value;
        Assert.Equal((TimeSpan.FromHours(6), TimeSpan.FromHours(7), "Europe/Warsaw"), (options.RunAt, options.Deadline, options.TimeZone));
        Assert.Equal(TimeSpan.FromMinutes(10), options.RunNowTimeout);
        Assert.Equal("00:10:00", ShippedSettings()["Pipeline:RunNow:Timeout"]);
        var delivery = host.Services.GetRequiredService<IOptions<Core.Digest.DigestDeliveryOptions>>().Value;
        Assert.True(string.IsNullOrEmpty(delivery.Directory));
        Assert.False(delivery.Enabled);
        var hosted = host.Services.GetServices<IHostedService>().Select(s => s.GetType().Name).ToList();
        Assert.Contains(nameof(PipelineHostedService), hosted);
        Assert.DoesNotContain("IngestionHostedService", hosted);
        Assert.Empty(pipeline.Runs);
    }

    [Fact]
    public void TheJobRadarHostedServicesAreExactlyHeartbeatPipelineSchedulerRunNowTailoringConsumerAndTheTwoStartupLoggers()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 6, 1, 12, 0, 0, TimeSpan.Zero));
        using var host = BuildHost(time, new RecordingPipeline(time), ShippedSettings());

        var owned = host.Services.GetServices<IHostedService>()
            .Select(s => s.GetType())
            .Where(t => t.Assembly.GetName().Name?.StartsWith("JobRadar.", StringComparison.Ordinal) == true)
            .Select(t => t.FullName)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(
            [
                "JobRadar.Core.Llm.LlmServiceCollectionExtensions+LlmStatusLogger",
                "JobRadar.Core.Telemetry.TelemetryServiceCollectionExtensions+TelemetryStatusLogger",
                "JobRadar.Worker.Cv.CvTailoringHostedService",
                "JobRadar.Worker.HeartbeatService",
                "JobRadar.Worker.Pipeline.PipelineHostedService",
                "JobRadar.Worker.Pipeline.RunNowService",
            ],
            owned);
    }

    [Fact]
    public async Task ALeftoverIngestionIntervalSettingIsIgnoredAndTheHostStarts()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 6, 1, 12, 0, 0, TimeSpan.Zero));
        using var host = BuildHost(time, new RecordingPipeline(time), new() { ["Ingestion:Interval"] = "00:00:00" });

        await host.StartAsync();
        await Task.Delay(Settle);
        await host.StopAsync();
    }

    // ---- #356 AC1: the run-now timeout defaults to ten minutes and is read from Pipeline:RunNow:Timeout -------------

    [Theory]
    [InlineData(null, "00:10:00")]
    [InlineData("00:03:30", "00:03:30")]
    public void TheRunNowTimeoutIsTenMinutesWhenUnsetAndOtherwiseTheConfiguredValue(string? configured, string expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Pipeline:RunNow:Timeout"] = configured })
            .Build();
        using var services = new ServiceCollection().AddJobRadarPipelineOptions(configuration).BuildServiceProvider();

        var options = services.GetRequiredService<IOptions<PipelineOptions>>().Value;

        Assert.Equal(TimeSpan.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), options.RunNowTimeout);
    }

    // ---- AC9: invalid settings stop startup, naming the setting ------------------------------------------------

    public static TheoryData<string, string, string> InvalidSettings => new()
    {
        { "Pipeline:TimeZone", "Europe/Atlantis", "Pipeline:TimeZone" },
        { "Pipeline:TimeZone", "", "Pipeline:TimeZone" },
        { "Pipeline:RunAt", "-00:01:00", "Pipeline:RunAt" },
        { "Pipeline:RunAt", "24:00:00", "Pipeline:RunAt" },
        { "Pipeline:RunAt", "1.00:00:00", "Pipeline:RunAt" },
        { "Pipeline:Deadline", "-01:00:00", "Pipeline:Deadline" },
        { "Pipeline:Deadline", "24:00:00", "Pipeline:Deadline" },
        { "Pipeline:Deadline", "1.02:00:00", "Pipeline:Deadline" },
        { "Pipeline:RunNow:Timeout", "00:00:00", "Pipeline:RunNow:Timeout" },
        { "Pipeline:RunNow:Timeout", "-00:01:00", "Pipeline:RunNow:Timeout" },
        { "Pipeline:RunNow:Timeout", "abc", "Pipeline:RunNow:Timeout" },
    };

    [Theory]
    [MemberData(nameof(InvalidSettings))]
    public async Task StartupFailsNamingTheSettingAndThePipelineNeverRunsWhenAPipelineSettingIsInvalid(string key, string value, string expectedSetting)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 6, 1, 3, 59, 0, TimeSpan.Zero));
        var pipeline = new RecordingPipeline(time);
        using var host = BuildHost(time, pipeline, new() { [key] = value });

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains(expectedSetting, error.Message, StringComparison.Ordinal);
        time.Advance(TimeSpan.FromDays(2));
        await Task.Delay(Settle);
        Assert.Empty(pipeline.Runs);
    }

    // ---- AC12: the deadline passed to the run ---------------------------------------------------------------

    [Theory]
    [InlineData("06:00:00", "07:00:00", "2027-06-01T04:00:00Z", "2027-06-01T05:00:00Z")]
    [InlineData("23:00:00", "01:00:00", "2027-06-01T21:00:00Z", "2027-06-01T23:00:00Z")]
    public async Task TheRunGetsTheDeadlineOnItsOwnLocalDateOrTheNextWhenTheDeadlineIsNotLaterThanRunAt(
        string runAt, string deadline, string expectedRun, string expectedDeadline)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var pipeline = new RecordingPipeline(time);
        using var host = BuildHost(time, pipeline, new()
        {
            ["Pipeline:RunAt"] = runAt,
            ["Pipeline:Deadline"] = deadline,
            ["Pipeline:TimeZone"] = "Europe/Warsaw",
        });

        await host.StartAsync();
        await Task.Delay(Settle);
        await AdvanceTo(time, DateTimeOffset.Parse(expectedRun, System.Globalization.CultureInfo.InvariantCulture));
        await WaitForRuns(pipeline, 1);
        await host.StopAsync();

        var run = Assert.Single(pipeline.Runs);
        Assert.Equal(DateTimeOffset.Parse(expectedRun, System.Globalization.CultureInfo.InvariantCulture), run.StartedAt);
        Assert.Equal(DateTimeOffset.Parse(expectedDeadline, System.Globalization.CultureInfo.InvariantCulture), run.Deadline);
    }

    [Fact]
    public async Task ARunPushedPastMidnightByAClockChangeKeepsTheDeadlineOfItsScheduledDate()
    {
        // America/Nuuk springs forward from 23:00 to 00:00 on 2027-03-27, so 23:30 that day does not exist and the
        // run starts at the change: 00:00 on 2027-03-28 (01:00Z). Its 01:00 deadline is the day after the scheduled
        // date, 2027-03-28 01:00 at -01, not a day later.
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 3, 27, 12, 0, 0, TimeSpan.Zero));
        var pipeline = new RecordingPipeline(time);
        using var host = BuildHost(time, pipeline, new()
        {
            ["Pipeline:RunAt"] = "23:30:00",
            ["Pipeline:Deadline"] = "01:00:00",
            ["Pipeline:TimeZone"] = "America/Nuuk",
        });

        await host.StartAsync();
        await Task.Delay(Settle);
        await AdvanceTo(time, new DateTimeOffset(2027, 3, 28, 1, 0, 0, TimeSpan.Zero));
        await WaitForRuns(pipeline, 1);
        await host.StopAsync();

        var run = Assert.Single(pipeline.Runs);
        Assert.Equal(new DateTimeOffset(2027, 3, 28, 1, 0, 0, TimeSpan.Zero), run.StartedAt);
        Assert.Equal(new DateTimeOffset(2027, 3, 28, 2, 0, 0, TimeSpan.Zero), run.Deadline);
    }

    // ---- AC13: a thrown run is logged and the schedule goes on ----------------------------------------------

    [Fact]
    public async Task ARunThatThrowsIsLoggedAtErrorWithItsTypeAndThePipelineRunsAgainAtTheNextRunAt()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 6, 1, 3, 0, 0, TimeSpan.Zero));
        var pipeline = new RecordingPipeline(time, throwOnFirstRun: true);
        var logs = new CollectingLoggerProvider();
        using var host = BuildHost(time, pipeline, new() { ["Pipeline:RunAt"] = "06:00:00" }, logs);

        await host.StartAsync();
        await Task.Delay(Settle);
        await AdvanceTo(time, new DateTimeOffset(2027, 6, 1, 4, 0, 0, TimeSpan.Zero));
        await WaitForRuns(pipeline, 1);
        await WaitFor(() => logs.Entries.Any(e => e.Level == LogLevel.Error && e.Message.Contains(nameof(InvalidOperationException), StringComparison.Ordinal)));
        await AdvanceTo(time, new DateTimeOffset(2027, 6, 2, 4, 0, 0, TimeSpan.Zero));
        await WaitForRuns(pipeline, 2);
        await host.StopAsync();

        var failure = Assert.Single(logs.Entries, e => e.Level == LogLevel.Error);
        Assert.Equal(typeof(PipelineHostedService).FullName, failure.Category);
        Assert.Contains(nameof(InvalidOperationException), failure.Message, StringComparison.Ordinal);
        Assert.Equal(new DateTimeOffset(2027, 6, 2, 4, 0, 0, TimeSpan.Zero), pipeline.Runs[^1].StartedAt);
    }

    // ---- AC14: a skipped and a repeated RunAt ---------------------------------------------------------------

    [Fact]
    public async Task ARunAtSkippedBySpringForwardRunsOnceAtThreeOClockSummerTime()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 3, 27, 12, 0, 0, TimeSpan.Zero));
        var pipeline = new RecordingPipeline(time);
        using var host = BuildHost(time, pipeline, new() { ["Pipeline:RunAt"] = "02:30:00", ["Pipeline:TimeZone"] = "Europe/Warsaw" });

        await host.StartAsync();
        await Task.Delay(Settle);
        await AdvanceTo(time, new DateTimeOffset(2027, 3, 28, 0, 59, 59, TimeSpan.Zero));
        Assert.Empty(pipeline.Runs);
        await AdvanceTo(time, new DateTimeOffset(2027, 3, 28, 1, 0, 0, TimeSpan.Zero));
        await WaitForRuns(pipeline, 1);
        await AdvanceTo(time, new DateTimeOffset(2027, 3, 28, 22, 0, 0, TimeSpan.Zero));
        await host.StopAsync();

        var run = Assert.Single(pipeline.Runs);
        Assert.Equal(new DateTimeOffset(2027, 3, 28, 1, 0, 0, TimeSpan.Zero), run.StartedAt);
    }

    [Fact]
    public async Task ARunAtWithSecondsSkippedBySpringForwardRunsExactlyAtTheClockChange()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 3, 27, 12, 0, 0, TimeSpan.Zero));
        var pipeline = new RecordingPipeline(time);
        using var host = BuildHost(time, pipeline, new() { ["Pipeline:RunAt"] = "02:30:45", ["Pipeline:TimeZone"] = "Europe/Warsaw" });

        await host.StartAsync();
        await Task.Delay(Settle);
        await AdvanceTo(time, new DateTimeOffset(2027, 3, 28, 1, 0, 0, TimeSpan.Zero));
        await WaitForRuns(pipeline, 1);
        await host.StopAsync();

        var run = Assert.Single(pipeline.Runs);
        Assert.Equal(new DateTimeOffset(2027, 3, 28, 1, 0, 0, TimeSpan.Zero), run.StartedAt);
    }

    [Fact]
    public async Task ADeadlineWithSecondsSkippedBySpringForwardIsTheClockChangeItself()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 3, 27, 12, 0, 0, TimeSpan.Zero));
        var pipeline = new RecordingPipeline(time);
        using var host = BuildHost(time, pipeline, new()
        {
            ["Pipeline:RunAt"] = "01:00:00",
            ["Pipeline:Deadline"] = "02:15:30",
            ["Pipeline:TimeZone"] = "Europe/Warsaw",
        });

        await host.StartAsync();
        await Task.Delay(Settle);
        await AdvanceTo(time, new DateTimeOffset(2027, 3, 28, 0, 0, 0, TimeSpan.Zero));
        await WaitForRuns(pipeline, 1);
        await host.StopAsync();

        var run = Assert.Single(pipeline.Runs);
        Assert.Equal(new DateTimeOffset(2027, 3, 28, 1, 0, 0, TimeSpan.Zero), run.Deadline);
    }

    [Fact]
    public async Task ARunAtRepeatedByFallBackRunsOnceAtItsFirstOccurrence()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 10, 30, 12, 0, 0, TimeSpan.Zero));
        var pipeline = new RecordingPipeline(time);
        using var host = BuildHost(time, pipeline, new() { ["Pipeline:RunAt"] = "02:30:00", ["Pipeline:TimeZone"] = "Europe/Warsaw" });

        await host.StartAsync();
        await Task.Delay(Settle);
        await AdvanceTo(time, new DateTimeOffset(2027, 10, 31, 0, 29, 59, TimeSpan.Zero));
        Assert.Empty(pipeline.Runs);
        await AdvanceTo(time, new DateTimeOffset(2027, 10, 31, 0, 30, 0, TimeSpan.Zero));
        await WaitForRuns(pipeline, 1);
        await AdvanceTo(time, new DateTimeOffset(2027, 10, 31, 1, 30, 0, TimeSpan.Zero));
        await AdvanceTo(time, new DateTimeOffset(2027, 10, 31, 22, 0, 0, TimeSpan.Zero));
        await host.StopAsync();

        var run = Assert.Single(pipeline.Runs);
        Assert.Equal(new DateTimeOffset(2027, 10, 31, 0, 30, 0, TimeSpan.Zero), run.StartedAt);
    }

    // ---- #66 AC4: staging with Fixture off and no profile -------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InStagingWithFixtureOffAndNoProfileAScheduledRunIngestsNoFixtureOffersAndSkipsRankingDigestAndDelivery()
    {
        var database = await postgres.CreateMigratedDatabaseAsync();
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 6, 1, 3, 0, 0, TimeSpan.Zero));
        var logs = new CollectingLoggerProvider();
        var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(new Dictionary<string, string?>
        {
            ["ConnectionStrings:JobRadar"] = database,
            [Core.PrivateData.PrivateDataGuard.EnabledSetting] = "true",
            // The only Ingestion override: the folder the image ships; Enabled stays false as shipped.
            ["Ingestion:Sources:fixture:Directory"] = Path.Combine(AppContext.BaseDirectory, "Ingestion", "Fixtures"),
        }));
        builder.Services.AddSingleton<Core.PrivateData.IEnvironmentVariableReader>(FixedEnvironmentVariables.Staging());
        builder.Services.AddSingleton<TimeProvider>(time);
        builder.Logging.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Information);
        using var host = builder.Build();
        Assert.False(host.Services.GetRequiredService<IConfiguration>().GetValue<bool>("Ingestion:Sources:fixture:Enabled"));

        await host.StartAsync();
        await Task.Delay(Settle);
        await AdvanceTo(time, new DateTimeOffset(2027, 6, 1, 4, 0, 0, TimeSpan.Zero));
        // The pipeline's own skip message: the snapshot source logs its "no profile" at the run's start, before ingestion.
        await WaitFor(() => logs.Entries.Any(IsNoProfileSkip), "the run never reported its no-profile skip");
        await host.StopAsync();

        var pipelineLogs = logs.Entries.Where(e => e.Category == typeof(DailyPipeline).FullName).ToList();
        foreach (var stage in new[] { "ingestion", "extraction", "deduplication" })
        {
            Assert.Contains(pipelineLogs, e => e.Message.StartsWith($"Pipeline stage {stage} succeeded", StringComparison.Ordinal));
        }

        Assert.Contains(pipelineLogs, e => e.Level == LogLevel.Information
            && IsNoProfileSkip(e)
            && e.State.Any(p => p.Key == "DurationMs" && p.Value is double));
        Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Error);
        await using var context = PostgresContainerFixture.NewContext(database);
        Assert.Equal(0, await context.RawOffers.CountAsync(r => r.Source == "fixture"));
        Assert.Equal(0, await context.Digests.CountAsync());
    }

    private static bool IsNoProfileSkip(CapturedLogEntry e) =>
        e.Template == "Pipeline run skipped ranking, digest and delivery: {SkipReason} in {DurationMs} ms"
        && e.State.Any(p => p.Key == "SkipReason" && Equals(p.Value, DailyPipeline.NoProfileReason));

    /// <summary>
    /// The real worker host over the shipped appsettings.json and the given overrides, with a controllable clock
    /// and a recording pipeline in place of the real one.
    /// </summary>
    private static IHost BuildHost(TimeProvider time, IDailyPipeline pipeline, Dictionary<string, string?> overrides, CollectingLoggerProvider? logs = null)
    {
        var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(overrides));
        builder.Services.AddSingleton(time);
        builder.Services.AddSingleton(pipeline);
        // No database here: an always-open gate, never paused (the real one is tested in SchedulerGateTests).
        builder.Services.AddSingleton<IPipelineRunGate>(new OpenGate());
        builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Trace);
        if (logs is not null)
        {
            builder.Logging.AddProvider(logs);
        }

        return builder.Build();
    }

    /// <summary>The Pipeline and Digest:Delivery sections exactly as shipped, layered last so ambient settings can't change them.</summary>
    private static Dictionary<string, string?> ShippedSettings() =>
        new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false)
            .Build()
            .AsEnumerable()
            .Where(p => p.Key.StartsWith("Pipeline:", StringComparison.Ordinal) || p.Key.StartsWith("Digest:Delivery:", StringComparison.Ordinal))
            .ToDictionary(p => p.Key, p => p.Value);

    /// <summary>Advances the fake clock in steps of at most an hour, letting the scheduler react after each.</summary>
    private static async Task AdvanceTo(FakeTimeProvider time, DateTimeOffset target)
    {
        while (time.GetUtcNow() < target)
        {
            var step = target - time.GetUtcNow();
            time.Advance(step > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : step);
            await Task.Delay(TimeSpan.FromMilliseconds(5));
        }

        await Task.Delay(Settle);
    }

    private static async Task WaitForRuns(RecordingPipeline pipeline, int count)
    {
        await WaitFor(() => pipeline.Runs.Length >= count, $"expected {count} runs, saw {pipeline.Runs.Length}");
        Assert.Equal(count, pipeline.Runs.Length);

        // Let the scheduler arm its timer for the next RunAt before the clock moves again.
        await Task.Delay(Settle);
    }

    private static async Task WaitFor(Func<bool> condition, string? message = null)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(stopwatch.Elapsed < WaitLimit, message ?? "condition not met in time");
            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }
    }

    private sealed record Run(DateTimeOffset StartedAt, DateTimeOffset Deadline);

    private sealed class OpenGate : IPipelineRunGate
    {
        private DateTimeOffset? _lastStart;

        public Task<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken) => Task.FromResult<IAsyncDisposable>(new Released());

        public Task<bool> IsPausedAsync(CancellationToken cancellationToken) => Task.FromResult(false);

        public Task SetPausedAsync(bool paused, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RecordScheduledRunStartAsync(DateTimeOffset startedAt, CancellationToken cancellationToken)
        {
            _lastStart = startedAt;
            return Task.CompletedTask;
        }

        public Task<SchedulerStatus> GetStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new SchedulerStatus(false, false, _lastStart));

        private sealed class Released : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingPipeline(TimeProvider time, bool throwOnFirstRun = false) : IDailyPipeline
    {
        private readonly ConcurrentQueue<Run> _runs = new();

        public Run[] Runs => _runs.ToArray();

        public Task<PipelineRunSummary> RunAsync(DateTimeOffset deadline, CancellationToken cancellationToken)
        {
            _runs.Enqueue(new Run(time.GetUtcNow(), deadline));
            if (throwOnFirstRun && _runs.Count == 1)
            {
                throw new InvalidOperationException("synthetic pipeline failure");
            }

            return Task.FromResult(new PipelineRunSummary([], 0m, null, null, Delivered: true, OnTime: true, deadline));
        }
    }
}
