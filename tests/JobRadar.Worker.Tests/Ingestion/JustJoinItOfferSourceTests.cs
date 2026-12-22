using System.Text.Json;
using JobRadar.Core.Ingestion;

namespace JobRadar.Worker.Tests.Ingestion;

public sealed class JustJoinItOfferSourceTests
{
    private const string Search = "https://justjoin.it/api/offers/search";
    private static readonly OfferSourceSettings Settings = new("board", "JustJoinIt", "JobRadarTest/1.0", 5, TimeSpan.FromDays(1), null);

    [Fact]
    public async Task TechnologyFilterIsSentToTheSharedFetcherAndExcludesOtherCategoriesWithoutFailures()
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => Page(1, 1,
            Offer("dotnet-job", "net"), Offer("python-job", "PYTHON"), Offer("java-job", "java")));
        var source = new JustJoinItOfferSourceFactory(settings =>
        {
            Assert.Equal("JobRadarTest/1.0", settings.UserAgent);
            Assert.Equal(5, settings.RateLimit);
            return fetcher;
        }).Create(Settings with { Technologies = "net,python" });

        var items = await ReadAsync(source);

        Assert.Equal(["dotnet-job", "python-job"], Ids(items));
        Assert.Equal($"{Search}?page=1&pageSize=100&categories=net,python", Assert.Single(fetcher.Requests).AbsoluteUri);
    }

    [Theory]
    [InlineData("python")]
    [InlineData(null)]
    public async Task CityFilterCombinesWithTechnologyWhenSetAndWorksAloneOtherwise(string? technology)
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => Page(1, 1,
            Offer("warsaw-python", "PYTHON", "warszawa"), Offer("warsaw-net"), Offer("other-python", "python", "Łódź")));
        var source = new JustJoinItOfferSourceFactory(_ => fetcher).Create(Settings with { Technologies = technology, Cities = "Warszawa" });

        var items = await ReadAsync(source);

        string[] expected = technology is null ? ["warsaw-python", "warsaw-net"] : ["warsaw-python"];
        Assert.Equal(expected, Ids(items));
        var category = technology is null ? string.Empty : "&categories=python";
        Assert.Equal($"{Search}?page=1&pageSize=100{category}&cities=Warszawa", Assert.Single(fetcher.Requests).AbsoluteUri);
    }

    [Fact]
    public async Task WithoutFiltersAllOffersAreYieldedAndNoFilterParametersAreSent()
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => Page(1, 1,
            Offer("warsaw-net"), Offer("other-python", "python", "Łódź")));
        var source = new JustJoinItOfferSourceFactory(_ => fetcher).Create(Settings);

        var items = await ReadAsync(source);

        Assert.Equal(["warsaw-net", "other-python"], Ids(items));
        Assert.Equal($"{Search}?page=1&pageSize=100", Assert.Single(fetcher.Requests).AbsoluteUri);
    }

    [Theory]
    [InlineData(3, false, 3, 3)]
    [InlineData(3, true, 2, 1)]
    [InlineData(30, false, 20, 20)]
    public async Task PagingStopsAtTotalPagesAnEmptyPageOrTheTwentyPageCap(int totalPages, bool emptySecondPage, int requested, int yielded)
    {
        var page = 0;
        using var fetcher = new RecordingPublicSourceFetcher(_ =>
        {
            page++;
            return Page(page, totalPages, emptySecondPage && page == 2 ? [] : [Offer($"job-{page}")]);
        });
        var source = new JustJoinItOfferSourceFactory(_ => fetcher).Create(Settings);

        var items = await ReadAsync(source);

        Assert.Equal(Enumerable.Range(1, requested).Select(n => $"{Search}?page={n}&pageSize=100"),
            fetcher.Requests.Select(uri => uri.AbsoluteUri));
        Assert.Equal(Enumerable.Range(1, yielded).Select(n => $"job-{n}"), Ids(items));
    }

    [Fact]
    public async Task RepeatedRunsKeepTheSlugIdAndAllOfferFieldsAndAddAnAbsoluteHttpsUrl()
    {
        const string entry = """
            {
              "slug":"acme-senior-net-engineer-warszawa",
              "title":"Senior .NET Engineer",
              "company_name":"Synthetic Acme",
              "city":"Warszawa",
              "category":"net",
              "skills":[{"name":"C#","level":4}],
              "employment_types":[{"type":"b2b","from":200,"currency":"pln"}],
              "published_at":"2026-12-01T10:00:00Z",
              "remote":true
            }
            """;
        using var fetcher = new RecordingPublicSourceFetcher(_ => Page(1, 1, entry));
        var source = new JustJoinItOfferSourceFactory(_ => fetcher).Create(Settings);

        var first = Assert.IsType<SourceOffer>(Assert.Single(await ReadAsync(source)).Offer);
        var again = Assert.IsType<SourceOffer>(Assert.Single(await ReadAsync(source)).Offer);

        Assert.Equal("acme-senior-net-engineer-warszawa", first.ExternalId);
        Assert.Equal(first, again);
        using var original = JsonDocument.Parse(entry);
        using var payload = JsonDocument.Parse(first.Payload);
        foreach (var field in original.RootElement.EnumerateObject())
        {
            Assert.True(JsonElement.DeepEquals(field.Value, payload.RootElement.GetProperty(field.Name)), field.Name);
        }

        Assert.Equal("https://justjoin.it/offers/acme-senior-net-engineer-warszawa", payload.RootElement.GetProperty("url").GetString());
        Assert.Equal(2, fetcher.Requests.Count);
        Assert.All(fetcher.Requests, uri => Assert.Equal($"{Search}?page=1&pageSize=100", uri.AbsoluteUri));
    }

    public static TheoryData<string, string> MalformedEntries => new()
    {
        { "\"private-offer-marker\"", JustJoinItOfferSource.NotAnObjectReason },
        { """{"title":"private-offer-marker"}""", JustJoinItOfferSource.InvalidSlugReason },
        { """{"slug":"private-offer-marker\u0000"}""", JustJoinItOfferSource.InvalidSlugReason },
        { """{"slug":"private-offer-marker\ud800"}""", JustJoinItOfferSource.InvalidSlugReason },
        { """{"slug":"private-offer-marker","title":"\ud800"}""", JustJoinItOfferSource.InvalidEntryReason },
        { Offer(new string('x', 201)), JustJoinItOfferSource.InvalidSlugReason },
    };

    [Theory]
    [MemberData(nameof(MalformedEntries))]
    public async Task MalformedEntriesGiveOnlyTheirOrdinalAndFixedReasonAndKeepBothNeighbors(string entry, string reason)
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => Page(1, 1, Offer("first"), entry, Offer("last")));
        var source = new JustJoinItOfferSourceFactory(_ => fetcher).Create(Settings);

        var items = await ReadAsync(source);

        Assert.Collection(items,
            item => Assert.Equal("first", item.Offer?.ExternalId),
            item => AssertFailure(item, "entry-2", reason),
            item => Assert.Equal("last", item.Offer?.ExternalId));
        Assert.Equal($"{Search}?page=1&pageSize=100", Assert.Single(fetcher.Requests).AbsoluteUri);
    }

    [Fact]
    public async Task RepeatedSlugOnTheNextPageFailsByRunOrdinalAndTheFirstOfferIsKept()
    {
        using var fetcher = new RecordingPublicSourceFetcher(uri => uri.Query == "?page=1&pageSize=100"
            ? Page(1, 2, Offer("same", "net"), Offer("other"))
            : Page(2, 2, Offer("same", "python"), Offer("last")));
        var source = new JustJoinItOfferSourceFactory(_ => fetcher).Create(Settings);

        var items = await ReadAsync(source);

        Assert.Equal(["same", "other", "last"], Ids(items.Where(item => item.Offer is not null)));
        AssertFailure(items[2], "entry-3", JustJoinItOfferSource.DuplicateSlugReason);
        using var payload = JsonDocument.Parse(Assert.IsType<SourceOffer>(items[0].Offer).Payload);
        Assert.Equal("net", payload.RootElement.GetProperty("category").GetString());
        Assert.Equal([$"{Search}?page=1&pageSize=100", $"{Search}?page=2&pageSize=100"], fetcher.Requests.Select(uri => uri.AbsoluteUri));
    }

    private static void AssertFailure(SourceItem item, string ordinal, string reason)
    {
        Assert.Null(item.Offer);
        Assert.Equal(ordinal, item.FailedEntry);
        Assert.Equal(reason, item.FailureReason);
    }

    [Fact]
    public async Task ManagedCriteriaCoveringRemoteWorkAndACityFullyAreBothSentInTheSearchQuery()
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => Page(1, 1, Offer("remote-warsaw")));
        var criteria = Criteria(
            new SourceCriterion("c1", SourceCriterionKind.WorkMode, "Fully remote work", boardField: new BoardField("workplaceType", "remote", coversFully: true)),
            new SourceCriterion("c2", SourceCriterionKind.Location, "Based in Warsaw", boardField: new BoardField("cities", "Warszawa", coversFully: true)));
        var source = new JustJoinItOfferSourceFactory(_ => fetcher).Create(Settings with { Criteria = criteria });

        var items = await ReadAsync(source);

        Assert.Equal(["remote-warsaw"], Ids(items));
        Assert.Equal($"{Search}?page=1&pageSize=100&cities=Warszawa&workplaceType=remote", Assert.Single(fetcher.Requests).AbsoluteUri);
    }

    [Fact]
    public async Task ManagedCriteriaValuesAreUrlEscapedInTheSearchQuery()
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => Page(1, 1));
        var criteria = Criteria(
            new SourceCriterion("c1", SourceCriterionKind.Location, "Based in Łódź", boardField: new BoardField("cities", "Łódź", coversFully: true)));
        var source = new JustJoinItOfferSourceFactory(_ => fetcher).Create(Settings with { Criteria = criteria });

        await ReadAsync(source);

        Assert.Equal($"{Search}?page=1&pageSize=100&cities=%C5%81%C3%B3d%C5%BA", Assert.Single(fetcher.Requests).AbsoluteUri);
    }

    [Fact]
    public async Task ContractSalaryAndFieldsNotOnTheListStayOutOfTheSearchQuery()
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => Page(1, 1));
        var criteria = Criteria(
            new SourceCriterion("c1", SourceCriterionKind.WorkMode, "Fully remote work", boardField: new BoardField("workplaceType", "remote", coversFully: true)),
            new SourceCriterion("c2", SourceCriterionKind.Location, "Based in Warsaw", boardField: new BoardField("cities", "Warszawa", coversFully: true)),
            new SourceCriterion("c3", SourceCriterionKind.Contract, "A B2B contract", boardField: new BoardField("employmentTypes", "b2b", coversFully: true)),
            new SourceCriterion("c4", SourceCriterionKind.SalaryFloor, "At least 200 PLN an hour", new SalaryFloor(200, "PLN", Core.Storage.SalaryPeriod.Hour)),
            new SourceCriterion("c5", SourceCriterionKind.Skill, ".NET work", boardField: new BoardField("categories", "net", coversFully: false)));
        var source = new JustJoinItOfferSourceFactory(_ => fetcher).Create(Settings with { Criteria = criteria });

        await ReadAsync(source);

        Assert.Equal($"{Search}?page=1&pageSize=100&cities=Warszawa&workplaceType=remote", Assert.Single(fetcher.Requests).AbsoluteUri);
    }

    [Fact]
    public async Task AFullCoverForANoFluffJobsFieldStaysOutOfTheJustJoinItQuery()
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => Page(1, 1));
        var criteria = Criteria(
            new SourceCriterion("c1", SourceCriterionKind.Skill, ".NET work", boardField: new BoardField("technology", "net", coversFully: true)),
            new SourceCriterion("c2", SourceCriterionKind.Location, "Based in Warsaw", boardField: new BoardField("city", "warszawa", coversFully: true)));
        var source = new JustJoinItOfferSourceFactory(_ => fetcher).Create(Settings with { Criteria = criteria });

        await ReadAsync(source);

        Assert.Equal($"{Search}?page=1&pageSize=100", Assert.Single(fetcher.Requests).AbsoluteUri);
    }

    [Fact]
    public async Task ManagedSourceWithoutCriteriaOrWithoutFullCoversRequestsTheUnfilteredListing()
    {
        using var fetcher = new RecordingPublicSourceFetcher(_ => Page(1, 1));
        var partial = Criteria(
            new SourceCriterion("c1", SourceCriterionKind.Location, "Based in Warsaw", boardField: new BoardField("cities", "Warszawa", coversFully: false)),
            new SourceCriterion("c2", SourceCriterionKind.Other, "A friendly team"));
        var factory = new JustJoinItOfferSourceFactory(_ => fetcher);

        await ReadAsync(factory.Create(Settings with { Criteria = null }));
        await ReadAsync(factory.Create(Settings with { Criteria = partial }));

        Assert.Equal([$"{Search}?page=1&pageSize=100", $"{Search}?page=1&pageSize=100"], fetcher.Requests.Select(uri => uri.AbsoluteUri));
    }

    private static string Criteria(params SourceCriterion[] criteria) => new SourceCriteria(criteria).ToJson();

    private static string[] Ids(IEnumerable<SourceItem> items) => items.Select(item => Assert.IsType<SourceOffer>(item.Offer).ExternalId).ToArray();

    private static string Offer(string slug, string category = "net", string city = "Warszawa") =>
        JsonSerializer.Serialize(new { slug, category, city });

    private static string Page(int page, int totalPages, params string[] entries) =>
        FormattableString.Invariant($$"""{"data":[{{string.Join(',', entries)}}],"meta":{"page":{{page}},"pageSize":100,"totalPages":{{totalPages}} } }""");

    private static async Task<List<SourceItem>> ReadAsync(IOfferSource source)
    {
        var items = new List<SourceItem>();
        await foreach (var item in source.FetchAsync(CancellationToken.None))
        {
            items.Add(item);
        }

        return items;
    }
}
