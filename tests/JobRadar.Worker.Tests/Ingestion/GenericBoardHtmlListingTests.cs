using System.Text.Json;
using JobRadar.Core.Ingestion;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>Running a saved HTML listing read plan: selectors, paging, per-item failures and the sandbox (#262 AC1–AC7, AC9).</summary>
public sealed class GenericBoardHtmlListingTests
{
    private const string Host = "board.example.test";
    private static readonly OfferSourceSettings Settings = new("board", "Board", "JobRadarTest/1.0", 5, TimeSpan.FromDays(1), null);

    [Fact]
    public async Task ItYieldsEachItemInPageOrderWithAnAbsoluteUrlItsSelectorTextsAndItsRawHtml()
    {
        const string first = """<li class="offer"><a class="go" href="offers/1">x</a><h3> Senior .NET </h3><p class="lead">  Build APIs  </p></li>""";
        const string second = """<li class="offer"><a class="go" href="/offers/2">x</a><h3>Data engineer</h3><p class="lead">Pipelines</p></li>""";
        const string third = """<li class="offer"><a class="go" href="https://board.example.test/offers/3">x</a><h3>SRE</h3></li>""";
        using var fetcher = new RecordingPublicSourceFetcher(_ => $"""<html><body><ul>{first}{second}{third}</ul></body></html>""");
        var plan = Plan("https://board.example.test/jobs", 1, nextPage: null);

        var items = await ReadAsync(Source(plan, fetcher));

        Assert.Equal(["https://board.example.test/jobs"], fetcher.Requests.Select(u => u.AbsoluteUri));
        Assert.Equal(3, items.Count);
        CheckOffer(items[0], "https://board.example.test/offers/1", "Senior .NET", "Build APIs", first);
        CheckOffer(items[1], "https://board.example.test/offers/2", "Data engineer", "Pipelines", second);
        CheckOffer(items[2], "https://board.example.test/offers/3", "SRE", null, third);
    }

    [Fact]
    public async Task ANextPageSelectorFollowsTheNextLinksInOrderAndStopsWhenThereIsNone()
    {
        using var fetcher = new RecordingPublicSourceFetcher(uri => uri.AbsolutePath switch
        {
            "/jobs" => Page(["/o/1", "/o/2"], next: "/jobs/p2"),
            "/jobs/p2" => Page(["/o/3"], next: "https://board.example.test/jobs/p3"),
            _ => Page(["/o/4"], next: null),
        });
        var plan = Plan("https://board.example.test/jobs", 20, nextPage: "a.next");

        var items = await ReadAsync(Source(plan, fetcher));

        Assert.Equal(["https://board.example.test/jobs", "https://board.example.test/jobs/p2", "https://board.example.test/jobs/p3"], fetcher.Requests.Select(u => u.AbsoluteUri));
        Assert.Equal(["/o/1", "/o/2", "/o/3", "/o/4"], items.Select(i => new Uri(Assert.IsType<SourceOffer>(i.Offer).ExternalId).AbsolutePath));
    }

    [Fact]
    public async Task APageParameterReadsPagesInOrderUntilAPageWithoutItems()
    {
        using var fetcher = new RecordingPublicSourceFetcher(uri => QueryValue(uri, "page") is "1" or "2" or "3"
            ? Page([$"/o/{QueryValue(uri, "page")}"], next: null)
            : "<html><body><p>No offers</p></body></html>");
        var plan = Plan("https://board.example.test/jobs?page={page}", 20, nextPage: null);

        var items = await ReadAsync(Source(plan, fetcher));

        Assert.Equal(
            ["https://board.example.test/jobs?page=1", "https://board.example.test/jobs?page=2", "https://board.example.test/jobs?page=3", "https://board.example.test/jobs?page=4"],
            fetcher.Requests.Select(u => u.AbsoluteUri));
        Assert.Equal(3, items.Count);
        Assert.All(items, i => Assert.NotNull(i.Offer));
    }

    [Fact]
    public async Task NextLinksThatNeverRunOutStopAfterTwentyPages()
    {
        using var fetcher = new RecordingPublicSourceFetcher(uri =>
        {
            var n = int.Parse(QueryValue(uri, "n") ?? "1", System.Globalization.CultureInfo.InvariantCulture);
            return Page([$"/o/{n}"], next: $"/jobs?n={n + 1}");
        });
        var plan = Plan("https://board.example.test/jobs", 20, nextPage: "a.next");

        var items = await ReadAsync(Source(plan, fetcher));

        Assert.Equal(20, fetcher.Requests.Count);
        Assert.Equal(20, items.Count);
        Assert.Equal("https://board.example.test/o/20", items[^1].Offer?.ExternalId);
    }

    [Fact]
    public async Task APageParameterThatNeverRunsOutStopsAfterTwentyPages()
    {
        using var fetcher = new RecordingPublicSourceFetcher(uri => Page([$"/o/{QueryValue(uri, "page")}"], next: null));
        var plan = Plan("https://board.example.test/jobs?page={page}", 20, nextPage: null);

        var items = await ReadAsync(Source(plan, fetcher));

        Assert.Equal(20, fetcher.Requests.Count);
        Assert.Equal("https://board.example.test/jobs?page=20", fetcher.Requests[^1].AbsoluteUri);
        Assert.Equal(20, items.Count);
    }

    [Theory]
    [InlineData("""<li class="offer"><h3>secret-item-text</h3></li>""", "missing_id_and_link")]
    [InlineData("""<li class="offer"><a class="go" href="  ">secret-item-text</a></li>""", "missing_id_and_link")]
    [InlineData("""<li class="offer"><a class="go" href="ftp://board.example.test/o/2">secret-item-text</a></li>""", "invalid_offer_url")]
    [InlineData("""<li class="offer"><a class="go" href="https://other.example.test/o/2">secret-item-text</a></li>""", "invalid_offer_url")]
    public async Task ABadItemFailsWithItsOrdinalAndAFixedCodeWhileItsNeighboursAreKept(string bad, string reason)
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ =>
            $"""<ul><li class="offer"><a class="go" href="/o/1">one</a></li>{bad}<li class="offer"><a class="go" href="/o/3">three</a></li></ul>""");
        var plan = Plan("https://board.example.test/jobs", 1, nextPage: null);

        var items = await ReadAsync(Source(plan, fetcher));

        Assert.Equal(3, items.Count);
        Assert.Equal("https://board.example.test/o/1", items[0].Offer?.ExternalId);
        Assert.Null(items[1].Offer);
        Assert.Equal("entry 2", items[1].FailedEntry);
        Assert.Equal(reason, items[1].FailureReason);
        Assert.DoesNotContain("secret-item-text", items[1].FailedEntry + items[1].FailureReason, StringComparison.Ordinal);
        Assert.Equal("https://board.example.test/o/3", items[2].Offer?.ExternalId);
    }

    [Fact]
    public async Task AnOfferLinkedTwiceOnOnePageIsYieldedOnceAndTheRepeatFailsAsDuplicate()
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => Page(["/o/1", "/o/1", "/o/2"], next: null));
        var plan = Plan("https://board.example.test/jobs", 1, nextPage: null);

        var items = await ReadAsync(Source(plan, fetcher));

        Assert.Equal("https://board.example.test/o/1", items[0].Offer?.ExternalId);
        Assert.Null(items[1].Offer);
        Assert.Equal("entry 2", items[1].FailedEntry);
        Assert.Equal("duplicate_id", items[1].FailureReason);
        Assert.Equal("https://board.example.test/o/2", items[2].Offer?.ExternalId);
    }

    [Fact]
    public async Task AnOfferOnPageOneAndPageTwoIsYieldedOnceAndTheRepeatFailsAsDuplicate()
    {
        using var fetcher = new RecordingPublicSourceFetcher(uri => QueryValue(uri, "page") switch
        {
            "1" => Page(["/o/1", "/o/2"], next: null),
            "2" => Page(["https://board.example.test/o/2", "/o/3"], next: null),
            _ => "<ul></ul>",
        });
        var plan = Plan("https://board.example.test/jobs?page={page}", 5, nextPage: null);

        var items = await ReadAsync(Source(plan, fetcher));

        Assert.Equal(4, items.Count);
        Assert.Equal(["https://board.example.test/o/1", "https://board.example.test/o/2", null, "https://board.example.test/o/3"], items.Select(i => i.Offer?.ExternalId));
        Assert.Equal("entry 3", items[2].FailedEntry);
        Assert.Equal("duplicate_id", items[2].FailureReason);
    }

    [Fact]
    public async Task AFirstPageWhereTheItemSelectorMatchesNothingYieldsZeroItemsAndFetchesNoFurtherPage()
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => """<div class="card"><a href="/o/1">moved markup</a></div><a class="next" href="/jobs?page=2">next</a>""");
        var plan = Plan("https://board.example.test/jobs?page={page}", 20, nextPage: null);

        var items = await ReadAsync(Source(plan, fetcher));

        Assert.Empty(items);
        Assert.Single(fetcher.Requests);
    }

    [Theory]
    [InlineData("https://other.example.test/jobs/p2")]
    [InlineData("https://board.example.test/jobs")]
    [InlineData("javascript:alert(1)")]
    public async Task ThePageLoadsNoResourceRunsNoScriptAndABadNextLinkStopsPagingQuietly(string next)
    {
        const string page = """
            <html><head>
              <script src="https://example.invalid/app.js"></script>
              <link rel="stylesheet" href="https://example.invalid/site.css">
              <script>document.querySelector('ul').innerHTML += '<li class="offer"><a class="go" href="/o/injected">x</a></li>';</script>
            </head><body>
              <img src="https://example.invalid/logo.png">
              <iframe src="https://example.invalid/frame"></iframe>
              <ul><li class="offer"><a class="go" href="/o/1">one</a></li></ul>
              <a class="next" href="NEXT">next</a>
            </body></html>
            """;
        using var fetcher = new RecordingPublicSourceFetcher(_ => page.Replace("NEXT", next, StringComparison.Ordinal));
        var plan = Plan("https://board.example.test/jobs", 20, nextPage: "a.next");

        var items = await ReadAsync(Source(plan, fetcher));

        Assert.Equal(["https://board.example.test/jobs"], fetcher.Requests.Select(u => u.AbsoluteUri));
        Assert.Equal("https://board.example.test/o/1", Assert.Single(items).Offer?.ExternalId);
    }

    [Fact]
    public async Task APageFetchFailurePropagatesAndFailsTheSource()
    {
        var calls = 0;
        using var fetcher = new RecordingPublicSourceFetcher(_ => ++calls == 2
            ? throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.HttpStatus, 503)
            : Page(["/o/1"], next: "/jobs/p2"));
        var plan = Plan("https://board.example.test/jobs", 20, nextPage: "a.next");

        var error = await Assert.ThrowsAsync<SourceFetchFailedException>(() => ReadAsync(Source(plan, fetcher)));

        Assert.Equal(503, error.Status);
    }

    [Fact]
    public void ThePlanRefusesBothPagingModesOrAnInvalidSelector()
    {
        Assert.ThrowsAny<ArgumentException>(() => Plan("https://board.example.test/jobs?page={page}", 5, nextPage: "a.next"));
        Assert.ThrowsAny<ArgumentException>(() => Plan("https://board.example.test/jobs", 5, nextPage: null));
        Assert.ThrowsAny<ArgumentException>(() => new ListingSelectors("li[", "a", null, null, null));
        Assert.ThrowsAny<ArgumentException>(() => new ReadPlan(ReadMethod.HtmlListing, Host, "https://board.example.test/jobs", new ReadPaging(1, 1, 1), null, [], null));
    }

    [Fact]
    public void AnHtmlListingPlanSurvivesTheJsonRoundTrip()
    {
        var plan = Plan("https://board.example.test/jobs", 20, nextPage: "a.next");

        var read = ReadPlan.FromJson(plan.ToJson());

        Assert.Equal(plan, read);
        Assert.Equal(plan.Listing, read.Listing);
    }

    private static ReadPlan Plan(string template, int maxPages, string? nextPage) => new(
        ReadMethod.HtmlListing, Host, template, new ReadPaging(1, 1, maxPages), null, [], null,
        new ListingSelectors("li.offer", "a.go", "h3", "p.lead", nextPage));

    private static string Page(string[] links, string? next) =>
        $"""<html><body><ul>{string.Concat(links.Select(l => $"<li class=\"offer\"><a class=\"go\" href=\"{l}\">offer</a></li>"))}</ul>{(next is null ? "" : $"<a class=\"next\" href=\"{next}\">next</a>")}</body></html>""";

    private static GenericBoardOfferSource Source(ReadPlan plan, RecordingPublicSourceFetcher fetcher) => new(Settings, plan, _ => fetcher);

    private static string? QueryValue(Uri uri, string name) => uri.Query.TrimStart('?').Split('&')
        .Select(pair => pair.Split('=', 2))
        .Where(pair => pair[0] == name)
        .Select(pair => pair[1])
        .FirstOrDefault();

    private static void CheckOffer(SourceItem item, string url, string? title, string? content, string html)
    {
        var offer = Assert.IsType<SourceOffer>(item.Offer);
        Assert.Equal(url, offer.ExternalId);
        using var payload = JsonDocument.Parse(offer.Payload);
        Assert.Equal(["externalId", "url", "title", "content", "html"], payload.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(url, payload.RootElement.GetProperty("externalId").GetString());
        Assert.Equal(url, payload.RootElement.GetProperty("url").GetString());
        Assert.Equal(title, payload.RootElement.GetProperty("title").GetString());
        Assert.Equal(content, payload.RootElement.GetProperty("content").GetString());
        Assert.Equal(html, payload.RootElement.GetProperty("html").GetString());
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
}
