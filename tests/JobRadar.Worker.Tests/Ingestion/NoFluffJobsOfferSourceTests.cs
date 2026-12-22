using System.Text.Json;
using JobRadar.Core.Ingestion;

namespace JobRadar.Worker.Tests.Ingestion;

public sealed class NoFluffJobsOfferSourceTests
{
    [Fact]
    public async Task YieldsUpstreamIdsAndAbsoluteOfferUrlsWithoutChangingOtherFields()
    {
        var fetcher = new FakeNoFluffJobsFetcher(_ => Task.FromResult("""
            {"totalCount":2,"postings":[
                {"id":"first","url":"https://jobs.example.test/Engineer%2FLead?x=1&y=2","title":"Engineer","tags":["net","remote"]},
                {"id":42,"url":"engineer-warsaw","extra":{"level":3}}
            ]}
            """));

        var items = await ReadAsync(CreateSource(fetcher));

        Assert.Collection(items,
            item =>
            {
                var offer = Assert.IsType<SourceOffer>(item.Offer);
                Assert.Equal("first", offer.ExternalId);
                using var payload = JsonDocument.Parse(offer.Payload);
                Assert.Equal("https://jobs.example.test/Engineer%2FLead?x=1&y=2", payload.RootElement.GetProperty("url").GetString());
                Assert.Equal("Engineer", payload.RootElement.GetProperty("title").GetString());
                Assert.Equal("remote", payload.RootElement.GetProperty("tags")[1].GetString());
            },
            item =>
            {
                var offer = Assert.IsType<SourceOffer>(item.Offer);
                Assert.Equal("42", offer.ExternalId);
                using var payload = JsonDocument.Parse(offer.Payload);
                Assert.Equal(42, payload.RootElement.GetProperty("id").GetInt32());
                Assert.Equal("https://nofluffjobs.com/pl/job/engineer-warsaw", payload.RootElement.GetProperty("url").GetString());
                Assert.Equal(3, payload.RootElement.GetProperty("extra").GetProperty("level").GetInt32());
            });
    }

    [Theory]
    [InlineData(".NET & AI", "łódź", "&criteria=technology%3D.NET%20%26%20AI%20city%3D%C5%82%C3%B3d%C5%BA")]
    [InlineData("net", null, "&criteria=technology%3Dnet")]
    [InlineData(null, "warszawa", "&criteria=city%3Dwarszawa")]
    [InlineData(null, null, "")]
    public async Task EncodesOnlyConfiguredFiltersInTheCriteriaQuery(string? technology, string? city, string expectedCriteria)
    {
        var fetcher = new FakeNoFluffJobsFetcher(_ => Task.FromResult("""{"totalCount":0,"postings":[]}"""));

        await ReadAsync(CreateSource(fetcher, technology, city));

        Assert.Equal("?page=1" + expectedCriteria, Assert.Single(fetcher.Requests).Query);
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(10, true)]
    public async Task PagesUntilItReachesTotalCountOrReceivesAnEmptyPage(int totalCount, bool expectThirdPage)
    {
        var fetcher = new FakeNoFluffJobsFetcher(uri => Task.FromResult(uri.Query switch
        {
            "?page=1&criteria=technology%3Dnet%20city%3Dwarszawa" => $$"""{"totalCount":{{totalCount}},"postings":[{"id":"one","url":"first"},{"id":"two","url":"second"}]}""",
            "?page=2&criteria=technology%3Dnet%20city%3Dwarszawa" => $$"""{"totalCount":{{totalCount}},"postings":[{"id":"three","url":"third"}]}""",
            "?page=3&criteria=technology%3Dnet%20city%3Dwarszawa" => $$"""{"totalCount":{{totalCount}},"postings":[]}""",
            _ => throw new InvalidOperationException("Unexpected search request."),
        }));

        var items = await ReadAsync(CreateSource(fetcher, "net", "warszawa"));

        Assert.Equal(["one", "two", "three"], items.Select(item => item.Offer?.ExternalId));
        var expectedPages = expectThirdPage ? new[] { "1", "2", "3" } : ["1", "2"];
        Assert.Equal(expectedPages, fetcher.Requests.Select(uri => uri.Query.Split('&')[0][6..]));
    }

