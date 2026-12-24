using System.Text.Json;
using JobRadar.Core.Ingestion;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>Reading one offer's full content from its own page with the plan's detail part (#270 AC1–AC8).</summary>
public sealed class BoardOfferPageReaderTests
{
    private const string Host = "board.example.test";
    private const string Marker = "MARKER-7f3c";

    [Fact]
    public async Task ACssSelectorPlanFetchesTheTemplatedPageOnceAndReturnsTheMatchedElementsText()
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => """
            <html><body><nav>Other offers</nav>
            <section class="description"><h2>Senior .NET</h2><p>B2B 200 PLN/h, requirements: C#, Azure.</p></section>
            <footer>Board footer</footer></body></html>
            """);
        var plan = Plan(new DetailPart(null, "https://board.example.test/offers/{id}", new ContentLocator(ContentLocatorKind.CssSelector, "section.description")));
        var reader = new BoardOfferPageReader(fetcher);

        var result = await reader.ReadAsync(plan, Offer("a 1", "https://board.example.test/listing/a1"), CancellationToken.None);

        Assert.Equal(["https://board.example.test/offers/a%201"], fetcher.Requests.Select(u => u.AbsoluteUri));
        Assert.True(result.Succeeded);
        Assert.Null(result.Reason);
        Assert.Contains("B2B 200 PLN/h, requirements: C#, Azure.", result.Content, StringComparison.Ordinal);
        Assert.Contains("Senior .NET", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("Other offers", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("Board footer", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AJsonPathPlanWithAUrlPathFetchesThePayloadUrlOnASubdomainAndReturnsTheFieldsString()
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => """{"job":{"description":"Full description: pay 25k PLN, UoP."}}""");
        var plan = Plan(new DetailPart("$.url", null, new ContentLocator(ContentLocatorKind.JsonPath, "$.job.description")));
        var reader = new BoardOfferPageReader(fetcher);

        var result = await reader.ReadAsync(plan, Offer("7", "https://jobs.board.example.test/o/7"), CancellationToken.None);

        Assert.Equal(["https://jobs.board.example.test/o/7"], fetcher.Requests.Select(u => u.AbsoluteUri));
        Assert.True(result.Succeeded);
        Assert.Equal("Full description: pay 25k PLN, UoP.", result.Content);
    }

    [Theory]
    [InlineData("<html><body><p class=\"other\">MARKER-7f3c</p></body></html>")]
    [InlineData("<html><body><section class=\"description\">   </section><p>MARKER-7f3c</p></body></html>")]
    public async Task ACssSelectorThatMatchesNothingOrOnlyBlankTextGivesNotFoundOnPage(string page)
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => page);
        var plan = Plan(new DetailPart(null, "https://board.example.test/offers/{id}", new ContentLocator(ContentLocatorKind.CssSelector, "section.description")));

        var result = await new BoardOfferPageReader(fetcher).ReadAsync(plan, Offer("1", "https://board.example.test/o/1"), CancellationToken.None);

        AssertOnlyReason(BoardOfferPageReader.NotFoundOnPageReason, result);
    }

    [Fact]
    public async Task ACssSelectorTheParserRejectsGivesNotFoundOnPage()
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => "<html><body><p>MARKER-7f3c</p></body></html>");
        var plan = Plan(new DetailPart(null, "https://board.example.test/offers/{id}", new ContentLocator(ContentLocatorKind.CssSelector, "p[[")));

        var result = await new BoardOfferPageReader(fetcher).ReadAsync(plan, Offer("1", "https://board.example.test/o/1"), CancellationToken.None);

        AssertOnlyReason(BoardOfferPageReader.NotFoundOnPageReason, result);
    }

    [Theory]
    [InlineData("""{"job":{"title":"MARKER-7f3c"}}""")]
    [InlineData("""{"job":{"description":null,"title":"MARKER-7f3c"}}""")]
    [InlineData("""{"job":{"description":"  ","title":"MARKER-7f3c"}}""")]
    [InlineData("""{"job":"MARKER-7f3c"}""")]
    [InlineData("<html><body>MARKER-7f3c</body></html>")]
    public async Task AJsonPathThatIsMissingNullEmptyOrOnAPageThatIsNotJsonGivesNotFoundOnPage(string page)
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => page);
        var plan = Plan(new DetailPart("$.url", null, new ContentLocator(ContentLocatorKind.JsonPath, "$.job.description")));

        var result = await new BoardOfferPageReader(fetcher).ReadAsync(plan, Offer("1", "https://board.example.test/o/1"), CancellationToken.None);

        AssertOnlyReason(BoardOfferPageReader.NotFoundOnPageReason, result);
    }

    [Theory]
    [InlineData(SourceFetchFailedException.Reasons.HttpStatus, 404)]
    [InlineData(SourceFetchFailedException.Reasons.HttpStatus, 503)]
    [InlineData(SourceFetchFailedException.Reasons.Timeout, null)]
    [InlineData(SourceFetchFailedException.Reasons.NonPublic, null)]
    public async Task AFetchFailureGivesFetchFailedWithoutAnExceptionEscaping(string reason, int? status)
    {
        using var fetcher = new ThrowingFetcher(new SourceFetchFailedException(reason, status));
        var plan = Plan(new DetailPart(null, "https://board.example.test/offers/{id}", new ContentLocator(ContentLocatorKind.CssSelector, "main")));

        var result = await new BoardOfferPageReader(fetcher).ReadAsync(plan, Offer(Marker, "https://board.example.test/o/1"), CancellationToken.None);

        AssertOnlyReason(BoardOfferPageReader.FetchFailedReason, result);
        Assert.Equal(1, fetcher.Calls);
    }

    [Theory]
    [InlineData("https://evil.example.test/o/MARKER-7f3c")]
    [InlineData("https://notboard.example.test/o/MARKER-7f3c")]
    [InlineData("ftp://board.example.test/o/MARKER-7f3c")]
    [InlineData("https://user:pw@board.example.test/o/MARKER-7f3c")]
    [InlineData("/o/MARKER-7f3c")]
    [InlineData(null)]
    public async Task AnOfferUrlOffTheBoardsHostsIsNotFetchedAndGivesHostNotAllowed(string? url)
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => "<main>must not be read</main>");
        var plan = Plan(new DetailPart("$.url", null, new ContentLocator(ContentLocatorKind.CssSelector, "main")));

        var result = await new BoardOfferPageReader(fetcher).ReadAsync(plan, Offer("1", url), CancellationToken.None);

        AssertOnlyReason(BoardOfferPageReader.HostNotAllowedReason, result);
        Assert.Empty(fetcher.Requests);
    }

    [Theory]
    [InlineData("https://board.example.test/offers/1")]
    [InlineData("https://jobs.board.example.test/offers/1")]
    public async Task AnHtmlListingDetailWithoutUrlFieldsFetchesTheItemsOwnLinkOnceAndReturnsTheMatchedText(string link)
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => """
            <html><body><nav>Other offers</nav>
            <section class="description">Full description: B2B 180 PLN/h, C# and Azure.</section></body></html>
            """);
        var plan = HtmlListingPlan(new DetailPart(null, null, new ContentLocator(ContentLocatorKind.CssSelector, "section.description")));

        var result = await new BoardOfferPageReader(fetcher).ReadAsync(plan, Offer("offer-1", link), CancellationToken.None);

        Assert.Equal([link], fetcher.Requests.Select(u => u.AbsoluteUri));
        Assert.True(result.Succeeded);
        Assert.Equal("Full description: B2B 180 PLN/h, C# and Azure.", result.Content);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/offers/MARKER-7f3c")]
    [InlineData("ftp://board.example.test/offers/MARKER-7f3c")]
    [InlineData("https://user:pw@board.example.test/offers/MARKER-7f3c")]
    [InlineData("https://evil.example.test/offers/MARKER-7f3c")]
    public async Task AnHtmlListingDetailWithoutUrlFieldsDoesNotFetchAnItemLinkOffTheBoardsHosts(string? link)
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => "<section class=\"description\">must not be read</section>");
        var plan = HtmlListingPlan(new DetailPart(null, null, new ContentLocator(ContentLocatorKind.CssSelector, "section.description")));

        var result = await new BoardOfferPageReader(fetcher).ReadAsync(plan, Offer("offer-1", link), CancellationToken.None);

        AssertOnlyReason(BoardOfferPageReader.HostNotAllowedReason, result);
        Assert.Empty(fetcher.Requests);
    }

    [Fact]
    public async Task AnOfferPayloadThatIsNotJsonGivesHostNotAllowedWithoutARequest()
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => "<main>must not be read</main>");
        var plan = Plan(new DetailPart("$.url", null, new ContentLocator(ContentLocatorKind.CssSelector, "main")));

        var result = await new BoardOfferPageReader(fetcher).ReadAsync(plan, new SourceOffer("1", "not json " + Marker), CancellationToken.None);

        AssertOnlyReason(BoardOfferPageReader.HostNotAllowedReason, result);
        Assert.Empty(fetcher.Requests);
    }

    [Fact]
    public async Task APlanWithoutADetailPartThrowsArgumentExceptionWithoutARequest()
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => "<main>x</main>");
        var reader = new BoardOfferPageReader(fetcher);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => reader.ReadAsync(Plan(detail: null), Offer("1", "https://board.example.test/o/1"), CancellationToken.None));

        Assert.Empty(fetcher.Requests);
    }

    [Fact]
    public async Task TheReaderIsBuiltFromOnlyAFetcherWithNoLlmClientAndReadsAnOfferPage()
    {
        // The reader's only constructor takes the fetcher: there is no chat or embedding client it could call.
        var constructor = Assert.Single(typeof(BoardOfferPageReader).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic));
        Assert.Equal([typeof(IPublicSourceFetcher)], constructor.GetParameters().Select(p => p.ParameterType));
        using var fetcher = new RecordingPublicSourceFetcher(_ => "<html><body><main>Full offer text</main></body></html>");
        var plan = Plan(new DetailPart(null, "https://board.example.test/offers/{id}", new ContentLocator(ContentLocatorKind.CssSelector, "main")));

        var result = await new BoardOfferPageReader(fetcher).ReadAsync(plan, Offer("1", "https://board.example.test/o/1"), CancellationToken.None);

        Assert.Equal("Full offer text", result.Content);
    }

    [Fact]
    public async Task ThroughTheRealFetcherA404PageGivesFetchFailedAndA200PageGivesItsContent()
    {
        await using var server = new LoopbackHttpServer(request => request.Path == "/offers/gone"
            ? new ServedResponse(404, "<main>MARKER-7f3c</main>")
            : ServedResponse.Ok("<html><body><main>Loopback offer text</main></body></html>"));
        var resolver = new StrictHostResolver().Map(Host, "93.184.216.34");
        var connector = new RecordingConnector();
        using var fetcher = new PublicSourceFetcher(
            new OfferSourceSettings("board", "Board", "JobRadarTest/1.0 (+https://example.test/bot)", 60_000, TimeSpan.FromDays(1), null),
            resolver,
            TimeProvider.System,
            connector: connector);
        var plan = Plan(new DetailPart(null, $"http://{Host}:{server.Port}/offers/{{id}}", new ContentLocator(ContentLocatorKind.CssSelector, "main")));
        var reader = new BoardOfferPageReader(fetcher);

        var missing = await reader.ReadAsync(plan, Offer("gone", null), CancellationToken.None);
        var found = await reader.ReadAsync(plan, Offer("here", null), CancellationToken.None);

        AssertOnlyReason(BoardOfferPageReader.FetchFailedReason, missing);
        Assert.Equal("Loopback offer text", found.Content);
        Assert.Equal(["/offers/gone", "/offers/here"], server.Requests.Select(r => r.Path));
    }

    private static void AssertOnlyReason(string reason, OfferPageResult result)
    {
        Assert.False(result.Succeeded);
        Assert.Equal(reason, result.Reason);
        Assert.Null(result.Content);
        Assert.DoesNotContain(Marker, result.ToString() ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(Host, result.ToString() ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(Marker, JsonSerializer.Serialize(result), StringComparison.Ordinal);
    }

    private static SourceOffer Offer(string externalId, string? url) =>
        new(externalId, JsonSerializer.Serialize(new { externalId, url, title = "Synthetic offer", content = "Short snippet" }));

    private static ReadPlan Plan(DetailPart? detail) => new(
        ReadMethod.JsonApi,
        Host,
        "https://board.example.test/api/jobs",
        new ReadPaging(1, 1, 1),
        new ItemLocators("$.items", "$.id", "$.url", "$.title", null),
        [],
        detail);

    private static ReadPlan HtmlListingPlan(DetailPart detail) => new(
        ReadMethod.HtmlListing,
        Host,
        "https://board.example.test/jobs",
        new ReadPaging(1, 1, 1),
        null,
        [],
        detail,
        new ListingSelectors("li.offer", "a", "h2", null, null));

    private sealed class ThrowingFetcher(Exception failure) : IPublicSourceFetcher
    {
        public int Calls { get; private set; }

        public Task<string> FetchAsync(Uri uri, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromException<string>(failure);
        }

        public void Dispose() { }
    }
}
