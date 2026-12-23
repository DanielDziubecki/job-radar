using System.Text.Json;
using JobRadar.Core.Ingestion;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobRadar.Worker.Tests.Ingestion;

public sealed class IngestionJobTests
{
    private const string UserAgent = "JobRadarTest/1.0 (+https://example.test/bot)";

    [Fact]
    public async Task NoFluffJobsArchivesAnOverlongIdUnderTheSameBoundedKeyOnRepeatedRuns()
    {
        var upstreamId = new string('a', 201);
        var offerUrl = "https://jobs.example.test/offer/" + new string('b', 210);
        var response = $$"""{"totalCount":1,"postings":[{"id":"{{upstreamId}}","url":"{{offerUrl}}"}]}""";
        var fetcher = new FakeNoFluffJobsFetcher(uri => uri.Query == "?page=1"
            ? Task.FromResult(response)
            : throw new InvalidOperationException("Unexpected search page."));
        var store = new InMemoryRawOfferStore();
        using var services = IngestionServices.Build(NoFluffJobsSettings(), store, fetcher, guard: IngestionServices.ClosedGuard());
        var job = services.GetRequiredService<IIngestionJob>();

        var first = await job.RunAsync(CancellationToken.None);
        var firstRow = Assert.Single(store.Rows);
        var second = await job.RunAsync(CancellationToken.None);
        var secondRow = Assert.Single(store.Rows);

        Assert.Equal(new SourceRunSummary("nofluffjobs", 1, 0, 0, 0, SourceFailed: false), Assert.Single(first.Sources));
        Assert.Equal(new SourceRunSummary("nofluffjobs", 0, 0, 1, 0, SourceFailed: false), Assert.Single(second.Sources));
        Assert.Equal("nfj-a92efd82109373e58f9a2056dee01e807e216ce6075f7051207c0a9f7d666e50", firstRow.ExternalId);
        Assert.Equal(("nofluffjobs", firstRow.ExternalId), (secondRow.Source, secondRow.ExternalId));
        using var payload = JsonDocument.Parse(secondRow.Payload);
        Assert.Equal(offerUrl, payload.RootElement.GetProperty("url").GetString());
        Assert.Equal(2, fetcher.Requests.Count);
    }