    [Fact]
    public async Task DoesNotFetchMoreThanTwentyPagesEvenWhenMoreOffersRemain()
    {
        var fetcher = new FakeNoFluffJobsFetcher(uri => Task.FromResult(
            $$"""{"totalCount":100,"postings":[{"id":"offer-{{uri.Query[6..]}}","url":"engineer"}]}"""));

        var items = await ReadAsync(CreateSource(fetcher));

        Assert.Equal(20, items.Count);
        Assert.Equal(Enumerable.Range(1, 20).Select(page => FormattableString.Invariant($"?page={page}")), fetcher.Requests.Select(uri => uri.Query));
    }

    [Theory]
    [InlineData("\"synthetic-private-marker\"", "not_an_object")]
    [InlineData("{\"url\":\"synthetic-private-marker\"}", "missing_id")]
    [InlineData("{\"id\":\"\",\"url\":\"synthetic-private-marker\"}", "missing_id")]
    [InlineData("{\"id\":\"synthetic-private-marker\\u0000\",\"url\":\"engineer\"}", "missing_id")]
    [InlineData("{\"id\":\"synthetic-private-marker\\ud800\",\"url\":\"engineer\"}", "missing_id")]
    [InlineData("{\"id\":\"synthetic-private-marker\"}", "missing_url")]
    [InlineData("{\"id\":\"synthetic-private-marker\",\"url\":\"\"}", "missing_url")]
    public async Task MalformedPostingYieldsOnlyItsRunOrdinalAndReasonWhileKeepingItsNeighbors(string malformed, string reason)
    {
        var fetcher = new FakeNoFluffJobsFetcher(uri => Task.FromResult(uri.Query switch
        {
            "?page=1" => """{"totalCount":3,"postings":[{"id":"one","url":"first"}]}""",
            "?page=2" => $$"""{"totalCount":3,"postings":[{"id":"two","url":"second"},{{malformed}},{"id":"four","url":"fourth"}]}""",
            _ => throw new InvalidOperationException("Unexpected search page."),
        }));

        var items = await ReadAsync(CreateSource(fetcher));

        Assert.Collection(items,
            item => Assert.Equal("one", item.Offer?.ExternalId),
            item => Assert.Equal("two", item.Offer?.ExternalId),
            item =>
            {
                Assert.Null(item.Offer);
                Assert.Equal("entry 3", item.FailedEntry);
                Assert.Equal(reason, item.FailureReason);
            },
            item => Assert.Equal("four", item.Offer?.ExternalId));
    }

    [Fact]
    public async Task DuplicateIdOnALaterPageFailsWithOnlyItsOrdinalAndKeepsTheFirstOffer()
    {
        var fetcher = new FakeNoFluffJobsFetcher(uri => Task.FromResult(uri.Query switch
        {
            "?page=1" => """{"totalCount":2,"postings":[{"id":"same","url":"first"}]}""",
            "?page=2" => """{"totalCount":2,"postings":[{"id":"same","url":"duplicate"},{"id":"other","url":"third"}]}""",
            _ => throw new InvalidOperationException("Unexpected search page."),
        }));

        var items = await ReadAsync(CreateSource(fetcher));

        Assert.Collection(items,
            item =>
            {
                var offer = Assert.IsType<SourceOffer>(item.Offer);
                Assert.Equal("same", offer.ExternalId);
                using var payload = JsonDocument.Parse(offer.Payload);
                Assert.Equal("https://nofluffjobs.com/pl/job/first", payload.RootElement.GetProperty("url").GetString());
            },
            item =>
            {
                Assert.Null(item.Offer);
                Assert.Equal("entry 2", item.FailedEntry);
                Assert.Equal("duplicate_id", item.FailureReason);
            },
            item => Assert.Equal("other", item.Offer?.ExternalId));
    }

    [Theory]
    [InlineData("synthetic-private-marker")]
    [InlineData("[]")]
    [InlineData("{\"totalCount\":1}")]
    [InlineData("{\"totalCount\":1,\"postings\":\"synthetic-private-marker\"}")]
    [InlineData("{\"postings\":[{\"id\":\"first\",\"url\":\"engineer\"}],\"totalCount\":\"synthetic-private-marker\"}")]
    public async Task InvalidSearchDocumentThrowsBeforeYieldingAnyItemAndDoesNotQuoteTheBody(string body)
    {
        var fetcher = new FakeNoFluffJobsFetcher(_ => Task.FromResult(body));
        await using var results = CreateSource(fetcher).FetchAsync(CancellationToken.None).GetAsyncEnumerator();

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => results.MoveNextAsync().AsTask());

