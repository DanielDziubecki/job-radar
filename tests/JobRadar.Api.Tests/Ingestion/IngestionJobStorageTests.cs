using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Criteria;
using JobRadar.Core.Extraction;
using JobRadar.Core.Ingestion;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Api.Tests.Ingestion;

public sealed class IngestionJobStorageTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>, IDisposable
{
    private const string SourceName = "fixture";
    private readonly string _directory = CreateTempDirectory();

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunningTheJobTwiceStoresEachOfferOnceAndAChangedOfferIsRecordedAsAnUpdate()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var fixtures = CopySyntheticFixtures();
        var n = fixtures.Count;
        await using var services = BuildServices(connectionString, new CollectingLoggerProvider());
        var job = services.GetRequiredService<IIngestionJob>();

        // Run 1: every offer is new.
        var first = await job.RunAsync(CancellationToken.None);
        Assert.Equal(new SourceRunSummary(SourceName, n, 0, 0, 0, SourceFailed: false), Assert.Single(first.Sources));
        var afterFirst = await RowsAsync(connectionString);
        Assert.Equal(n, afterFirst.Count);
        foreach (var (externalId, path) in fixtures)
        {
            var row = afterFirst[externalId];
            var content = await File.ReadAllTextAsync(path);
            Assert.Equal(SourceName, row.Source);
            Assert.Equal(content, row.Payload);
            Assert.Equal(Sha256Hex(content), row.ContentHash);
        }

        // Run 2: same files, nothing changes.
        var second = await job.RunAsync(CancellationToken.None);
        Assert.Equal(new SourceRunSummary(SourceName, 0, 0, n, 0, SourceFailed: false), Assert.Single(second.Sources));
        var afterSecond = await RowsAsync(connectionString);
        Assert.Equal(n, afterSecond.Count);
        foreach (var (externalId, row) in afterFirst)
        {
            Assert.Equal(Snapshot(row), Snapshot(afterSecond[externalId]));
        }

        // Run 3: one file's content changes, same external id.
        var (changedId, changedPath) = fixtures.First();
        var changedContent = $$"""{ "externalId": "{{changedId}}", "url": "https://example.test/offers/{{changedId}}", "content": "Made-up offer for tests, now with a changed salary." }""";
        await File.WriteAllTextAsync(changedPath, changedContent);

        var third = await job.RunAsync(CancellationToken.None);
        Assert.Equal(new SourceRunSummary(SourceName, 0, 1, n - 1, 0, SourceFailed: false), Assert.Single(third.Sources));
        var afterThird = await RowsAsync(connectionString);
        Assert.Equal(n, afterThird.Count);
        var changed = afterThird[changedId];
        Assert.Equal(afterFirst[changedId].Id, changed.Id);
        Assert.Equal(changedContent, changed.Payload);
        Assert.Equal(Sha256Hex(changedContent), changed.ContentHash);
        foreach (var (externalId, row) in afterFirst.Where(p => p.Key != changedId))
        {
            Assert.Equal(Snapshot(row), Snapshot(afterThird[externalId]));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TwoFilesWithTheSameExternalIdInOneRunKeepTheFirstInOrdinalNameOrderAndCountTheSecondAsFailed()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        var others = CopySyntheticFixtures();
        var marker = $"second-file-marker-{Guid.NewGuid():N}";
        var firstContent = """{ "externalId": "dup-1", "url": "https://example.test/offers/dup-1", "content": "Made-up offer, first file." }""";
        var secondContent = $$"""{ "externalId": "dup-1", "url": "https://example.test/offers/dup-1", "content": "{{marker}}" }""";
        await File.WriteAllTextAsync(Path.Combine(_directory, "Dup-B.json"), firstContent);
        await File.WriteAllTextAsync(Path.Combine(_directory, "dup-a.json"), secondContent);
        var logs = new CollectingLoggerProvider();
        await using var services = BuildServices(connectionString, logs);

        var summary = await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        // Ordinal order puts "Dup-B.json" ('D' = 0x44) before "dup-a.json" ('d' = 0x64).
        Assert.Equal(new SourceRunSummary(SourceName, others.Count + 1, 0, 0, 1, SourceFailed: false), Assert.Single(summary.Sources));
        var rows = await RowsAsync(connectionString);
        Assert.Equal(others.Count + 1, rows.Count);
        var kept = rows["dup-1"];
        Assert.Equal(firstContent, kept.Payload);
        Assert.Equal(Sha256Hex(firstContent), kept.ContentHash);
        var warning = Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("dup-a.json", warning.Message, StringComparison.Ordinal);
        Assert.All(warning.AllText(), text => Assert.DoesNotContain(marker, text, StringComparison.Ordinal));
    }

