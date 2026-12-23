using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Telemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace JobRadar.Worker.Tests.Ingestion;

[Collection(HostTestsGroup.Name)]
public sealed class IngestionHostTests
{
    public static TheoryData<string, string?, string> InvalidSettings => new()
    {
        { "Ingestion:UserAgent", null, "Ingestion:UserAgent" },
        { "Ingestion:UserAgent", "", "Ingestion:UserAgent" },
        { "Ingestion:Sources:fixture:Enabled", "true", "Ingestion:Sources:fixture:Directory" },
        { "Ingestion:Sources:src-board:Enabled", "false", "Ingestion:Sources:src-board" },
        { "Ingestion:Sources:fixture:Kind", "Recording", "Ingestion:Sources:fixture:Kind" },
    };

    [Theory]
    [MemberData(nameof(InvalidSettings))]
    public async Task StartupFailsNamingTheSettingAndTheJobNeverRunsWhenIngestionSettingsAreInvalid(string key, string? value, string expectedSetting)
    {
        var job = new RecordingIngestionJob();
        using var host = BuildHost(new FakeTimeProvider(), job, new Dictionary<string, string?> { [key] = value });

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains(expectedSetting, error.Message, StringComparison.Ordinal);
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.Equal(0, job.Runs);
    }

    [Fact]
    public async Task StartupFailsNamingTheDirectoryWhenAnEnabledFixtureSourceHasNoDirectorySetting()
    {
        var job = new RecordingIngestionJob();
        using var host = BuildHost(new FakeTimeProvider(), job, new Dictionary<string, string?>
        {
            ["Ingestion:Sources:fixture:Enabled"] = "true",
            ["Ingestion:Sources:fixture:Directory"] = null,
        });
        Assert.Null(host.Services.GetRequiredService<IConfiguration>()["Ingestion:Sources:fixture:Directory"]);

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Ingestion:Sources:fixture:Directory", error.Message, StringComparison.Ordinal);
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.Equal(0, job.Runs);
    }

    [Fact]
    public async Task StartupFailsNamingTheSourceWhenAnEnabledSourceNameIsLongerThanTheStorageLimit()
    {
        var name = new string('n', 101);
        var job = new RecordingIngestionJob();
        using var host = BuildHost(new FakeTimeProvider(), job, new Dictionary<string, string?>
        {
            [$"Ingestion:Sources:{name}:Enabled"] = "true",
            [$"Ingestion:Sources:{name}:Kind"] = "Fixture",
            [$"Ingestion:Sources:{name}:Directory"] = AppContext.BaseDirectory,
        });

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains($"Ingestion:Sources:{name}", error.Message, StringComparison.Ordinal);
        Assert.Contains("100", error.Message, StringComparison.Ordinal);
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.Equal(0, job.Runs);
    }

    [Fact]
    public async Task HostStartsWithAnEnabledSourceNameAtTheStorageLimit()
    {
        var name = new string('n', 100);
        var job = new RecordingIngestionJob();
        using var host = BuildHost(new FakeTimeProvider(), job, new Dictionary<string, string?>
        {
            [$"Ingestion:Sources:{name}:Enabled"] = "true",
            [$"Ingestion:Sources:{name}:Kind"] = "Fixture",
            [$"Ingestion:Sources:{name}:Directory"] = AppContext.BaseDirectory,
        });

        await host.StartAsync();
        await host.StopAsync();
    }

    [Fact]
    public async Task StartupFailsNamingTheSourceWhenAnEnabledFixtureSourceUsesTheManagedPrefix()
    {
        var job = new RecordingIngestionJob();
        using var host = BuildHost(new FakeTimeProvider(), job, new Dictionary<string, string?>
        {
            ["Ingestion:Sources:SRC-board:Enabled"] = "true",
            ["Ingestion:Sources:SRC-board:Kind"] = "Fixture",
            ["Ingestion:Sources:SRC-board:Directory"] = AppContext.BaseDirectory,
        });

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Ingestion:Sources:SRC-board", error.Message, StringComparison.Ordinal);
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.Equal(0, job.Runs);
    }