        Assert.Equal("Invalid No Fluff Jobs search response.", error.Message);
        Assert.Null(error.InnerException);
        Assert.Single(fetcher.Requests);
    }

    [Fact]
    public async Task NonSuccessHttpStatusFromTheSharedFetcherThrowsBeforeYieldingAnyItem()
    {
        var fetcher = new FakeNoFluffJobsFetcher(_ => Task.FromException<string>(
            new SourceFetchFailedException(SourceFetchFailedException.Reasons.HttpStatus, 503)));
        await using var results = CreateSource(fetcher).FetchAsync(CancellationToken.None).GetAsyncEnumerator();

        var error = await Assert.ThrowsAsync<SourceFetchFailedException>(() => results.MoveNextAsync().AsTask());

        Assert.Equal(503, error.Status);
        Assert.Single(fetcher.Requests);
    }

    [Fact]
    public async Task ManagedCriteriaSendOnlyTheFullCoverTermsInTheCriteriaQuery()
    {
        var fetcher = new FakeNoFluffJobsFetcher(_ => Task.FromResult("""{"totalCount":0,"postings":[]}"""));
        var criteria = Criteria(
            new SourceCriterion("c1", SourceCriterionKind.WorkMode, "Fully remote work", boardField: new BoardField("city", "remote", coversFully: true)),
            new SourceCriterion("c2", SourceCriterionKind.Location, "Based in Warsaw", boardField: new BoardField("city", "warszawa", coversFully: true)),
            new SourceCriterion("c3", SourceCriterionKind.SalaryFloor, "At least 20000 PLN a month", new SalaryFloor(20000, "PLN", Core.Storage.SalaryPeriod.Month)),
            new SourceCriterion("c4", SourceCriterionKind.Other, "A product company, not outsourcing"),
            new SourceCriterion("c5", SourceCriterionKind.Skill, ".NET work", boardField: new BoardField("technology", "net", coversFully: false)));

        await ReadAsync(CreateSource(fetcher, criteria: criteria));

        Assert.Equal("?page=1&criteria=city%3Dremote%20city%3Dwarszawa", Assert.Single(fetcher.Requests).Query);
    }

    [Fact]
    public async Task AFullCoverForAJustJoinItFieldStaysOutOfTheNoFluffJobsQuery()
    {
        var fetcher = new FakeNoFluffJobsFetcher(_ => Task.FromResult("""{"totalCount":0,"postings":[]}"""));
        var criteria = Criteria(
            new SourceCriterion("c1", SourceCriterionKind.Location, "Based in Warsaw", boardField: new BoardField("cities", "warszawa", coversFully: true)),
            new SourceCriterion("c2", SourceCriterionKind.Skill, ".NET work", boardField: new BoardField("technology", "net", coversFully: true)));

        await ReadAsync(CreateSource(fetcher, criteria: criteria));

        Assert.Equal("?page=1&criteria=technology%3Dnet", Assert.Single(fetcher.Requests).Query);
    }

    [Fact]
    public async Task ManagedSourceWithoutCriteriaOrWithoutFullCoversRequestsTheUnfilteredListing()
    {
        var fetcher = new FakeNoFluffJobsFetcher(_ => Task.FromResult("""{"totalCount":0,"postings":[]}"""));
        var partial = Criteria(
            new SourceCriterion("c1", SourceCriterionKind.Location, "Based in Warsaw", boardField: new BoardField("city", "warszawa", coversFully: false)),
            new SourceCriterion("c2", SourceCriterionKind.Contract, "A B2B contract"));

        await ReadAsync(CreateSource(fetcher, criteria: null));
        await ReadAsync(CreateSource(fetcher, criteria: partial));

        Assert.Equal(["?page=1", "?page=1"], fetcher.Requests.Select(uri => uri.Query));
    }

    private static string Criteria(params SourceCriterion[] criteria) => new SourceCriteria(criteria).ToJson();

    private static NoFluffJobsOfferSource CreateSource(FakeNoFluffJobsFetcher fetcher, string? technology = null, string? city = null, string? criteria = null) => new NoFluffJobsOfferSource(
        new OfferSourceSettings("nofluffjobs", "NoFluffJobs", "JobRadarTest/1.0", 10, TimeSpan.FromDays(1), null, Technology: technology, City: city, Criteria: criteria),
        fetcher.FetchAsync);

    private static async Task<List<SourceItem>> ReadAsync(NoFluffJobsOfferSource source)
    {
        var items = new List<SourceItem>();
        await foreach (var item in source.FetchAsync(CancellationToken.None))
        {
            items.Add(item);
        }

        return items;
    }
}
