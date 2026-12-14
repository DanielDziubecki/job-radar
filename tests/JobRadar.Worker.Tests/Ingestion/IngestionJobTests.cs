using JobRadar.Core.Ingestion;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobRadar.Worker.Tests.Ingestion;

public sealed class IngestionJobTests
{
    private const string UserAgent = "JobRadarTest/1.0 (+https://example.test/bot)";

    [Fact]
    public async Task DisabledSourceIsNeverAskedForOffersAndNothingIsStoredForIt()
    {
        var store = new InMemoryRawOfferStore();
        var recording = new RecordingSourceFactory("Recording", s => [new SourceOffer($"{s.Name}-1", $"{{\"from\":\"{s.Name}\"}}")]);
        using var services = IngestionServices.Build(
            new Dictionary<string, string?>
            {
                ["UserAgent"] = UserAgent,
                ["Sources:off:Enabled"] = "false",
                ["Sources:off:Kind"] = "Recording",
                ["Sources:on:Enabled"] = "true",
                ["Sources:on:Kind"] = "Recording",
            },
            store,
            factories: recording);

        var summary = await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        Assert.DoesNotContain(recording.Created, s => s.Name == "off");
        Assert.DoesNotContain(recording.Fetched, s => s.Name == "off");
        Assert.DoesNotContain(store.Rows, r => r.Source == "off");
        var row = Assert.Single(store.Rows);
        Assert.Equal(("on", "on-1"), (row.Source, row.ExternalId));
        var only = Assert.Single(summary.Sources);
        Assert.Equal(new SourceRunSummary("on", 1, 0, 0, 0, SourceFailed: false), only);
    }

    [Fact]
    public async Task EachSourceReceivesTheUserAgentAndItsOwnRateLimitAndCadence()
    {
        var recording = new RecordingSourceFactory("Recording", _ => []);
        using var services = IngestionServices.Build(
            new Dictionary<string, string?>
            {
                ["UserAgent"] = UserAgent,
                ["Sources:alpha:Enabled"] = "true",
                ["Sources:alpha:Kind"] = "Recording",
                ["Sources:alpha:RateLimit"] = "5",
                ["Sources:alpha:Cadence"] = "06:00:00",
                ["Sources:beta:Enabled"] = "true",
                ["Sources:beta:Kind"] = "Recording",
                ["Sources:beta:RateLimit"] = "30",
                ["Sources:beta:Cadence"] = "12:00:00",
            },
            new InMemoryRawOfferStore(),
            factories: recording);

        await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        var fetched = recording.Fetched.OrderBy(s => s.Name, StringComparer.Ordinal).ToList();
        Assert.Equal(2, fetched.Count);
        Assert.Equal(new OfferSourceSettings("alpha", "Recording", UserAgent, 5, TimeSpan.FromHours(6), null), fetched[0]);
        Assert.Equal(new OfferSourceSettings("beta", "Recording", UserAgent, 30, TimeSpan.FromHours(12), null), fetched[1]);
    }

    [Fact]
    public void RegistryGivesTheFixtureSourceTheConfiguredUserAgentRateLimitCadenceAndDirectory()
    {
        using var services = IngestionServices.Build(
            new Dictionary<string, string?>
            {
                ["UserAgent"] = UserAgent,
                ["Sources:fixture:Enabled"] = "true",
                ["Sources:fixture:Kind"] = "Fixture",
                ["Sources:fixture:RateLimit"] = "7",
                ["Sources:fixture:Cadence"] = "08:00:00",
                ["Sources:fixture:Directory"] = "/data/fixtures",
            },
            new InMemoryRawOfferStore());

        var source = Assert.Single(services.GetRequiredService<OfferSourceRegistry>().CreateEnabledSources());

        var fixture = Assert.IsType<FixtureOfferSource>(source);
        Assert.Equal(new OfferSourceSettings("fixture", "Fixture", UserAgent, 7, TimeSpan.FromHours(8), "/data/fixtures"), fixture.Settings);
    }

    [Fact]
    public async Task MalformedFixtureFilesAreSkippedCountedAsFailedAndLoggedByNameWithoutContent()
    {
        using var directory = new TempDirectory().WithSyntheticFixtures();
        var marker = $"secret-marker-{Guid.NewGuid():N}";
        var malformed = new Dictionary<string, string>
        {
            ["bad-json.json"] = $"{{ \"externalId\": \"{marker}-a\", \"url\": ",
            ["no-external-id.json"] = $"{{ \"url\": \"https://example.test/x\", \"content\": \"{marker}-b\" }}",
            ["no-url.json"] = $"{{ \"externalId\": \"{marker}-c\", \"content\": \"{marker}-c\" }}",
            ["no-content.json"] = $"{{ \"externalId\": \"{marker}-d\", \"url\": \"https://example.test/{marker}\" }}",
        };
        foreach (var (name, content) in malformed)
        {
            directory.Write(name, content);
        }

        var store = new InMemoryRawOfferStore();
        var logs = new CollectingLoggerProvider();
        using var services = IngestionServices.Build(FixtureSettings(directory.Path), store, logs);

        var summary = await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(["synthetic-001", "synthetic-002", "synthetic-003"], store.Rows.Select(r => r.ExternalId).Order(StringComparer.Ordinal));
        Assert.Equal(new SourceRunSummary("fixture", 3, 0, 0, 4, SourceFailed: false), Assert.Single(summary.Sources));
        var warnings = logs.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        Assert.Equal(4, warnings.Count);
        foreach (var name in malformed.Keys)
        {
            var warning = Assert.Single(warnings, w => w.Message.Contains(name, StringComparison.Ordinal));
            Assert.All(warning.AllText(), text => Assert.DoesNotContain(marker, text, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task ThrowingSourceIsMarkedFailedAndLoggedWhileTheHealthySourceIsStillIngested()
    {
        using var healthy = new TempDirectory().WithSyntheticFixtures();
        var missing = Path.Combine(Path.GetTempPath(), $"jobradar-missing-{Guid.NewGuid():N}");
        var store = new InMemoryRawOfferStore();
        var logs = new CollectingLoggerProvider();
        using var services = IngestionServices.Build(
            new Dictionary<string, string?>
            {
                ["UserAgent"] = UserAgent,
                ["Sources:broken:Enabled"] = "true",
                ["Sources:broken:Kind"] = "Fixture",
                ["Sources:broken:Directory"] = missing,
                ["Sources:healthy:Enabled"] = "true",
                ["Sources:healthy:Kind"] = "Fixture",
                ["Sources:healthy:Directory"] = healthy.Path,
            },
            store,
            logs);

        var summary = await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(3, store.Rows.Count(r => r.Source == "healthy"));
        Assert.DoesNotContain(store.Rows, r => r.Source == "broken");
        Assert.Equal(new SourceRunSummary("broken", 0, 0, 0, 0, SourceFailed: true), summary.Sources.Single(s => s.Source == "broken"));
        Assert.Equal(new SourceRunSummary("healthy", 3, 0, 0, 0, SourceFailed: false), summary.Sources.Single(s => s.Source == "healthy"));
        var error = Assert.Single(logs.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains("broken", error.Message, StringComparison.Ordinal);
    }

    private static Dictionary<string, string?> FixtureSettings(string directory) => new()
    {
        ["UserAgent"] = UserAgent,
        ["Sources:fixture:Enabled"] = "true",
        ["Sources:fixture:Kind"] = "Fixture",
        ["Sources:fixture:Directory"] = directory,
    };
}