    [Fact]
    public async Task StartupFailsNamingTheKindWhenAnEnabledSourceUsesAnExternalKind()
    {
        var job = new RecordingIngestionJob();
        using var host = BuildHost(new FakeTimeProvider(), job, new Dictionary<string, string?>
        {
            ["Ingestion:Sources:board:Enabled"] = "true",
            ["Ingestion:Sources:board:Kind"] = "Recording",
        });

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Ingestion:Sources:board:Kind", error.Message, StringComparison.Ordinal);
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.Equal(0, job.Runs);
    }

    [Fact]
    public async Task HostStartsAndResolvesTheRssSourceWithItsConfiguredUrl()
    {
        const string url = "https://feeds.example.test/jobs.xml";
        using var host = BuildHost(new FakeTimeProvider(), new RecordingIngestionJob(), new Dictionary<string, string?>
        {
            ["Ingestion:Sources:feed:Enabled"] = "true",
            ["Ingestion:Sources:feed:Kind"] = "rss",
            ["Ingestion:Sources:feed:Url"] = url,
        });

        await host.StartAsync();
        await host.StopAsync();

        var source = Assert.Single(host.Services.GetRequiredService<OfferSourceRegistry>().GetEnabledSources()).Create();
        Assert.Equal("Rss", source.Settings.Kind);
        Assert.Equal(url, source.Settings.Url);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("ftp://feeds.example.test/jobs.xml")]
    [InlineData("jobs.xml")]
    public async Task StartupRejectsAnEnabledRssSourceWithoutAnAbsoluteHttpUrl(string? url)
    {
        var job = new RecordingIngestionJob();
        using var host = BuildHost(new FakeTimeProvider(), job, new Dictionary<string, string?>
        {
            ["Ingestion:Sources:feed:Enabled"] = "true",
            ["Ingestion:Sources:feed:Kind"] = "Rss",
            ["Ingestion:Sources:feed:Url"] = url,
        });

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Ingestion:Sources:feed:Url", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, job.Runs);
    }

    [Fact]
    public async Task HostStartsWithAnEnabledJustJoinItSourceWithoutADirectory()
    {
        using var host = BuildHost(new FakeTimeProvider(), new RecordingIngestionJob(), new Dictionary<string, string?>
        {
            ["Ingestion:Sources:board:Enabled"] = "true",
            ["Ingestion:Sources:board:Kind"] = "JustJoinIt",
        });

        await host.StartAsync();
        var configured = Assert.Single(host.Services.GetRequiredService<OfferSourceRegistry>().GetEnabledSources());
        var source = Assert.IsType<JustJoinItOfferSource>(configured.Create());
        Assert.Null(source.Settings.Directory);
        await host.StopAsync();
    }

