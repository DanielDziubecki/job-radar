using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using JobRadar.Core.Ingestion;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>Running a saved JSON API (also embedded in an HTML page, #408) or feed read plan through the shared fetcher (#261 AC5–AC12).</summary>
public sealed class GenericBoardOfferSourceTests
{
    private const string Host = "board.example.test";
    private static readonly OfferSourceSettings Settings = new("board", "Board", "JobRadarTest/1.0", 5, TimeSpan.FromDays(1), null);

    [Fact]
    public async Task AJsonApiPlanReadsEveryPageUpToItsLimitAndYieldsOffersFromThePlansPaths()
    {
        using var fetcher = new RecordingPublicSourceFetcher(uri =>
        {
            var page = QueryValue(uri, "offset");
            return $$$"""
                {"data":{"items":[
                  {"id":"a-{{{page}}}","links":{"self":"/offers/a-{{{page}}}"},"title":"Dev {{{page}}}","body":"Build things {{{page}}}"},
                  {"id":7{{{page}}},"links":{"self":"https://ats.example.test/jobs/7{{{page}}}"},"title":"Ops","body":{"text":"Run it"}}
                ]}}
                """;
        });
        var plan = JsonApiPlan("https://api.board.example.test/v1/jobs?offset={page}", new ReadPaging(0, 50, 3));

        var items = await ReadAsync(Source(plan, fetcher));

        Assert.Equal(
            ["https://api.board.example.test/v1/jobs?offset=0", "https://api.board.example.test/v1/jobs?offset=50", "https://api.board.example.test/v1/jobs?offset=100"],
            fetcher.Requests.Select(uri => uri.AbsoluteUri));
        Assert.Equal(["a-0", "70", "a-50", "750", "a-100", "7100"], items.Select(i => Assert.IsType<SourceOffer>(i.Offer).ExternalId));
        using var first = JsonDocument.Parse(items[2].Offer!.Payload);
        Assert.Equal("a-50", first.RootElement.GetProperty("externalId").GetString());
        Assert.Equal("https://api.board.example.test/offers/a-50", first.RootElement.GetProperty("url").GetString());
        Assert.Equal("Dev 50", first.RootElement.GetProperty("title").GetString());
        Assert.Equal("Build things 50", first.RootElement.GetProperty("content").GetString());
        using var second = JsonDocument.Parse(items[3].Offer!.Payload);
        Assert.Equal("https://ats.example.test/jobs/750", second.RootElement.GetProperty("url").GetString());
        Assert.Equal("""{"text":"Run it"}""", second.RootElement.GetProperty("content").GetString());
    }

    [Fact]
    public async Task AJsonApiPlanStopsAtTheFirstEmptyPage()
    {
        using var fetcher = new RecordingPublicSourceFetcher(uri => QueryValue(uri, "page") == "1"
            ? """{"data":{"items":[{"id":"one","links":{"self":"https://board.example.test/o/1"}}]}}"""
            : """{"data":{"items":[]}}""");
        var plan = JsonApiPlan("https://board.example.test/api?page={page}", new ReadPaging(1, 1, 5));

        var items = await ReadAsync(Source(plan, fetcher));

        Assert.Equal(2, fetcher.Requests.Count);
        Assert.Equal("one", Assert.Single(items).Offer?.ExternalId);
    }

    [Fact]
    public async Task EachListingRequestCarriesExactlyThePlansSearchOptionsAndNothingFromTheSettings()
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => """{"data":{"items":[{"id":"x","links":{"self":"https://board.example.test/o/x"}}]}}""");
        var plan = new ReadPlan(ReadMethod.JsonApi, Host, "https://board.example.test/api?sort=new&page={page}", new ReadPaging(1, 1, 2),
            new ItemLocators("$.data.items", "$.id", "$.links.self", null, null),
            [new PlanSearchOption("category", "net & c#", "c1"), new PlanSearchOption("remote", "true", "c2")], null);
        var criteria = new SourceCriteria([new SourceCriterion("c1", SourceCriterionKind.Skill, ".NET", boardField: new BoardField("categories", "java", coversFully: true))]).ToJson();
        var settings = Settings with { Address = "https://other.example.test/search?skill=python", Filter = "Gdańsk", Criteria = criteria };

        await ReadAsync(new GenericBoardOfferSource(settings, plan, _ => fetcher));

        Assert.Equal(
            ["https://board.example.test/api?sort=new&page=1&category=net%20%26%20c%23&remote=true",
             "https://board.example.test/api?sort=new&page=2&category=net%20%26%20c%23&remote=true"],
            fetcher.Requests.Select(uri => uri.AbsoluteUri));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFeedPlanReadsBothPagesWithTheRssPayloadShapeAndFailsACrossPageDuplicate(bool atom)
    {
        using var fetcher = new RecordingPublicSourceFetcher(uri => QueryValue(uri, "p") == "1"
            ? Feed(atom, ("id-1", "https://board.example.test/jobs/1", "First", "<p>One</p>"), ("id-2", "/jobs/2", "Second", "Two"))
            : Feed(atom, ("id-3", "https://jobs.example.test/3", "Third", "Three"), ("id-1", "https://board.example.test/jobs/1-again", "Again", "Dup")));
        var plan = new ReadPlan(ReadMethod.Feed, Host, "https://board.example.test/feed.xml?p={page}", new ReadPaging(1, 1, 2), null, [], null);

        var items = await ReadAsync(Source(plan, fetcher));

        Assert.Equal(["https://board.example.test/feed.xml?p=1", "https://board.example.test/feed.xml?p=2"], fetcher.Requests.Select(uri => uri.AbsoluteUri));
        Assert.Equal(4, items.Count);
        CheckFeedOffer(items[0], "id-1", "https://board.example.test/jobs/1", "First", "<p>One</p>");
        CheckFeedOffer(items[1], "id-2", "https://board.example.test/jobs/2", "Second", "Two");
        CheckFeedOffer(items[2], "id-3", "https://jobs.example.test/3", "Third", "Three");
        Assert.Null(items[3].Offer);
        Assert.Equal("entry 4", items[3].FailedEntry);
        Assert.Equal("duplicate_id", items[3].FailureReason);
    }

    [Fact]
    public async Task AFeedPageThatIsNotAFeedFailsTheSourceAsRssDoes()
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => "<html><body>no feed</body></html>");
        var plan = new ReadPlan(ReadMethod.Feed, Host, "https://board.example.test/feed.xml", new ReadPaging(1, 1, 1), null, [], null);

        await Assert.ThrowsAsync<XmlException>(() => ReadAsync(Source(plan, fetcher)));
    }

    [Fact]
    public async Task BadItemsFailWithOnlyTheirOrdinalAndAFixedCodeWhileNeighboursAreKept()
    {
        var longId = new string('x', FixtureOfferSource.MaxExternalIdLength + 1);
        using var fetcher = new RecordingPublicSourceFetcher(_ => $$$"""
            {"data":{"items":[
              {"id":"ok-1","links":{"self":"https://board.example.test/o/1"}},
              {"links":{"self":"https://board.example.test/o/2"},"title":"secret-marker"},
              {"id":"{{{longId}}}","links":{"self":"https://board.example.test/o/3"}},
              {"id":"ok-4","links":{"self":"ftp://board.example.test/o/4"},"title":"secret-marker"},
              {"id":"ok-1","links":{"self":"https://board.example.test/o/5"},"title":"secret-marker"},
              {"id":"ok-6","links":{"self":"https://board.example.test/o/6"}}
            ]}}
            """);
        var plan = JsonApiPlan("https://board.example.test/api", new ReadPaging(1, 1, 1));

        var items = await ReadAsync(Source(plan, fetcher));

        var hashed = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(longId)));
        Assert.Collection(items,
            i => Assert.Equal("ok-1", i.Offer?.ExternalId),
            i => CheckFailed(i, "entry 2", "missing_id"),
            i => Assert.Equal(hashed, i.Offer?.ExternalId),
            i => CheckFailed(i, "entry 4", "invalid_offer_url"),
            i => CheckFailed(i, "entry 5", "duplicate_id"),
            i => Assert.Equal("ok-6", i.Offer?.ExternalId));
    }

    [Theory]
    [InlineData(SourceFetchFailedException.Reasons.HttpStatus, 503)]
    [InlineData(SourceFetchFailedException.Reasons.Timeout, null)]
    public async Task AFetchFailureOnAnyPagePropagatesWithOnlyItsFixedReasonAndStatus(string reason, int? status)
    {
        using var fetcher = new ThrowingOnPageFetcher(2, new SourceFetchFailedException(reason, status));
        var plan = JsonApiPlan("https://board.example.test/api?secret-plan-value=1&page={page}", new ReadPaging(1, 1, 3));

        var error = await Assert.ThrowsAsync<SourceFetchFailedException>(() => ReadAsync(new GenericBoardOfferSource(Settings, plan, _ => fetcher)));

        Assert.Equal(reason, error.Reason);
        Assert.Equal(status, error.Status);
        Assert.DoesNotContain("board.example.test", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-plan-value", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not json secret-body-marker")]
    [InlineData("""{"data":{"items":{"id":"secret-body-marker"}}}""")]
    [InlineData("""{"data":{"other":[]},"note":"secret-body-marker"}""")]
    [InlineData("""["secret-body-marker"]""")]
    public async Task ABodyThatIsNotJsonOrHasNoItemsArrayFailsWithAFixedMessage(string body)
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => body);
        var plan = JsonApiPlan("https://board.example.test/api?page={page}", new ReadPaging(1, 1, 2));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(Source(plan, fetcher)));

        Assert.DoesNotContain("secret-body-marker", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("board.example.test", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("$.data", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEmbeddedJsonPlanYieldsTheOffersFromTheJsonScriptOfAnHtmlPage()
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => """
            <html><head>
              <script>window.track = {"data":{"items":[{"id":"decoy-script","links":{"self":"/decoy"}}]}};</script>
              <script type="application/ld+json">
                {"data":{"items":[
                  {"id":"e-1","links":{"self":"/offers/e-1"},"title":"Embedded dev","body":"Builds embedded things"},
                  {"id":42,"links":{"self":"https://board.example.test/offers/42"},"title":"Embedded ops","body":{"text":"Runs it"}}
                ]}}
              </script>
            </head><body>
              <ul><li class="offer"><a href="/offers/decoy-markup">Decoy offer</a></li></ul>
            </body></html>
            """);
        var plan = EmbeddedPlan("https://board.example.test/jobs", new ReadPaging(1, 1, 1), []);

        var items = await ReadAsync(Source(plan, fetcher));

        Assert.Equal(["e-1", "42"], items.Select(i => Assert.IsType<SourceOffer>(i.Offer).ExternalId));
        using var first = JsonDocument.Parse(items[0].Offer!.Payload);
        Assert.Equal(["externalId", "url", "title", "content"], first.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal("e-1", first.RootElement.GetProperty("externalId").GetString());
        Assert.Equal("https://board.example.test/offers/e-1", first.RootElement.GetProperty("url").GetString());
        Assert.Equal("Embedded dev", first.RootElement.GetProperty("title").GetString());
        Assert.Equal("Builds embedded things", first.RootElement.GetProperty("content").GetString());
        using var second = JsonDocument.Parse(items[1].Offer!.Payload);
        Assert.Equal("42", second.RootElement.GetProperty("externalId").GetString());
        Assert.Equal("https://board.example.test/offers/42", second.RootElement.GetProperty("url").GetString());
        Assert.Equal("""{"text":"Runs it"}""", second.RootElement.GetProperty("content").GetString());
    }

    [Fact]
    public async Task AnEmbeddedPlanWithAGraphIndexPathYieldsTheOffersOfTheSchemaOrgItemList()
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => """
            <html><head>
              <script type="application/ld+json">
                {"@context":"https://schema.org","@graph":[
                  {"@type":"WebSite","name":"Board"},
                  {"@type":"Organization","name":"Board Ltd"},
                  {"@type":"BreadcrumbList","itemListElement":[{"id":"crumb","url":"/crumb"}]},
                  {"@type":"ItemList","itemListElement":[
                    {"id":"g-1","url":"/offers/g-1","title":"Graph dev","body":"Builds graphs"},
                    {"id":"g-2","url":"https://board.example.test/offers/g-2","title":"Graph ops","body":"Runs graphs"}
                  ]}
                ]}
              </script>
            </head><body><h1>Jobs</h1></body></html>
            """);
        var plan = new ReadPlan(ReadMethod.JsonApi, Host, "https://board.example.test/jobs", new ReadPaging(1, 1, 1),
            new ItemLocators("$['@graph'][3].itemListElement", "$.id", "$.url", "$.title", "$.body"), [], null,
            null, "script[type=\"application/ld+json\"]");

        var items = await ReadAsync(Source(plan, fetcher));

        Assert.Equal(["g-1", "g-2"], items.Select(i => Assert.IsType<SourceOffer>(i.Offer).ExternalId));
        using var first = JsonDocument.Parse(items[0].Offer!.Payload);
        Assert.Equal(["externalId", "url", "title", "content"], first.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal("https://board.example.test/offers/g-1", first.RootElement.GetProperty("url").GetString());
        Assert.Equal("Graph dev", first.RootElement.GetProperty("title").GetString());
        Assert.Equal("Builds graphs", first.RootElement.GetProperty("content").GetString());
        using var second = JsonDocument.Parse(items[1].Offer!.Payload);
        Assert.Equal("https://board.example.test/offers/g-2", second.RootElement.GetProperty("url").GetString());
    }

    [Fact]
    public async Task ItemPathsWithIndexesAndQuotedNamesReadEachFieldAndABadStepFailsOnlyItsItem()
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => """
            {"data":[
              {"@id":"q-1","links":[{"href":"/o/q-1"}],"name":"Quoted dev"},
              {"@id":"q-2","links":[],"name":"secret-marker"},
              {"@id":"q-3","links":{"href":"/o/q-3"},"name":"secret-marker"},
              {"@id":["q-4"],"links":[{"href":"/o/q-4"}]},
              {"@id":7,"links":[{"href":"https://board.example.test/o/7"},{"href":"/o/other"}],"name":"Seven"}
            ]}
            """);
        var plan = new ReadPlan(ReadMethod.JsonApi, Host, "https://board.example.test/api", new ReadPaging(1, 1, 1),
            new ItemLocators("$['data']", "$['@id']", "$.links[0].href", "$['name']", null), [], null);

        var items = await ReadAsync(Source(plan, fetcher));

        Assert.Collection(items,
            i => Assert.Equal("q-1", i.Offer?.ExternalId),
            i => CheckFailed(i, "entry 2", RssOfferSource.InvalidOfferUrlReason),
            i => CheckFailed(i, "entry 3", RssOfferSource.InvalidOfferUrlReason),
            i => CheckFailed(i, "entry 4", GenericBoardOfferSource.MissingIdReason),
            i => Assert.Equal("7", i.Offer?.ExternalId));
        using var first = JsonDocument.Parse(items[0].Offer!.Payload);
        Assert.Equal("https://board.example.test/o/q-1", first.RootElement.GetProperty("url").GetString());
        Assert.Equal("Quoted dev", first.RootElement.GetProperty("title").GetString());
        using var last = JsonDocument.Parse(items[4].Offer!.Payload);
        Assert.Equal("https://board.example.test/o/7", last.RootElement.GetProperty("url").GetString());
        Assert.Equal("Seven", last.RootElement.GetProperty("title").GetString());
    }

    [Fact]
    public async Task AnEmbeddedJsonPlanPagesLikeAJsonApiPlanAndFailsACrossPageDuplicate()
    {
        using var fetcher = new RecordingPublicSourceFetcher(uri => QueryValue(uri, "page") switch
        {
            "1" => EmbeddedPage("""{"data":{"items":[{"id":"p1","links":{"self":"/o/p1"}},{"id":"shared","links":{"self":"/o/shared"}}]}}"""),
            "2" => EmbeddedPage("""{"data":{"items":[{"id":"p2","links":{"self":"/o/p2"}},{"id":"shared","links":{"self":"/o/shared-again"}}]}}"""),
            "3" => EmbeddedPage("""{"data":{"items":[]}}"""),
            _ => EmbeddedPage("""{"data":{"items":[{"id":"never","links":{"self":"/o/never"}}]}}"""),
        });
        var plan = EmbeddedPlan("https://board.example.test/jobs?page={page}", new ReadPaging(1, 1, 5), [new PlanSearchOption("category", "net & c#", "c1")]);

        var items = await ReadAsync(Source(plan, fetcher));

        Assert.Equal(
            ["https://board.example.test/jobs?page=1&category=net%20%26%20c%23",
             "https://board.example.test/jobs?page=2&category=net%20%26%20c%23",
             "https://board.example.test/jobs?page=3&category=net%20%26%20c%23"],
            fetcher.Requests.Select(uri => uri.AbsoluteUri));
        Assert.Collection(items,
            i => Assert.Equal("p1", i.Offer?.ExternalId),
            i => Assert.Equal("shared", i.Offer?.ExternalId),
            i => Assert.Equal("p2", i.Offer?.ExternalId),
            i => CheckFailed(i, "entry 4", RssOfferSource.DuplicateIdReason));
    }

    [Theory]
    [InlineData("""<html><body><p>secret-body-marker</p><script>{"data":{"items":[]}}</script></body></html>""", "The board's page has no element at the plan's embedded JSON selector.")]
    [InlineData("""<html><head><script type="application/ld+json">not json secret-body-marker</script></head></html>""", "The board's response is not valid JSON.")]
    [InlineData("""<html><head><script type="application/ld+json">{"data":{"other":[]},"note":"secret-body-marker"}</script></head></html>""", "The board's response has no items array at the plan's path.")]
    public async Task AnEmbeddedJsonPageWithoutTheScriptOrWithBadJsonFailsWithAFixedMessage(string body, string message)
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => body);
        var plan = EmbeddedPlan("https://board.example.test/jobs?page={page}", new ReadPaging(1, 1, 2), []);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(Source(plan, fetcher)));

        Assert.Equal(message, error.Message);
        Assert.DoesNotContain("secret-body-marker", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("board.example.test", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("application/ld+json", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("$.data", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EveryRequestGoesThroughTheFetcherCreatedFromTheSourcesSettings()
    {
        OfferSourceSettings? used = null;
        using var fetcher = new RecordingPublicSourceFetcher(_ => """{"data":{"items":[]}}""");
        var plan = JsonApiPlan("https://board.example.test/api?page={page}", new ReadPaging(1, 1, 2));

        await ReadAsync(new GenericBoardOfferSource(Settings, plan, settings =>
        {
            used = settings;
            return fetcher;
        }));

        Assert.Same(Settings, used);
        Assert.Equal(["https://board.example.test/api?page=1"], fetcher.Requests.Select(uri => uri.AbsoluteUri));
    }

    private static ReadPlan JsonApiPlan(string template, ReadPaging paging) => new(
        ReadMethod.JsonApi, Host, template, paging, new ItemLocators("$.data.items", "$.id", "$.links.self", "$.title", "$.body"), [], null);

    private static ReadPlan EmbeddedPlan(string template, ReadPaging paging, IEnumerable<PlanSearchOption> options) => new(
        ReadMethod.JsonApi, Host, template, paging, new ItemLocators("$.data.items", "$.id", "$.links.self", "$.title", "$.body"), options, null,
        null, "script[type=\"application/ld+json\"]");

    private static string EmbeddedPage(string json) =>
        $"""<html><head><script type="application/ld+json">{json}</script></head><body><h1>Jobs</h1></body></html>""";

    private static GenericBoardOfferSource Source(ReadPlan plan, RecordingPublicSourceFetcher fetcher) => new(Settings, plan, _ => fetcher);

    private static string? QueryValue(Uri uri, string name) => uri.Query.TrimStart('?').Split('&')
        .Select(pair => pair.Split('=', 2))
        .Where(pair => pair[0] == name)
        .Select(pair => pair[1])
        .FirstOrDefault();

    private static string Feed(bool atom, params (string Id, string Link, string Title, string Content)[] entries) => atom
        ? $"""<feed xmlns="http://www.w3.org/2005/Atom">{string.Concat(entries.Select(e => $"<entry><id>{e.Id}</id><link href=\"{e.Link}\"/><title>{e.Title}</title><content type=\"html\">{System.Security.SecurityElement.Escape(e.Content)}</content></entry>"))}</feed>"""
        : $"""<rss version="2.0"><channel>{string.Concat(entries.Select(e => $"<item><guid>{e.Id}</guid><link>{e.Link}</link><title>{e.Title}</title><description><![CDATA[{e.Content}]]></description></item>"))}</channel></rss>""";

    private static void CheckFeedOffer(SourceItem item, string id, string url, string title, string content)
    {
        var offer = Assert.IsType<SourceOffer>(item.Offer);
        Assert.Equal(id, offer.ExternalId);
        using var payload = JsonDocument.Parse(offer.Payload);
        Assert.Equal(["externalId", "url", "title", "content", "publishedAt"], payload.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(id, payload.RootElement.GetProperty("externalId").GetString());
        Assert.Equal(url, payload.RootElement.GetProperty("url").GetString());
        Assert.Equal(title, payload.RootElement.GetProperty("title").GetString());
        Assert.Equal(content, payload.RootElement.GetProperty("content").GetString());
    }

    private static void CheckFailed(SourceItem item, string name, string reason)
    {
        Assert.Null(item.Offer);
        Assert.Equal(name, item.FailedEntry);
        Assert.Equal(reason, item.FailureReason);
    }

    private static async Task<List<SourceItem>> ReadAsync(GenericBoardOfferSource source)
    {
        var items = new List<SourceItem>();
        await foreach (var item in source.FetchAsync(CancellationToken.None))
        {
            items.Add(item);
        }

        return items;
    }

    /// <summary>Answers pages with one offer each and throws the given failure on one page.</summary>
    private sealed class ThrowingOnPageFetcher(int failingPage, Exception failure) : IPublicSourceFetcher
    {
        private int _calls;

        public Task<string> FetchAsync(Uri uri, CancellationToken cancellationToken) => ++_calls == failingPage
            ? Task.FromException<string>(failure)
            : Task.FromResult($$$"""{"data":{"items":[{"id":"p{{{_calls}}}","links":{"self":"https://board.example.test/o/{{{_calls}}}"}}]}}""");

        public void Dispose() { }
    }
}
