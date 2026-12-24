using System.Net;
using System.Security.Cryptography;
using System.Text;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;

namespace JobRadar.Api.Tests.Sources;

/// <summary>#431: a row whose last run-now timed out says how many of its offers are read and that the rest comes next run.</summary>
public sealed partial class SourcesPageTests
{
    private static readonly DateTimeOffset TimeoutAt = new(2031, 1, 2, 3, 4, 0, TimeSpan.Zero);

    [Fact]
    public async Task ATimedOutRowShowsHowManyOffersUnderItsCurrentKeyAreReadOnThePageAndTheBoardFragment()
    {
        var db = await EnglishDatabaseAsync();
        await SeedTimedOutWithProgressAsync(db, "Fictional timed-out board");

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var list = await browser.GetAsync("/sources");
        using var fragment = await browser.GetAsync("/sources?handler=Board");

        foreach (var response in new[] { list, fragment })
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var row = WebUtility.HtmlDecode(SourceRow(await response.Content.ReadAsStringAsync(), "Fictional timed-out board"));
            Assert.Contains("<code class=\"fetch-code\">run_now_timeout</code>", row, StringComparison.Ordinal);
            Assert.Contains("<strong>3</strong> of <strong>5</strong> offers read, the rest at the next run", row, StringComparison.Ordinal);
            Assert.Contains("<progress value=\"3\" max=\"5\" aria-hidden=\"true\">", row, StringComparison.Ordinal);
            Assert.Contains("The run took longer than the run-now time limit and was stopped.", row, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task OtherFailureReasonsASucceededRowAndATimeoutWithoutOffersShowNoReadCountsLine()
    {
        var db = await EnglishDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            foreach (var (name, status, reason) in new[]
            {
                ("Fictional crashed feed", OfferSourceFetchStatus.Failed, "run_now_failed"),
                ("Fictional cancelled feed", OfferSourceFetchStatus.Failed, "run_cancelled"),
                ("Fictional failed feed", OfferSourceFetchStatus.Failed, "source_failed"),
                ("Fictional fine feed", OfferSourceFetchStatus.Succeeded, (string?)null),
                ("Fictional empty timed-out feed", OfferSourceFetchStatus.Failed, "run_now_timeout"),
            })
            {
                var source = await store.AddAsync(name, OfferSource.RssKind, $"https://feeds.example.test/{Guid.NewGuid():N}.xml", null, true, default);
                if (name != "Fictional empty timed-out feed")
                {
                    // Offers that are not all read: a line would show if these rows counted.
                    await SeedRawOfferAsync(context, source.ArchiveKey, "unread");
                }

                await store.RecordFetchResultAsync(source.ArchiveKey, new(TimeoutAt, status, 1, reason), default);
            }
        }

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var response = await browser.GetAsync("/sources");
        var page = await response.Content.ReadAsStringAsync();

        foreach (var name in new[] { "Fictional crashed feed", "Fictional cancelled feed", "Fictional failed feed", "Fictional fine feed", "Fictional empty timed-out feed" })
        {
            var row = WebUtility.HtmlDecode(SourceRow(page, name));
            Assert.DoesNotContain("offers read, the rest at the next run", row, StringComparison.Ordinal);
            Assert.DoesNotContain("fetch-resume", row, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A Board source whose last result is run_now_timeout, with 5 raw offers under its current key (2 extracted, 1 only
    /// dropped by criteria, 1 extracted for an older content hash, 1 with nothing), 2 extracted offers under its key from
    /// before an edit and 1 extracted offer of another source.
    /// </summary>
    private static async Task SeedTimedOutWithProgressAsync(string db, string name)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        var store = new OfferSourceStore(context);
        var source = await store.AddAsync(name, OfferSource.BoardKind, BoardAddress, null, null, VerifiedPlan("remote").ToJson(), true, default);
        var oldKey = source.ArchiveKey;
        await ExtractedAsync(context, await SeedRawOfferAsync(context, oldKey, "before-edit-1"));
        await ExtractedAsync(context, await SeedRawOfferAsync(context, oldKey, "before-edit-2"));
        Assert.True(await store.EditAsync(source.Id, name, OfferSource.BoardKind, BoardAddress, "edited filter", true, default));
        var key = (await store.FindAsync(source.Id, default))!.ArchiveKey;
        Assert.NotEqual(oldKey, key);
        var other = await store.AddAsync("Fictional other feed", OfferSource.RssKind, "https://feeds.example.test/other.xml", null, true, default);
        await ExtractedAsync(context, await SeedRawOfferAsync(context, other.ArchiveKey, "other"));

        await ExtractedAsync(context, await SeedRawOfferAsync(context, key, "done-1"));
        await ExtractedAsync(context, await SeedRawOfferAsync(context, key, "done-2"));
        var dropped = await SeedRawOfferAsync(context, key, "dropped");
        context.OfferCriteriaChecks.Add(new OfferCriteriaCheck(dropped.Id, dropped.ContentHash, CriteriaCheckOutcome.Dropped, "[]", "fails_high_probability", 0m, TimeoutAt));
        var changed = await SeedRawOfferAsync(context, key, "changed");
        context.OfferExtractions.Add(new OfferExtraction(changed.Id, "old-content-hash", ExtractionStatus.Succeeded, 1, null, 0m, TimeoutAt));
        await SeedRawOfferAsync(context, key, "nothing");
        await context.SaveChangesAsync();
        await store.RecordFetchResultAsync(key, new(TimeoutAt, OfferSourceFetchStatus.Failed, 5, "run_now_timeout") { OffersSaved = 5 }, default);
    }

    private static async Task<RawOffer> SeedRawOfferAsync(OfferDbContext context, string key, string label)
    {
        var payload = $$"""{"externalId":"{{label}}","content":"Synthetic offer {{label}} {{key}}"}""";
        var raw = new RawOffer(key, label, TimeoutAt, payload, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload))));
        context.RawOffers.Add(raw);
        await context.SaveChangesAsync();
        return raw;
    }

    private static async Task ExtractedAsync(OfferDbContext context, RawOffer raw)
    {
        context.OfferExtractions.Add(new OfferExtraction(raw.Id, raw.ContentHash, ExtractionStatus.Succeeded, 1, null, 0m, TimeoutAt));
        await context.SaveChangesAsync();
    }
}