    // ---- #271: a detail-plan Board source on Postgres ----

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ABoardOfferIsMarkedThenUpgradedInPlaceAndADroppedOneKeepsItsListingCheckForExtraction()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        string boardKey;
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            boardKey = (await new OfferSourceStore(context).AddAsync("Synthetic board", OfferSource.BoardKind, "https://board.example.test/", null,
                new SourceCriteria([new SourceCriterion("c1", SourceCriterionKind.Contract, "B2B contract")]).ToJson(), BoardPlan, true, CancellationToken.None)).ArchiveKey;
        }

        var board = new PagedBoardFactory(["keep", "drop"]) { FailingPages = { "keep" } };
        var judge = new DroppingJudge("Engineer drop");
        await using var services = BuildBoardServices(connectionString, board, judge);
        var job = services.GetRequiredService<IIngestionJob>();

        // Run 1: the page of 'keep' fails; 'drop' is dropped on its listing and never opened.
        await job.RunAsync(includeManagedSources: true, CancellationToken.None);
        var first = await BoardRowsAsync(connectionString, boardKey);
        Assert.Equal(["keep"], board.PageRequests);
        Assert.NotNull(first["keep"].NotFullyReadSince);
        Assert.Contains("Listing snippet of keep", first["keep"].Payload, StringComparison.Ordinal);
        Assert.Null(first["drop"].NotFullyReadSince);
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var check = await context.OfferCriteriaChecks.AsNoTracking().SingleAsync(c => c.RawOfferId == first["drop"].Id);
            Assert.Equal((CriteriaCheckOutcome.Dropped, first["drop"].ContentHash), (check.Outcome, check.ContentHash));
        }

        // Run 2: the page answers; the row is upgraded in place and the marker cleared.
        board.FailingPages.Clear();
        var second = await job.RunAsync(includeManagedSources: true, CancellationToken.None);
        var upgraded = (await BoardRowsAsync(connectionString, boardKey))["keep"];
        Assert.Equal(first["keep"].Id, upgraded.Id);
        Assert.Null(upgraded.NotFullyReadSince);
        using (var payload = JsonDocument.Parse(upgraded.Payload))
        {
            Assert.Equal("Full page of keep", payload.RootElement.GetProperty("content").GetString());
        }

        Assert.Equal(Sha256Hex(upgraded.Payload), upgraded.ContentHash);
        Assert.Equal((0, 1, 1), (second.Sources[0].New, second.Sources[0].Updated, second.Sources[0].Unchanged));
        Assert.Equal(["keep", "keep"], board.PageRequests);

        // Extraction reuses the listing check of 'drop': Failed/criteria_failed with no further judge call.
        var judgedBefore = judge.CallsFor("Engineer drop");
        await services.GetRequiredService<IExtractionJob>().RunAsync(CancellationToken.None);
        Assert.Equal(1, judgedBefore);
        Assert.Equal(1, judge.CallsFor("Engineer drop"));
        await using (var context = PostgresContainerFixture.NewContext(connectionString))
        {
            var extraction = await context.OfferExtractions.AsNoTracking().SingleAsync(e => e.RawOfferId == first["drop"].Id);
            Assert.Equal((ExtractionStatus.Failed, OfferExtraction.CriteriaFailedReason), (extraction.Status, extraction.FailureReason));
        }
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private const string BoardPlan = """{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/api?page={page}","paging":{"start":1,"step":1,"maxPages":1},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[],"detail":{"urlTemplate":"https://board.example.test/offers/{id}","content":{"kind":"JsonPath","value":"$.description"}}}""";

    private static ServiceProvider BuildBoardServices(string connectionString, PagedBoardFactory board, ICriteriaJudge judge)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders());
        services.AddDbContext<OfferDbContext>(options => options.UseNpgsql(connectionString));
        services.AddScoped<IRawOfferStore, RawOfferStore>();
        services.AddScoped<OfferSourceStore>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(new IngestionOptions { UserAgent = "JobRadarTest/1.0 (+https://example.test/bot)" }));
        services.AddSingleton<IOfferSourceFactory>(board);
        services.AddSingleton<OfferSourceRegistry>();
        services.AddSingleton<IIngestionJob, IngestionJob>();
        services.AddSingleton(judge);
        services.AddKeyedSingleton<Microsoft.Extensions.AI.IChatClient>(JobRadar.Core.Llm.LlmSteps.Extraction, new FakeChatClient());
        services.AddJobRadarExtraction(new ConfigurationBuilder().Build());
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static async Task<Dictionary<string, RawOffer>> BoardRowsAsync(string connectionString, string boardKey)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        return await context.RawOffers.AsNoTracking().Where(r => r.Source == boardKey).ToDictionaryAsync(r => r.ExternalId, StringComparer.Ordinal);
    }

    /// <summary>A Board-like source with a detail part: a fixed listing with criteria, and one synthetic page per offer.</summary>
    private sealed class PagedBoardFactory(string[] ids) : IOfferSourceFactory
    {
        public string Kind => OfferSource.BoardKind;

        public List<string> PageRequests { get; } = [];

        public HashSet<string> FailingPages { get; } = [];

        public IOfferSource Create(OfferSourceSettings settings) => new Source(settings, this, ids);

        private sealed class Source(OfferSourceSettings settings, PagedBoardFactory owner, string[] ids) : IOfferSource, IOfferPageSource
        {
            public OfferSourceSettings Settings { get; } = settings;

            public bool HasDetailPart => true;

            public async IAsyncEnumerable<SourceItem> FetchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
            {
                foreach (var id in ids)
                {
                    await Task.Yield();
                    yield return SourceItem.Fetched(new SourceOffer(id, JsonSerializer.Serialize(new { externalId = id, url = $"https://board.example.test/o/{id}", title = $"Engineer {id}", content = $"Listing snippet of {id}" })));
                }
            }

            public Task<OfferPageResult> ReadPageAsync(SourceOffer offer, CancellationToken cancellationToken)
            {
                owner.PageRequests.Add(offer.ExternalId);
                return owner.FailingPages.Contains(offer.ExternalId)
                    ? throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.HttpStatus, 503)
                    : Task.FromResult(OfferPageResultFor($"Full page of {offer.ExternalId}"));
            }
        }
    }

    private static OfferPageResult OfferPageResultFor(string content) => OfferPageResult.Found(content);

    /// <summary>Answers 'fails' with high probability for offers containing <paramref name="marker"/>, 'meets' otherwise.</summary>
    private sealed class DroppingJudge(string marker) : ICriteriaJudge
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _texts = new();

        public int CallsFor(string text) => _texts.Count(t => t.Contains(text, StringComparison.Ordinal));

        public Task<CriteriaJudgment> JudgeAsync(string offerText, SourceCriteria criteria, CancellationToken cancellationToken)
        {
            _texts.Enqueue(offerText);
            var fails = offerText.Contains(marker, StringComparison.Ordinal);
            return Task.FromResult(new CriteriaJudgment(
                [.. criteria.Criteria.Select(c => new CriterionVerdict(c.Id, CriterionVerdictStatus.Answered,
                    fails ? CriterionAnswer.Fails : CriterionAnswer.Meets,
                    fails ? new CriterionProbabilities(0.01, 0.98, 0.01) : new CriterionProbabilities(0.98, 0.01, 0.01)))],
                0m,
                null));
        }
    }

    private ServiceProvider BuildServices(string connectionString, CollectingLoggerProvider logs)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        services.AddDbContext<OfferDbContext>(options => options.UseNpgsql(connectionString));
        services.AddScoped<IRawOfferStore, RawOfferStore>();
        services.AddSingleton(TimeProvider.System);
        var ingestion = new IngestionOptions { UserAgent = "JobRadarTest/1.0 (+https://example.test/bot)" };
        ingestion.Sources[SourceName] = new OfferSourceOptions { Enabled = true, Kind = FixtureOfferSource.KindName, Directory = _directory };
        services.AddSingleton(Options.Create(ingestion));
        // Fixture sources read only while the private-data guard is open: open it explicitly, as in opted-in staging.
        services.AddSingleton(new PrivateDataGuard(
            FixedEnvironmentVariables.Staging(),
            new ConfigurationBuilder().AddInMemoryCollection(PrivateDataTestSettings.Open()).Build(),
            new NamedHostEnvironment("Production")));
        services.AddSingleton<IOfferSourceFactory, FixtureOfferSourceFactory>();
        services.AddSingleton<OfferSourceRegistry>();
        services.AddSingleton<IIngestionJob, IngestionJob>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>Copies the synthetic fixtures into this test's directory; returns external id → copied path.</summary>
    private Dictionary<string, string> CopySyntheticFixtures()
    {
        var copied = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Ingestion", "Fixtures"), "*.json").Order(StringComparer.Ordinal))
        {
            var target = Path.Combine(_directory, Path.GetFileName(file));
            File.Copy(file, target);
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
            var externalId = document.RootElement.GetProperty("externalId").GetString();
            Assert.NotNull(externalId);
            copied.Add(externalId, target);
        }

        Assert.True(copied.Count >= 2, "expected at least two synthetic fixtures");
        return copied;
    }

    private static async Task<Dictionary<string, RawOffer>> RowsAsync(string connectionString)
    {
        await using var context = PostgresContainerFixture.NewContext(connectionString);
        var rows = await context.RawOffers.AsNoTracking().Where(r => r.Source == SourceName).ToListAsync();
        Assert.Equal(rows.Count, rows.Select(r => r.ExternalId).Distinct(StringComparer.Ordinal).Count());
        return rows.ToDictionary(r => r.ExternalId, StringComparer.Ordinal);
    }

    private static (long, string, string, DateTimeOffset, string, string) Snapshot(RawOffer row) =>
        (row.Id, row.Source, row.ExternalId, row.FetchedAt, row.Payload, row.ContentHash);

    private static string Sha256Hex(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"jobradar-ingestion-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }
}