    [Theory]
    [InlineData("RateLimit", "0")]
    [InlineData("Cadence", "00:00:00")]
    public async Task StartupRejectsInvalidJustJoinItRateLimitOrCadence(string setting, string value)
    {
        using var host = BuildHost(new FakeTimeProvider(), new RecordingIngestionJob(), new Dictionary<string, string?>
        {
            ["Ingestion:Sources:board:Enabled"] = "true",
            ["Ingestion:Sources:board:Kind"] = "JustJoinIt",
            [$"Ingestion:Sources:board:{setting}"] = value,
        });

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains($"Ingestion:Sources:board:{setting}", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Ingestion:Sources:board:Kind", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HostStartsWithTheShippedSettingsAndTheFixtureSourceDisabled()
    {
        var job = new RecordingIngestionJob();
        using var host = BuildHost(new FakeTimeProvider(), job, new Dictionary<string, string?>());

        await host.StartAsync();
        await host.StopAsync();

        var options = host.Services.GetRequiredService<IOptions<IngestionOptions>>().Value;
        Assert.False(options.Sources["fixture"].Enabled);
        Assert.Empty(host.Services.GetRequiredService<OfferSourceRegistry>().GetEnabledSources());
    }

    [Fact]
    public async Task HostStartsWithNoFluffJobsRegisteredButDisabledInShippedSettings()
    {
        using var host = BuildHost(new FakeTimeProvider(), new RecordingIngestionJob(), []);

        await host.StartAsync();
        await host.StopAsync();

        var options = host.Services.GetRequiredService<IOptions<IngestionOptions>>().Value;
        Assert.False(options.Sources["nofluffjobs"].Enabled);
        Assert.Single(host.Services.GetServices<IOfferSourceFactory>(), factory => factory.Kind == "NoFluffJobs");
        Assert.Empty(host.Services.GetRequiredService<OfferSourceRegistry>().GetEnabledSources());
    }

    [Fact]
    public async Task HostStartsWithAnEnabledNoFluffJobsSourceWithoutADirectory()
    {
        using var host = BuildHost(new FakeTimeProvider(), new RecordingIngestionJob(), new Dictionary<string, string?>
        {
            ["Ingestion:Sources:nofluffjobs:Enabled"] = "true",
            ["Ingestion:Sources:nofluffjobs:Kind"] = "NoFluffJobs",
            ["Ingestion:Sources:nofluffjobs:Technology"] = "net",
            ["Ingestion:Sources:nofluffjobs:City"] = "warszawa",
        });

        await host.StartAsync();
        await host.StopAsync();

        var source = Assert.Single(host.Services.GetRequiredService<OfferSourceRegistry>().GetEnabledSources()).Create();
        Assert.Equal("NoFluffJobs", source.Settings.Kind);
        Assert.Null(source.Settings.Directory);
        Assert.Equal("net", source.Settings.Technology);
        Assert.Equal("warszawa", source.Settings.City);
    }

    [Fact]
    public async Task HostStartsWithTheLegacyFixtureSettingsAndTheFixtureSourceGetsNoAddressOrFilter()
    {
        using var directory = new TempDirectory().WithSyntheticFixtures();
        var job = new RecordingIngestionJob();
        using var host = BuildHost(new FakeTimeProvider(), job, new Dictionary<string, string?>
        {
            ["Ingestion:Sources:fixture:Enabled"] = "true",
            ["Ingestion:Sources:fixture:Directory"] = directory.Path,
        });

        await host.StartAsync();
        await host.StopAsync();

        var configured = Assert.Single(host.Services.GetRequiredService<OfferSourceRegistry>().GetEnabledSources());
        var fixture = Assert.IsType<FixtureOfferSource>(configured.Create());
        Assert.Equal(
            new OfferSourceSettings("fixture", "Fixture", "JobRadar/0.1 (+https://github.com/DanielDziubecki/job-radar)", 10, TimeSpan.FromDays(1), directory.Path),
            fixture.Settings);
        Assert.Null(fixture.Settings.Address);
        Assert.Null(fixture.Settings.Filter);

        var ids = new List<string>();
        await foreach (var item in fixture.FetchAsync(CancellationToken.None))
        {
            ids.Add(Assert.IsType<SourceOffer>(item.Offer).ExternalId);
        }

        Assert.Equal(["synthetic-001", "synthetic-002", "synthetic-003"], ids);
    }

    [Fact]
    public async Task HostStartsWithAddressAndFilterSetAndTheSourceGetsThemVerbatim()
    {
        using var directory = new TempDirectory().WithSyntheticFixtures();
        var job = new RecordingIngestionJob();
        using var host = BuildHost(new FakeTimeProvider(), job, new Dictionary<string, string?>
        {
            ["Ingestion:Sources:fixture:Enabled"] = "true",
            ["Ingestion:Sources:fixture:Directory"] = directory.Path,
            ["Ingestion:Sources:fixture:Address"] = "https://feeds.example.test/rss?tag=dotnet",
            ["Ingestion:Sources:fixture:Filter"] = "remote; B2B",
        });

        await host.StartAsync();
        await host.StopAsync();

        var configured = Assert.Single(host.Services.GetRequiredService<OfferSourceRegistry>().GetEnabledSources());
        var source = configured.Create();
        Assert.Equal("https://feeds.example.test/rss?tag=dotnet", source.Settings.Address);
        Assert.Equal("remote; B2B", source.Settings.Filter);
    }

    [Fact]
    public void EachSourceGetsItsOwnFetcherFromTheRegisteredFactory()
    {
        var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated());
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<PublicSourceFetcherFactory>();

        using var alpha = factory.Create(new OfferSourceSettings("alpha", "Feed", "JobRadarTest/1.0", 10, TimeSpan.FromDays(1), null));
        using var beta = factory.Create(new OfferSourceSettings("beta", "Feed", "JobRadarTest/1.0", 10, TimeSpan.FromDays(1), null));

        Assert.NotSame(alpha, beta);
    }

    [Fact]
    public async Task TheConfiguredMaxResponseBytesCapsTheFetchersTheWorkerCreates()
    {
        const string host = "feed.jobs.test";
        await using var server = new LoopbackHttpServer(_ => ServedResponse.Ok(new string('x', 300)));
        var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated());
        builder.Configuration["Ingestion:Fetch:MaxResponseBytes"] = "200";
        builder.Services.AddSingleton<TelemetryHostResolver>(new StrictHostResolver().Map(host, "93.184.216.34"));
        builder.Services.AddSingleton<ISourceConnector>(new RecordingConnector());
        using var app = builder.Build();
        var factory = app.Services.GetRequiredService<PublicSourceFetcherFactory>();
        using var fetcher = factory.Create(new OfferSourceSettings("alpha", "Feed", "JobRadarTest/1.0", 60_000, TimeSpan.FromDays(1), null));

        var failure = await Assert.ThrowsAsync<SourceFetchFailedException>(
            () => fetcher.FetchAsync(new Uri($"http://{host}:{server.Port}/feed"), CancellationToken.None));

        Assert.Equal(SourceFetchFailedException.Reasons.ResponseTooLarge, failure.Reason);
    }