    [Fact]
    public async Task NoFluffJobsCountsAMalformedPostingAsFailedAndArchivesItsNeighbors()
    {
        var fetcher = new FakeNoFluffJobsFetcher(uri => Task.FromResult(uri.Query switch
        {
            "?page=1" => """
                {"totalCount":3,"postings":[
                    {"id":"first","url":"first-offer"},
                    {"id":"synthetic-private-marker"},
                    {"id":"last","url":"last-offer"}
                ]}
                """,
            "?page=2" => """{"totalCount":3,"postings":[]}""",
            _ => throw new InvalidOperationException("Unexpected search page."),
        }));
        var store = new InMemoryRawOfferStore();
        var logs = new CollectingLoggerProvider();
        using var services = IngestionServices.Build(NoFluffJobsSettings(), store, fetcher, logs);

        var summary = await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(new SourceRunSummary("nofluffjobs", 2, 0, 0, 1, SourceFailed: false), Assert.Single(summary.Sources));
        Assert.Equal(["first", "last"], store.Rows.Select(row => row.ExternalId).Order(StringComparer.Ordinal));
        var warning = Assert.Single(logs.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Equal("Ingestion source nofluffjobs skipped entry entry 2: missing_url", warning.Message);
        Assert.All(warning.AllText(), text => Assert.DoesNotContain("synthetic-private-marker", text, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoFluffJobsResponseFailureDoesNotPreventTheNextSourceFromRunning(bool httpFailure)
    {
        var fetcher = new FakeNoFluffJobsFetcher(_ => httpFailure
            ? Task.FromException<string>(new SourceFetchFailedException(SourceFetchFailedException.Reasons.HttpStatus, 503))
            : Task.FromResult("""{"totalCount":1,"postings":{}}"""));
        using var directory = new TempDirectory().WithSyntheticFixtures();
        var settings = NoFluffJobsSettings();
        settings["Sources:other:Enabled"] = "true";
        settings["Sources:other:Kind"] = "Fixture";
        settings["Sources:other:Directory"] = directory.Path;
        var store = new InMemoryRawOfferStore();
        using var services = IngestionServices.Build(settings, store, fetcher);

        var summary = await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(
            [new SourceRunSummary("nofluffjobs", 0, 0, 0, 0, SourceFailed: true), new SourceRunSummary("other", 3, 0, 0, 0, SourceFailed: false)],
            summary.Sources);
        Assert.Equal(3, store.Rows.Count);
        Assert.All(store.Rows, row => Assert.Equal("other", row.Source));
    }

    private static Dictionary<string, string?> NoFluffJobsSettings() => new()
    {
        ["UserAgent"] = UserAgent,
        ["Sources:nofluffjobs:Enabled"] = "true",
        ["Sources:nofluffjobs:Kind"] = "NoFluffJobs",
    };

    [Fact]
    public async Task DisabledSourceIsNeverAskedForOffersAndNothingIsStoredForIt()
    {
        var store = new InMemoryRawOfferStore();
        var recording = new RecordingSourceFactory("Recording", s => [new SourceOffer($"{s.Name}-1", $"{{\"from\":\"{s.Name}\"}}")]);
        using var services = IngestionServices.BuildUnvalidated(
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
        using var services = IngestionServices.BuildUnvalidated(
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
    public void RegistryCreatesOnlyTheEnabledJustJoinItSourceWithItsConfiguredSettings()
    {
        using var services = IngestionServices.Build(
            new Dictionary<string, string?>
            {
                ["UserAgent"] = UserAgent,
                ["Sources:on:Enabled"] = "true",
                ["Sources:on:Kind"] = "JustJoinIt",
                ["Sources:on:RateLimit"] = "5",
                ["Sources:on:Cadence"] = "06:00:00",
                ["Sources:on:Technologies"] = "net,python",
                ["Sources:on:Cities"] = "Warszawa",
                ["Sources:off:Enabled"] = "false",
                ["Sources:off:Kind"] = "JustJoinIt",
            },
            new InMemoryRawOfferStore());

        var configured = Assert.Single(services.GetRequiredService<OfferSourceRegistry>().GetEnabledSources());
        var source = Assert.IsType<JustJoinItOfferSource>(configured.Create());

        Assert.Equal(
            new OfferSourceSettings("on", "JustJoinIt", UserAgent, 5, TimeSpan.FromHours(6), null, Technologies: "net,python", Cities: "Warszawa"),
            source.Settings);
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

        var configured = Assert.Single(services.GetRequiredService<OfferSourceRegistry>().GetEnabledSources());
        Assert.Equal("fixture", configured.Name);
        var source = configured.Create();

        var fixture = Assert.IsType<FixtureOfferSource>(source);
        Assert.Equal(new OfferSourceSettings("fixture", "Fixture", UserAgent, 7, TimeSpan.FromHours(8), "/data/fixtures"), fixture.Settings);
    }

    [Fact]
    public async Task ASourceConfiguredWithAddressAndFilterReceivesBothVerbatimWhileOthersGetNull()
    {
        var recording = new RecordingSourceFactory("Recording", _ => []);
        const string address = "https://feeds.example.test/jobs.xml?lang=pl&q=.NET AI";
        const string filter = "  category=backend; seniority=senior  ";
        using var services = IngestionServices.BuildUnvalidated(
            new Dictionary<string, string?>
            {
                ["UserAgent"] = UserAgent,
                ["Sources:feed:Enabled"] = "true",
                ["Sources:feed:Kind"] = "Recording",
                ["Sources:feed:Address"] = address,
                ["Sources:feed:Filter"] = filter,
                ["Sources:plain:Enabled"] = "true",
                ["Sources:plain:Kind"] = "Recording",
            },
            new InMemoryRawOfferStore(),
            factories: recording);

        await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        var created = recording.Created.ToDictionary(s => s.Name, StringComparer.Ordinal);
        Assert.Equal(address, created["feed"].Address);
        Assert.Equal(filter, created["feed"].Filter);
        Assert.Null(created["plain"].Address);
        Assert.Null(created["plain"].Filter);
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
    public async Task AFixtureSourceWhoseFolderIsMissingIsSkippedWithoutFailingWhileTheHealthySourceIsStillIngested()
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
        Assert.Equal(new SourceRunSummary("broken", 0, 0, 0, 0, SourceFailed: false, SkipReason: FixtureOfferSource.FolderMissingReason), summary.Sources.Single(s => s.Source == "broken"));
        Assert.Equal(new SourceRunSummary("healthy", 3, 0, 0, 0, SourceFailed: false), summary.Sources.Single(s => s.Source == "healthy"));
        Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Error);
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Information
            && e.Message.Contains("broken", StringComparison.Ordinal)
            && e.Message.Contains(FixtureOfferSource.FolderMissingReason, StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithTheGuardClosedAFixtureSourceWithAnExistingFolderIsSkippedAndStoresNothing()
    {
        using var directory = new TempDirectory().WithSyntheticFixtures();
        var store = new InMemoryRawOfferStore();
        using var services = IngestionServices.Build(FixtureSettings(directory.Path), store, guard: IngestionServices.ClosedGuard());

        var summary = await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        Assert.Empty(store.Rows);
        Assert.Equal(new SourceRunSummary("fixture", 0, 0, 0, 0, SourceFailed: false, SkipReason: FixtureOfferSource.GuardClosedReason), Assert.Single(summary.Sources));
        Assert.Equal(FixtureOfferSource.GuardClosedReason, summary.Fixture);
    }

    [Fact]
    public async Task TheRunReportsTheFixtureOutcomeOffWithoutAnEnabledFixtureSourceAndIngestedWhenOneRan()
    {
        using var directory = new TempDirectory().WithSyntheticFixtures();
        using var off = IngestionServices.Build(new Dictionary<string, string?> { ["UserAgent"] = UserAgent }, new InMemoryRawOfferStore());
        using var on = IngestionServices.Build(FixtureSettings(directory.Path), new InMemoryRawOfferStore());

        var offSummary = await off.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);
        var onSummary = await on.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(IngestionRunSummary.FixtureOff, offSummary.Fixture);
        Assert.Equal(IngestionRunSummary.FixtureIngested, onSummary.Fixture);
    }

    [Fact]
    public async Task SourceWhoseFactoryThrowsIsMarkedFailedAndLoggedWhileTheNextSourceIsStillIngested()
    {
        var store = new InMemoryRawOfferStore();
        var logs = new CollectingLoggerProvider();
        var recording = new RecordingSourceFactory("Recording", s => [new SourceOffer($"{s.Name}-1", $"{{\"from\":\"{s.Name}\"}}")]);
        using var services = IngestionServices.BuildUnvalidated(
            new Dictionary<string, string?>
            {
                ["UserAgent"] = UserAgent,
                ["Sources:alpha-broken:Enabled"] = "true",
                ["Sources:alpha-broken:Kind"] = "Throwing",
                ["Sources:beta-healthy:Enabled"] = "true",
                ["Sources:beta-healthy:Kind"] = "Recording",
            },
            store,
            logs,
            null,
            new ThrowingSourceFactory("Throwing"),
            recording);

        var summary = await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(new SourceRunSummary("alpha-broken", 0, 0, 0, 0, SourceFailed: true), summary.Sources.Single(s => s.Source == "alpha-broken"));
        Assert.Equal(new SourceRunSummary("beta-healthy", 1, 0, 0, 0, SourceFailed: false), summary.Sources.Single(s => s.Source == "beta-healthy"));
        var row = Assert.Single(store.Rows);
        Assert.Equal(("beta-healthy", "beta-healthy-1"), (row.Source, row.ExternalId));
        var error = Assert.Single(logs.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains("alpha-broken", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("fetch")]
    [InlineData("json")]
    [InlineData("shape")]
    public async Task JustJoinItPageFailureKeepsPartialCountsAndDoesNotStopTheNextSource(string failure)
    {
        using var directory = new TempDirectory();
        directory.Write("offer.json", """{"externalId":"fixture-offer","url":"https://example.test/offer","content":"Synthetic offer"}""");
        using var fetcher = new RecordingPublicSourceFetcher(uri => uri.Query == "?page=1&pageSize=100"
            ? """{"data":[{"slug":"board-offer"},{"title":"board-content-marker"}],"meta":{"page":1,"pageSize":100,"totalPages":2}}"""
            : failure switch
            {
                "fetch" => throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.Transport),
                "json" => "board-content-marker is not JSON",
                _ => """{"data":[{"slug":"board-content-marker"}],"meta":{"totalPages":2}}""",
            });
        var store = new InMemoryRawOfferStore();
        var logs = new CollectingLoggerProvider();
        using var services = IngestionServices.BuildUnvalidated(
            new Dictionary<string, string?>
            {
                ["UserAgent"] = UserAgent,
                ["Sources:board:Enabled"] = "true",
                ["Sources:board:Kind"] = "JustJoinIt",
                ["Sources:fixture:Enabled"] = "true",
                ["Sources:fixture:Kind"] = "Fixture",
                ["Sources:fixture:Directory"] = directory.Path,
            },
            store,
            logs,
            factories: new JustJoinItOfferSourceFactory(_ => fetcher));

        var summary = await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(new SourceRunSummary("board", 1, 0, 0, 1, SourceFailed: true), summary.Sources.Single(s => s.Source == "board"));
        Assert.Equal(new SourceRunSummary("fixture", 1, 0, 0, 0, SourceFailed: false), summary.Sources.Single(s => s.Source == "fixture"));
        Assert.Equal([("board", "board-offer"), ("fixture", "fixture-offer")],
            store.Rows.OrderBy(row => row.Source, StringComparer.Ordinal).Select(row => (row.Source, row.ExternalId)));
        var warning = Assert.Single(logs.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Equal("Ingestion source board skipped entry entry-2: invalid_slug", warning.Message);
        var error = Assert.Single(logs.Entries, entry => entry.Level == LogLevel.Error);
        var type = failure == "fetch" ? nameof(SourceFetchFailedException) : nameof(InvalidDataException);
        Assert.Equal($"Ingestion source board failed ({type})", error.Message);
        Assert.Null(error.Exception);
        Assert.All(logs.Entries.SelectMany(entry => entry.AllText()), text => Assert.DoesNotContain("board-content-marker", text, StringComparison.Ordinal));
        Assert.Equal(["https://justjoin.it/api/offers/search?page=1&pageSize=100", "https://justjoin.it/api/offers/search?page=2&pageSize=100"],
            fetcher.Requests.Select(uri => uri.AbsoluteUri));
    }

    [Fact]
    public async Task FixtureFileWithAnExternalIdLongerThanTheStorageLimitIsCountedFailedAndLaterFilesAreStillStored()
    {
        using var directory = new TempDirectory().WithSyntheticFixtures();
        var tooLong = new string('x', 201);
        directory.Write("000-long-id.json", $$"""{ "externalId": "{{tooLong}}", "url": "https://example.test/long", "content": "Made-up offer with an over-long id." }""");
        var store = new InMemoryRawOfferStore();
        var logs = new CollectingLoggerProvider();
        using var services = IngestionServices.Build(FixtureSettings(directory.Path), store, logs);

        var summary = await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(new SourceRunSummary("fixture", 3, 0, 0, 1, SourceFailed: false), Assert.Single(summary.Sources));
        Assert.Equal(["synthetic-001", "synthetic-002", "synthetic-003"], store.Rows.Select(r => r.ExternalId).Order(StringComparer.Ordinal));
        var warning = Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("000-long-id.json", warning.Message, StringComparison.Ordinal);
        Assert.All(warning.AllText(), text => Assert.DoesNotContain(tooLong, text, StringComparison.Ordinal));
    }

    [Fact]
    public async Task FixtureFileWithAnExternalIdAtTheStorageLimitIsStored()
    {
        using var directory = new TempDirectory();
        var longest = new string('y', 200);
        directory.Write("only.json", $$"""{ "externalId": "{{longest}}", "url": "https://example.test/longest", "content": "Made-up offer with the longest allowed id." }""");
        var store = new InMemoryRawOfferStore();
        using var services = IngestionServices.Build(FixtureSettings(directory.Path), store);

        var summary = await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(new SourceRunSummary("fixture", 1, 0, 0, 0, SourceFailed: false), Assert.Single(summary.Sources));
        Assert.Equal(longest, Assert.Single(store.Rows).ExternalId);
    }

    public static TheoryData<string, string> UndecodableOrUnstorableFixtures => new()
    {
        { "000-lone-surrogate-id.json", """{ "externalId": "MARKER-\ud800", "url": "https://example.test/a", "content": "MARKER made-up offer" }""" },
        { "000-lone-surrogate-url.json", """{ "externalId": "MARKER-b", "url": "https://example.test/\udc00", "content": "MARKER made-up offer" }""" },
        { "000-lone-surrogate-content.json", """{ "externalId": "MARKER-c", "url": "https://example.test/c", "content": "MARKER \ud800 made-up offer" }""" },
        { "000-nul-in-id.json", """{ "externalId": "MARKER-\u0000-d", "url": "https://example.test/d", "content": "MARKER made-up offer" }""" },
    };

    [Theory]
    [MemberData(nameof(UndecodableOrUnstorableFixtures))]
    public async Task FixtureFileWithAnUndecodableOrUnstorableFieldIsCountedFailedAndLaterFilesAreStillStored(string fileName, string template)
    {
        using var directory = new TempDirectory().WithSyntheticFixtures();
        var marker = $"secret-marker-{Guid.NewGuid():N}";
        directory.Write(fileName, template.Replace("MARKER", marker, StringComparison.Ordinal));
        var store = new InMemoryRawOfferStore();
        var logs = new CollectingLoggerProvider();
        using var services = IngestionServices.Build(FixtureSettings(directory.Path), store, logs);

        var summary = await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(new SourceRunSummary("fixture", 3, 0, 0, 1, SourceFailed: false), Assert.Single(summary.Sources));
        Assert.Equal(["synthetic-001", "synthetic-002", "synthetic-003"], store.Rows.Select(r => r.ExternalId).Order(StringComparer.Ordinal));
        var warning = Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains(fileName, warning.Message, StringComparison.Ordinal);
        Assert.All(warning.AllText(), text => Assert.DoesNotContain(marker, text, StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task FixtureFileThatCannotBeReadIsCountedFailedAndLaterFilesAreStillStored()
    {
        using var directory = new TempDirectory().WithSyntheticFixtures();
        // Listed by the directory scan, but reading it fails: a link to a file that no longer exists.
        File.CreateSymbolicLink(Path.Combine(directory.Path, "000-vanished.json"), Path.Combine(directory.Path, $"gone-{Guid.NewGuid():N}.json"));
        var store = new InMemoryRawOfferStore();
        var logs = new CollectingLoggerProvider();
        using var services = IngestionServices.Build(FixtureSettings(directory.Path), store, logs);

        var summary = await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(new SourceRunSummary("fixture", 3, 0, 0, 1, SourceFailed: false), Assert.Single(summary.Sources));
        Assert.Equal(["synthetic-001", "synthetic-002", "synthetic-003"], store.Rows.Select(r => r.ExternalId).Order(StringComparer.Ordinal));
        var warning = Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("000-vanished.json", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(logs.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task AnRssEntryWithAnOverlongIdIsStoredUnderABoundedStableKeyAndIsUnchangedOnTheNextRun()
    {
        var longLink = "https://jobs.example.test/offers/" + new string('a', 250);
        var fetcher = new FakeFeedFetcher(() => Task.FromResult($"""
            <rss version="2.0"><channel><item><link>{longLink}</link><title>Long</title></item></channel></rss>
            """));
        var store = new InMemoryRawOfferStore();
        using var services = IngestionServices.BuildUnvalidated(
            RssSettings("feed"), store, factories: new RssOfferSourceFactory(fetcher.FetchAsync));
        var job = services.GetRequiredService<IIngestionJob>();

        var first = await job.RunAsync(CancellationToken.None);
        var second = await job.RunAsync(CancellationToken.None);

        Assert.Equal(new SourceRunSummary("feed", 1, 0, 0, 0, SourceFailed: false), Assert.Single(first.Sources));
        Assert.Equal(new SourceRunSummary("feed", 0, 0, 1, 0, SourceFailed: false), Assert.Single(second.Sources));
        var row = Assert.Single(store.Rows);
        Assert.True(row.ExternalId.Length <= 200, $"external id has {row.ExternalId.Length} characters");
        using var payload = System.Text.Json.JsonDocument.Parse(row.Payload);
        Assert.Equal(longLink, payload.RootElement.GetProperty("url").GetString());
    }

    [Theory]
    [InlineData(null, nameof(SourceFetchFailedException))]
    [InlineData("not xml at all: {0}", nameof(System.Xml.XmlException))]
    [InlineData("<html><body>not a feed: {0}</body></html>", nameof(System.Xml.XmlException))]
    public async Task AnUnreadableOrInvalidFeedFailsOnlyItsSourceAndLogsTheExceptionTypeOnly(string? body, string expectedExceptionType)
    {
        const string marker = "feed-body-marker";
        var fetcher = new FakeFeedFetcher(() => body is null
            ? Task.FromException<string>(new SourceFetchFailedException(SourceFetchFailedException.Reasons.Transport))
            : Task.FromResult(body.Replace("{0}", marker, StringComparison.Ordinal)));
        var store = new InMemoryRawOfferStore();
        var logs = new CollectingLoggerProvider();
        var recording = new RecordingSourceFactory("Recording", s => [new SourceOffer($"{s.Name}-1", $"{{\"from\":\"{s.Name}\"}}")]);
        var settings = RssSettings("alpha-feed");
        settings["Sources:beta-healthy:Enabled"] = "true";
        settings["Sources:beta-healthy:Kind"] = "Recording";
        using var services = IngestionServices.BuildUnvalidated(
            settings, store, logs, null, new RssOfferSourceFactory(fetcher.FetchAsync), recording);

        var summary = await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        Assert.True(summary.Sources.Single(s => s.Source == "alpha-feed").SourceFailed);
        Assert.Equal(new SourceRunSummary("beta-healthy", 1, 0, 0, 0, SourceFailed: false), summary.Sources.Single(s => s.Source == "beta-healthy"));
        Assert.Equal("beta-healthy", Assert.Single(store.Rows).Source);
        var error = Assert.Single(logs.Entries, e => e.Level == LogLevel.Error);
        Assert.Equal(expectedExceptionType, error.State.Single(p => p.Key == "ExceptionType").Value);
        Assert.Equal($"Ingestion source alpha-feed failed ({expectedExceptionType})", error.Message);
        Assert.Null(error.Exception);
        Assert.DoesNotContain(logs.Entries.SelectMany(e => e.AllText()), text => text.Contains(marker, StringComparison.Ordinal));
    }

    private const string StartedTemplate = "Ingestion source {Source} fetch started";
    private const string ReadTemplate = "Ingestion source {Source} read {Entries} entries, {Parsed} parsed";
    private const string SavedTemplate = "Ingestion source {Source} saved: {New} new, {Updated} updated, {Unchanged} unchanged, {Failed} failed in {DurationMs} ms";

    [Fact]
    public async Task AHealthySourceLogsFetchStartedThenEntriesReadAndParsedThenSavedCountsWithDuration()
    {
        using var directory = new TempDirectory().WithSyntheticFixtures();
        directory.Write("bad-json.json", "{ \"externalId\": ");
        var store = new InMemoryRawOfferStore();
        var logs = new CollectingLoggerProvider();
        using var services = IngestionServices.Build(FixtureSettings(directory.Path), store, logs);

        var summary = await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(new SourceRunSummary("fixture", 3, 0, 0, 1, SourceFailed: false), Assert.Single(summary.Sources));
        var progress = IngestionLogs(logs).Where(e => e.Level == LogLevel.Information).ToList();
        Assert.Equal([StartedTemplate, ReadTemplate, SavedTemplate], progress.Select(e => e.Template));
        Assert.All(progress, e => Assert.Equal("fixture", State(e, "Source")));
        Assert.Equal((4, 3), ((int)State(progress[1], "Entries")!, (int)State(progress[1], "Parsed")!));
        var saved = progress[2];
        Assert.Equal((3, 0, 0, 1), ((int)State(saved, "New")!, (int)State(saved, "Updated")!, (int)State(saved, "Unchanged")!, (int)State(saved, "Failed")!));
        Assert.True((double)State(saved, "DurationMs")! >= 0);
        Assert.All(progress, e => Assert.Null(e.Exception));
    }

    [Fact]
    public async Task AFailingSourceLogsItsReasonAfterFetchStartedThenSavedWithoutEntriesReadAndTheNextSourceStillStarts()
    {
        var logs = new CollectingLoggerProvider();
        var recording = new RecordingSourceFactory("Recording", s => [new SourceOffer($"{s.Name}-1", $"{{\"from\":\"{s.Name}\"}}")]);
        using var services = IngestionServices.BuildUnvalidated(
            new Dictionary<string, string?>
            {
                ["UserAgent"] = UserAgent,
                ["Sources:alpha-broken:Enabled"] = "true",
                ["Sources:alpha-broken:Kind"] = "Throwing",
                ["Sources:beta-healthy:Enabled"] = "true",
                ["Sources:beta-healthy:Kind"] = "Recording",
            },
            new InMemoryRawOfferStore(),
            logs,
            null,
            new ThrowingSourceFactory("Throwing"),
            recording);

        var summary = await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(new SourceRunSummary("alpha-broken", 0, 0, 0, 0, SourceFailed: true), summary.Sources.Single(s => s.Source == "alpha-broken"));
        Assert.Equal(
            [
                ("alpha-broken", StartedTemplate),
                ("alpha-broken", "Ingestion source {Source} failed ({ExceptionType})"),
                ("alpha-broken", SavedTemplate),
                ("beta-healthy", StartedTemplate),
                ("beta-healthy", ReadTemplate),
                ("beta-healthy", SavedTemplate),
            ],
            IngestionLogs(logs).Select(e => ((string?)State(e, "Source"), e.Template)));
        var failed = IngestionLogs(logs).Single(e => e.Level == LogLevel.Error);
        Assert.Equal(nameof(InvalidOperationException), State(failed, "ExceptionType"));
    }

    [Fact]
    public async Task ASkippedSourceLogsFetchStartedThenItsSkipReasonAtInformation()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"jobradar-missing-{Guid.NewGuid():N}");
        var logs = new CollectingLoggerProvider();
        using var services = IngestionServices.Build(FixtureSettings(missing), new InMemoryRawOfferStore(), logs);

        var summary = await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(new SourceRunSummary("fixture", 0, 0, 0, 0, SourceFailed: false, SkipReason: FixtureOfferSource.FolderMissingReason), Assert.Single(summary.Sources));
        var entries = IngestionLogs(logs);
        Assert.Equal([StartedTemplate, "Ingestion source {Source} skipped: {SkipReason}"], entries.Select(e => e.Template));
        Assert.All(entries, e => Assert.Equal(LogLevel.Information, e.Level));
        Assert.Equal(FixtureOfferSource.FolderMissingReason, State(entries[1], "SkipReason"));
    }

    private static List<CapturedLogEntry> IngestionLogs(CollectingLoggerProvider logs) =>
        logs.Entries.Where(e => e.Category == typeof(IngestionJob).FullName).ToList();

    private static object? State(CapturedLogEntry e, string key) => e.State.Single(p => p.Key == key).Value;

    private static Dictionary<string, string?> RssSettings(string name) => new()
    {
        ["UserAgent"] = UserAgent,
        [$"Sources:{name}:Enabled"] = "true",
        [$"Sources:{name}:Kind"] = "Rss",
        [$"Sources:{name}:Url"] = "https://feeds.example.test/jobs.xml",
    };

    private static Dictionary<string, string?> FixtureSettings(string directory) => new()
    {
        ["UserAgent"] = UserAgent,
        ["Sources:fixture:Enabled"] = "true",
        ["Sources:fixture:Kind"] = "Fixture",
        ["Sources:fixture:Directory"] = directory,
    };
}
