using System.Text.Json;
using System.Xml;
using JobRadar.Core.Ingestion;

namespace JobRadar.Worker.Tests.Ingestion;

public sealed class RssOfferSourceTests
{
    private const string FeedUrl = "https://feeds.example.test/boards/jobs.xml";

    [Fact]
    public async Task RssYieldsGuidAndOfferFieldsAndFetchesTheFeedOnce()
    {
        var fetcher = new FakeFeedFetcher(() => Task.FromResult("""
            <rss version="2.0"><channel>
              <item><guid isPermaLink="false">rss-42</guid><link>https://jobs.example.test/42</link>
              <title>Developer</title><description><![CDATA[<p>Build & ship.</p>]]></description>
              <pubDate>Tue, 06 Jan 2026 10:30:00 +0200</pubDate></item>
            </channel></rss>
            """));

        var item = Assert.Single(await ReadAsync(CreateSource(fetcher)));

        Assert.Equal([new Uri(FeedUrl)], fetcher.Requests);
        var offer = Assert.IsType<SourceOffer>(item.Offer);
        Assert.Null(item.FailureReason);
        Assert.Equal("rss-42", offer.ExternalId);
        using var payload = JsonDocument.Parse(offer.Payload);
        Assert.Equal("rss-42", payload.RootElement.GetProperty("externalId").GetString());
        Assert.Equal("https://jobs.example.test/42", payload.RootElement.GetProperty("url").GetString());
        Assert.Equal("Developer", payload.RootElement.GetProperty("title").GetString());
        Assert.Equal("<p>Build & ship.</p>", payload.RootElement.GetProperty("content").GetString());
        Assert.Equal("2026-01-06T08:30:00Z", payload.RootElement.GetProperty("publishedAt").GetString());
    }

    [Fact]
    public async Task AtomYieldsEntryIdsAndAlternateLinksAndUsesSummaryWhenContentIsMissing()
    {
        var fetcher = new FakeFeedFetcher(() => Task.FromResult("""
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry><id>urn:offer:abc</id><title>Backend</title>
                <link rel="self" href="https://feeds.example.test/abc.xml"/>
                <link rel="alternate" href="../jobs/abc"/>
                <content type="html">&lt;p&gt;Build APIs&lt;/p&gt;</content><summary>Short</summary>
                <published>2026-01-06T10:30:00+02:00</published><updated>2026-01-07T10:30:00Z</updated>
              </entry>
              <entry><id>urn:offer:def</id><title>Platform</title><link href="https://jobs.example.test/def"/>
                <summary>Maintain systems</summary><updated>2026-01-09T12:00:00Z</updated>
              </entry>
            </feed>
            """));

        var items = await ReadAsync(CreateSource(fetcher));

        Assert.Collection(items,
            item => CheckOffer(item, "urn:offer:abc", "https://feeds.example.test/jobs/abc", "Backend", "<p>Build APIs</p>", "2026-01-06T08:30:00Z"),
            item => CheckOffer(item, "urn:offer:def", "https://jobs.example.test/def", "Platform", "Maintain systems", "2026-01-09T12:00:00Z"));
    }

    [Theory]
    [InlineData("<rss version='2.0'><channel><item><link>https://jobs.example.test/42</link></item></channel></rss>")]
    [InlineData("<feed xmlns='http://www.w3.org/2005/Atom'><entry><link href='https://jobs.example.test/42'/><updated>unknown</updated></entry></feed>")]
    public async Task AnEntryWithoutAnIdUsesItsLinkAndCanOmitOptionalFields(string body)
    {
        var fetcher = new FakeFeedFetcher(() => Task.FromResult(body));

        var item = Assert.Single(await ReadAsync(CreateSource(fetcher)));

        var offer = Assert.IsType<SourceOffer>(item.Offer);
        Assert.Equal("https://jobs.example.test/42", offer.ExternalId);
        using var payload = JsonDocument.Parse(offer.Payload);
        Assert.Equal("https://jobs.example.test/42", payload.RootElement.GetProperty("url").GetString());
        Assert.Equal(JsonValueKind.Null, payload.RootElement.GetProperty("title").ValueKind);
        Assert.Equal(JsonValueKind.Null, payload.RootElement.GetProperty("content").ValueKind);
        Assert.Equal(JsonValueKind.Null, payload.RootElement.GetProperty("publishedAt").ValueKind);
    }

    private static void CheckOffer(SourceItem item, string id, string url, string title, string content, string date)
    {
        var offer = Assert.IsType<SourceOffer>(item.Offer);
        Assert.Equal(id, offer.ExternalId);
        using var payload = JsonDocument.Parse(offer.Payload);
        Assert.Equal(id, payload.RootElement.GetProperty("externalId").GetString());
        Assert.Equal(url, payload.RootElement.GetProperty("url").GetString());
        Assert.Equal(title, payload.RootElement.GetProperty("title").GetString());
        Assert.Equal(content, payload.RootElement.GetProperty("content").GetString());
        Assert.Equal(date, payload.RootElement.GetProperty("publishedAt").GetString());
    }