    /// <summary>
    /// The real worker host over the shipped appsettings.json, with the given overrides (a null value removes
    /// the setting), a controllable clock and a recording job in place of the real one.
    /// </summary>
    private static IHost BuildHost(TimeProvider time, RecordingIngestionJob job, Dictionary<string, string?> overrides)
    {
        var builder = WorkerHost.CreateBuilder(["--contentRoot", AppContext.BaseDirectory, "--environment", "Production"]);
        foreach (var (key, value) in overrides.Where(p => p.Value is not null))
        {
            builder.Configuration[key] = value;
        }

        foreach (var (key, _) in overrides.Where(p => p.Value is null))
        {
            RemoveSetting(builder, key);
        }

        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated());
        builder.Services.AddSingleton(time);
        builder.Services.AddSingleton<IIngestionJob>(job);
        builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Trace);
        return builder.Build();
    }

    private static void RemoveSetting(HostApplicationBuilder builder, string key)
    {
        // Configuration can't delete a key, so the shipped JSON source is rebuilt without it.
        var flattened = builder.Configuration.AsEnumerable()
            .Where(p => p.Value is not null && !string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var sources = builder.Configuration.Sources;
        sources.Clear();
        builder.Configuration.AddInMemoryCollection(flattened);
    }

    private sealed class RecordingIngestionJob : IIngestionJob
    {
        private int _runs;

        public int Runs => Volatile.Read(ref _runs);

        public Task<IngestionRunSummary> RunAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _runs);
            return Task.FromResult(new IngestionRunSummary([]));
        }
    }
}
