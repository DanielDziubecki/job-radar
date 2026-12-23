using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Criteria;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>The daily run opens each new Board offer's own page once, within a cap per run, and retries the rest (#271).</summary>
public sealed class BoardOfferPagesTests
{
    private const string UserAgent = "JobRadarTest/1.0 (+https://example.test/bot)";
    private const string SourceName = "board";
    private const string ListingUrl = "https://board.example.test/api?page=1";

    private const string DetailPlan = """{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/api?page={page}","paging":{"start":1,"step":1,"maxPages":1},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url","titlePath":"$.title","contentPath":"$.body"},"searchOptions":[],"detail":{"urlTemplate":"https://board.example.test/offers/{id}","content":{"kind":"JsonPath","value":"$.description"}}}""";

    private const string ListingOnlyPlan = """{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/api?page={page}","paging":{"start":1,"step":1,"maxPages":1},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url","titlePath":"$.title","contentPath":"$.body"},"searchOptions":[]}""";

    [Fact]
    public async Task ANewOffersPageIsOpenedOnceAndTheStoredRowHoldsItsFullContentFullyRead()
    {
        var board = new SyntheticBoard("a1");
        var store = new InMemoryRawOfferStore();
        using var services = Build(board, store);

        var summary = await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(["https://board.example.test/offers/a1"], board.PageRequests);
        var row = Assert.Single(store.Rows);
        using var payload = JsonDocument.Parse(row.Payload);
        Assert.Equal("Full page of a1: B2B 200 PLN/h", payload.RootElement.GetProperty("content").GetString());
        Assert.Equal("Engineer a1", payload.RootElement.GetProperty("title").GetString());
        Assert.Equal(Sha256Hex(row.Payload), row.ContentHash);
        Assert.Null(row.NotFullyReadSince);
        Assert.Equal(new SourceRunSummary(SourceName, 1, 0, 0, 0, SourceFailed: false), Assert.Single(summary.Sources));
    }

    [Fact]
    public async Task AKnownFullyReadOfferIsNotOpenedAgainAndItsRowIsUnchanged()
    {
        var board = new SyntheticBoard("a1");
        var store = new InMemoryRawOfferStore();
        using var services = Build(board, store);
        var job = services.GetRequiredService<IIngestionJob>();
        await job.RunAsync(CancellationToken.None);
        var before = Assert.Single(store.Rows);
        board.PageRequests.Clear();

        var summary = await job.RunAsync(CancellationToken.None);

        Assert.Empty(board.PageRequests);
        var after = Assert.Single(store.Rows);
        Assert.Equal((before.Payload, before.ContentHash, before.FetchedAt), (after.Payload, after.ContentHash, after.FetchedAt));
        Assert.Equal(new SourceRunSummary(SourceName, 0, 0, 1, 0, SourceFailed: false), Assert.Single(summary.Sources));
    }

    [Fact]
    public async Task AnOfferThatClearlyFailsTheFilterOnTheListingIsNotOpenedAndIsJudgedOnce()
    {
        var board = new SyntheticBoard("keep", "drop");
        var store = new InMemoryRawOfferStore();
        var judge = new CountingJudge(text => text.Contains("Engineer drop", StringComparison.Ordinal));
        using var services = Build(board, store, Criteria(), judge);
        var job = services.GetRequiredService<IIngestionJob>();

        await job.RunAsync(CancellationToken.None);
        await job.RunAsync(CancellationToken.None);

        Assert.Equal(["https://board.example.test/offers/keep"], board.PageRequests);
        var dropped = store.Rows.Single(r => r.ExternalId == "drop");
        Assert.Null(dropped.NotFullyReadSince);
        using (var payload = JsonDocument.Parse(dropped.Payload))
        {
            Assert.Equal("Listing snippet of drop", payload.RootElement.GetProperty("content").GetString());
        }

        var check = Assert.Single(store.Checks, c => c.RawOfferId == dropped.Id);
        Assert.Equal((CriteriaCheckOutcome.Dropped, dropped.ContentHash), (check.Outcome, check.ContentHash));
        Assert.Equal(1, judge.CallsFor("Engineer drop"));
    }