    [Theory]
    [InlineData("<item><title>no-id-or-link-marker</title><description>no-id-or-link-marker</description></item>", "missing_id_and_link")]
    [InlineData("<item><guid>rss-2</guid><link>ftp://jobs.example.test/2</link></item>", "invalid_offer_url")]
    [InlineData("<item><guid isPermaLink='false'>opaque-rss-2</guid><title>ID but no link</title></item>", "invalid_offer_url")]
    public async Task AMalformedEntryFailsWithOnlyItsOrdinalAndAFixedReasonWhileItsNeighborsAreKept(string malformed, string reason)
    {
        var fetcher = new FakeFeedFetcher(() => Task.FromResult($"""
            <rss version="2.0"><channel>
              <item><guid>rss-1</guid><link>https://jobs.example.test/1</link></item>
              {malformed}
              <item><guid>rss-3</guid><link>https://jobs.example.test/3</link></item>
            </channel></rss>
            """));

        var items = await ReadAsync(CreateSource(fetcher));

        Assert.Collection(items,
            item => Assert.Equal("rss-1", item.Offer?.ExternalId),
            item =>
            {
                Assert.Null(item.Offer);
                Assert.Equal("entry 2", item.FailedEntry);
                Assert.Equal(reason, item.FailureReason);
            },
            item => Assert.Equal("rss-3", item.Offer?.ExternalId));
    }

    [Fact]
    public async Task ARepeatedIdKeepsTheFirstEntryAndFailsTheLaterOneWithADuplicateCode()
    {
        var fetcher = new FakeFeedFetcher(() => Task.FromResult("""
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry><id>urn:offer:same</id><link href="https://jobs.example.test/first"/></entry>
              <entry><id>urn:offer:same</id><link href="https://jobs.example.test/second"/></entry>
            </feed>
            """));

        var items = await ReadAsync(CreateSource(fetcher));

        Assert.Collection(items,
            item =>
            {
                using var payload = JsonDocument.Parse(Assert.IsType<SourceOffer>(item.Offer).Payload);
                Assert.Equal("https://jobs.example.test/first", payload.RootElement.GetProperty("url").GetString());
            },
            item =>
            {
                Assert.Null(item.Offer);
                Assert.Equal("entry 2", item.FailedEntry);
                Assert.Equal("duplicate_id", item.FailureReason);
            });
    }

    [Fact]
    public async Task AFeedWithAnExternalEntityIsRejectedWithoutAnyRequestBeyondTheFeedFetch()
    {
        var fetcher = new FakeFeedFetcher(() => Task.FromResult("""
            <?xml version="1.0"?>
            <!DOCTYPE rss [ <!ENTITY example SYSTEM "https://example.invalid/synthetic-entity.txt"> ]>
            <rss version="2.0"><channel><item><guid>rss-1</guid><link>https://jobs.example.test/1</link><title>&example;</title></item></channel></rss>
            """));

        var error = await Assert.ThrowsAsync<XmlException>(() => ReadAsync(CreateSource(fetcher)));

        Assert.Contains("DTD", error.Message, StringComparison.Ordinal);
        Assert.Equal([new Uri(FeedUrl)], fetcher.Requests);
    }

    [Fact]
    public async Task AnAtomFeedWithAnUndeclaredNamespacePrefixOnOneEntryStillYieldsItsOffers()
    {
        var fetcher = new FakeFeedFetcher(() => Task.FromResult("""
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry><id>urn:offer:one</id><title>Backend</title><link href="https://jobs.example.test/one"/>
                <summary>Build APIs</summary><updated>2026-01-09T12:00:00Z</updated>
              </entry>
              <entry><id>urn:offer:two</id><title>Platform</title><link rel="alternate" href="https://jobs.example.test/two"/>
                <x:salary>made-up</x:salary><summary>Maintain systems</summary><updated>2026-01-10T12:00:00Z</updated>
              </entry>
            </feed>
            """));

        var items = await ReadAsync(CreateSource(fetcher));

        Assert.Collection(items,
            item => CheckOffer(item, "urn:offer:one", "https://jobs.example.test/one", "Backend", "Build APIs", "2026-01-09T12:00:00Z"),
            item => CheckOffer(item, "urn:offer:two", "https://jobs.example.test/two", "Platform", "Maintain systems", "2026-01-10T12:00:00Z"));
        Assert.Equal([new Uri(FeedUrl)], fetcher.Requests);
    }

    [Fact]
    public async Task AFeedWithAnExternalEntityAndAnUndeclaredPrefixIsStillRejectedWithoutAnyRequestBeyondTheFeedFetch()
    {
        var fetcher = new FakeFeedFetcher(() => Task.FromResult("""
            <?xml version="1.0"?>
            <!DOCTYPE feed [ <!ENTITY example SYSTEM "https://example.invalid/synthetic-entity.txt"> ]>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry><id>urn:offer:one</id><link href="https://jobs.example.test/one"/><x:salary>made-up</x:salary><title>&example;</title></entry>
            </feed>
            """));

        await Assert.ThrowsAsync<XmlException>(() => ReadAsync(CreateSource(fetcher)));

        Assert.Equal([new Uri(FeedUrl)], fetcher.Requests);
    }

    [Theory]
    [InlineData("this is not xml")]
    [InlineData("<rss version='2.0'><channel><item>")]
    [InlineData("<html><body>not a feed</body></html>")]
    public async Task ABodyThatIsNotAWellFormedRssOrAtomFeedFailsTheSource(string body)
    {
        var fetcher = new FakeFeedFetcher(() => Task.FromResult(body));

        await Assert.ThrowsAsync<XmlException>(() => ReadAsync(CreateSource(fetcher)));
    }

    private static IOfferSource CreateSource(FakeFeedFetcher fetcher) => new RssOfferSourceFactory(fetcher.FetchAsync)
        .Create(new OfferSourceSettings("feed", "Rss", "JobRadarTest/1.0", 10, TimeSpan.FromDays(1), null, Url: FeedUrl));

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