    [Fact]
    public async Task WithACapOfNAtMostNPagesAreOpenedAndTheRestAreStoredNotFullyRead()
    {
        var board = new SyntheticBoard("o1", "o2", "o3", "o4", "o5");
        var store = new InMemoryRawOfferStore();
        using var services = Build(board, store, maxPerRun: 3);

        await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        Assert.Equal(["o1", "o2", "o3"], board.PageRequests.Select(u => u.Split('/')[^1]));
        Assert.All(store.Rows.Where(r => r.ExternalId is "o1" or "o2" or "o3"), r => Assert.Null(r.NotFullyReadSince));
        foreach (var row in store.Rows.Where(r => r.ExternalId is "o4" or "o5"))
        {
            Assert.NotNull(row.NotFullyReadSince);
            using var payload = JsonDocument.Parse(row.Payload);
            Assert.Equal($"Listing snippet of {row.ExternalId}", payload.RootElement.GetProperty("content").GetString());
        }
    }

    [Fact]
    public async Task TheOffersOverTheCapAreOpenedOnTheNextRunAndCountedUpdated()
    {
        var board = new SyntheticBoard("o1", "o2", "o3", "o4", "o5");
        var store = new InMemoryRawOfferStore();
        using var services = Build(board, store, maxPerRun: 3);
        var job = services.GetRequiredService<IIngestionJob>();
        await job.RunAsync(CancellationToken.None);
        board.PageRequests.Clear();

        var summary = await job.RunAsync(CancellationToken.None);

        Assert.Equal(["o4", "o5"], board.PageRequests.Select(u => u.Split('/')[^1]));
        Assert.All(store.Rows, r => Assert.Null(r.NotFullyReadSince));
        Assert.All(store.Rows, r => Assert.Contains($"Full page of {r.ExternalId}", r.Payload, StringComparison.Ordinal));
        Assert.Equal(new SourceRunSummary(SourceName, 0, 2, 3, 0, SourceFailed: false), Assert.Single(summary.Sources));
    }

    [Fact]
    public async Task APageThatFailsLeavesTheOfferMarkedWithItsListingAndTheOtherOffersAreStillRead()
    {
        var board = new SyntheticBoard("bad", "good") { FailingPages = { "bad" } };
        var store = new InMemoryRawOfferStore();
        using var services = Build(board, store);

        var summary = await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        var bad = store.Rows.Single(r => r.ExternalId == "bad");
        Assert.NotNull(bad.NotFullyReadSince);
        Assert.Contains("Listing snippet of bad", bad.Payload, StringComparison.Ordinal);
        Assert.Null(store.Rows.Single(r => r.ExternalId == "good").NotFullyReadSince);
        Assert.Equal(new SourceRunSummary(SourceName, 2, 0, 0, 0, SourceFailed: false), Assert.Single(summary.Sources));
    }

    [Fact]
    public async Task AFailedPageIsRetriedTheNextDayAndUpgradedOnceItAnswers()
    {
        var board = new SyntheticBoard("bad") { FailingPages = { "bad" } };
        var store = new InMemoryRawOfferStore();
        using var services = Build(board, store);
        var job = services.GetRequiredService<IIngestionJob>();
        await job.RunAsync(CancellationToken.None);

        // Still failing: requested again, stays marked with the listing payload.
        board.PageRequests.Clear();
        await job.RunAsync(CancellationToken.None);
        Assert.Equal(["https://board.example.test/offers/bad"], board.PageRequests);
        var stillMarked = Assert.Single(store.Rows);
        Assert.NotNull(stillMarked.NotFullyReadSince);
        Assert.Contains("Listing snippet of bad", stillMarked.Payload, StringComparison.Ordinal);

        // Answers now: upgraded in place, marker cleared.
        board.FailingPages.Clear();
        board.PageRequests.Clear();
        await job.RunAsync(CancellationToken.None);
        Assert.Equal(["https://board.example.test/offers/bad"], board.PageRequests);
        var upgraded = Assert.Single(store.Rows);
        Assert.Equal(stillMarked.Id, upgraded.Id);
        Assert.Null(upgraded.NotFullyReadSince);
        Assert.Contains("Full page of bad", upgraded.Payload, StringComparison.Ordinal);
        Assert.Equal(Sha256Hex(upgraded.Payload), upgraded.ContentHash);
    }

    [Fact]
    public async Task APlanWithoutADetailPartOpensNoPageMakesNoJudgeCallAndSavesAsBefore()
    {
        var board = new SyntheticBoard("a1");
        var store = new InMemoryRawOfferStore();
        var judge = new CountingJudge(_ => true);
        using var services = Build(board, store, Criteria(), judge, plan: ListingOnlyPlan);
        var job = services.GetRequiredService<IIngestionJob>();

        var first = await job.RunAsync(CancellationToken.None);
        board.Body = "changed";
        var second = await job.RunAsync(CancellationToken.None);
        var third = await job.RunAsync(CancellationToken.None);

        Assert.Empty(board.PageRequests);
        Assert.Equal(0, judge.Calls);
        Assert.Null(Assert.Single(store.Rows).NotFullyReadSince);
        Assert.Equal((1, 0, 0), (first.Sources[0].New, first.Sources[0].Updated, first.Sources[0].Unchanged));
        Assert.Equal((0, 1, 0), (second.Sources[0].New, second.Sources[0].Updated, second.Sources[0].Unchanged));
        Assert.Equal((0, 0, 1), (third.Sources[0].New, third.Sources[0].Updated, third.Sources[0].Unchanged));
    }

    [Fact]
    public async Task NoSetupChatClientIsCalledAndTheOnlyModelCallIsTheListingJudge()
    {
        var board = new SyntheticBoard("a1");
        var store = new InMemoryRawOfferStore();
        var judge = new CountingJudge(_ => false);
        var setup = new[] { LlmSteps.SourceFilter, LlmSteps.BoardSetup }.ToDictionary(s => s, _ => new FakeChatClient());
        using var services = Build(board, store, Criteria(), judge, configure: s =>
        {
            foreach (var (step, client) in setup)
            {
                s.AddKeyedSingleton<IChatClient>(step, client);
            }
        });

        await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        Assert.All(setup.Values, client => Assert.Empty(client.Calls));
        Assert.Equal(1, judge.Calls);
        Assert.Contains("Listing snippet of a1", judge.Texts.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACapOfZeroOpensNoPageAndStoresEveryNewOfferMarked()
    {
        var board = new SyntheticBoard("o1", "o2");
        var store = new InMemoryRawOfferStore();
        using var services = Build(board, store, maxPerRun: 0);

        await services.GetRequiredService<IIngestionJob>().RunAsync(CancellationToken.None);

        Assert.Empty(board.PageRequests);
        Assert.All(store.Rows, r => Assert.NotNull(r.NotFullyReadSince));
        Assert.Equal(2, store.Rows.Count);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("1001")]
    public void AMaxPerRunOutsideZeroToOneThousandFailsValidationNamingTheSetting(string value)
    {
        using var services = IngestionServices.Build(
            new Dictionary<string, string?> { ["UserAgent"] = UserAgent, ["OfferPages:MaxPerRun"] = value },
            new InMemoryRawOfferStore());

        var error = Assert.Throws<OptionsValidationException>(() => services.GetRequiredService<IOptions<IngestionOptions>>().Value);

        Assert.Contains("Ingestion:OfferPages:MaxPerRun", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1000")]
    public void AMaxPerRunWithinZeroToOneThousandPassesValidation(string value)
    {
        using var services = IngestionServices.Build(
            new Dictionary<string, string?> { ["UserAgent"] = UserAgent, ["OfferPages:MaxPerRun"] = value },
            new InMemoryRawOfferStore());

        Assert.Equal(int.Parse(value, System.Globalization.CultureInfo.InvariantCulture), services.GetRequiredService<IOptions<IngestionOptions>>().Value.OfferPages.MaxPerRun);
    }

    private static string Criteria() =>
        new SourceCriteria([new SourceCriterion("c1", SourceCriterionKind.Contract, "B2B contract")]).ToJson();

    private static ServiceProvider Build(
        SyntheticBoard board, InMemoryRawOfferStore store, string? criteria = null, ICriteriaJudge? judge = null,
        int? maxPerRun = null, string plan = DetailPlan, Action<IServiceCollection>? configure = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["UserAgent"] = UserAgent,
            [$"Sources:{SourceName}:Enabled"] = "true",
            [$"Sources:{SourceName}:Kind"] = "TestBoard",
        };
        if (maxPerRun is { } cap)
        {
            settings["OfferPages:MaxPerRun"] = cap.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        var factory = new PlannedBoardFactory(new GenericBoardOfferSourceFactory(board.FetchAsync), plan, criteria);
        return IngestionServices.BuildUnvalidated(settings, store, services =>
        {
            if (judge is not null)
            {
                services.AddSingleton(judge);
            }

            configure?.Invoke(services);
        }, factory);
    }

    private static string Sha256Hex(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>The production Board factory, given the saved plan and criteria a managed Board source carries.</summary>
    private sealed class PlannedBoardFactory(IOfferSourceFactory inner, string plan, string? criteria) : IOfferSourceFactory
    {
        public string Kind => "TestBoard";

        public IOfferSource Create(OfferSourceSettings settings) => inner.Create(settings with { ReadPlan = plan, Criteria = criteria });
    }

    /// <summary>A synthetic board: one listing page of the given ids, and one JSON offer page per id.</summary>
    private sealed class SyntheticBoard(params string[] ids)
    {
        public List<string> PageRequests { get; } = [];

        public HashSet<string> FailingPages { get; } = [];

        public string Body { get; set; } = "snippet";

        public Task<string> FetchAsync(OfferSourceSettings settings, Uri uri, CancellationToken cancellationToken)
        {
            if (uri.AbsoluteUri == ListingUrl)
            {
                var items = ids.Select(id => new { id, url = $"https://board.example.test/listing/{id}", title = $"Engineer {id}", body = Body == "snippet" ? $"Listing snippet of {id}" : $"Listing {Body} of {id}" });
                return Task.FromResult(JsonSerializer.Serialize(new { data = items }));
            }

            PageRequests.Add(uri.AbsoluteUri);
            var id = uri.AbsolutePath.Split('/')[^1];
            if (FailingPages.Contains(id))
            {
                throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.HttpStatus, 503);
            }

            return Task.FromResult(JsonSerializer.Serialize(new { description = $"Full page of {id}: B2B 200 PLN/h" }));
        }
    }

    /// <summary>A criteria judge that answers 'fails' with high probability when <paramref name="drops"/> says so.</summary>
    private sealed class CountingJudge(Func<string, bool> drops) : ICriteriaJudge
    {
        private readonly ConcurrentQueue<string> _texts = new();

        public int Calls => _texts.Count;

        public IReadOnlyList<string> Texts => _texts.ToArray();

        public int CallsFor(string marker) => _texts.Count(t => t.Contains(marker, StringComparison.Ordinal));

        public Task<CriteriaJudgment> JudgeAsync(string offerText, SourceCriteria criteria, CancellationToken cancellationToken)
        {
            _texts.Enqueue(offerText);
            var fails = drops(offerText);
            return Task.FromResult(new CriteriaJudgment(
                [.. criteria.Criteria.Select(c => fails
                    ? new CriterionVerdict(c.Id, CriterionVerdictStatus.Answered, CriterionAnswer.Fails, new CriterionProbabilities(0.01, 0.98, 0.01))
                    : new CriterionVerdict(c.Id, CriterionVerdictStatus.Answered, CriterionAnswer.Meets, new CriterionProbabilities(0.98, 0.01, 0.01)))],
                0.0001m,
                null));
        }
    }
}
