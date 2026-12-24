using System.Net;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;

namespace JobRadar.Api.Tests.Sources;

/// <summary>The run_cost_limit note of a source whose run stopped at its spending limit (#430).</summary>
public sealed partial class SourcesPageTests
{
    private const string CostLimitSentence = "This run stopped at its spending limit. The offers it didn't read will be read at the next run.";

    private const string CostLimitSentencePolish =
        "To uruchomienie zatrzymało się na limicie kosztów. Oferty, których nie odczytało, zostaną odczytane przy następnym uruchomieniu.";

    [Fact]
    public async Task ASourceStoppedAtTheSpendingLimitShowsItsLastFetchAndTheLimitSentenceWhileAPlainRowDoesNot()
    {
        var db = await EnglishDatabaseAsync();
        await SeedCostLimitRowsAsync(db, "Fictional stopped feed", "Fictional plain feed");

        var page = await SourcesPageAsync(db);

        var stopped = WebUtility.HtmlDecode(SourceRow(page, "Fictional stopped feed"));
        Assert.Contains("Last fetch", stopped, StringComparison.Ordinal);
        Assert.DoesNotContain("Last fetch failed", stopped, StringComparison.Ordinal);
        Assert.Contains("fetch-note fetch-note-limit", stopped, StringComparison.Ordinal);
        Assert.Contains(CostLimitSentence, stopped, StringComparison.Ordinal);
        Assert.DoesNotContain(OfferSource.RunCostLimitReason, stopped, StringComparison.Ordinal);
        var plain = WebUtility.HtmlDecode(SourceRow(page, "Fictional plain feed"));
        Assert.DoesNotContain(CostLimitSentence, plain, StringComparison.Ordinal);
        Assert.DoesNotContain("fetch-note", plain, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InPolishASourceStoppedAtTheSpendingLimitShowsThePolishLimitSentence()
    {
        var db = await PolishDatabaseAsync();
        await SeedCostLimitRowsAsync(db, "Fikcyjny zatrzymany kanal", "Fikcyjny zwykly kanal");

        var page = await SourcesPageAsync(db);

        var stopped = WebUtility.HtmlDecode(SourceRow(page, "Fikcyjny zatrzymany kanal"));
        Assert.Contains(CostLimitSentencePolish, stopped, StringComparison.Ordinal);
        Assert.DoesNotContain(CostLimitSentence, stopped, StringComparison.Ordinal);
        var plain = WebUtility.HtmlDecode(SourceRow(page, "Fikcyjny zwykly kanal"));
        Assert.DoesNotContain(CostLimitSentencePolish, plain, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheLimitSentenceIsGoneOnceTheNextRunRecordsASuccessfulFetch()
    {
        var db = await EnglishDatabaseAsync();
        var key = await SeedCostLimitRowsAsync(db, "Fictional read-again feed", "Fictional plain feed");
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            await new OfferSourceStore(context).RecordFetchResultAsync(
                key, new(new DateTimeOffset(2031, 1, 3, 3, 4, 0, TimeSpan.Zero), OfferSourceFetchStatus.Succeeded, 4, null), default);
        }

        var page = await SourcesPageAsync(db);

        Assert.DoesNotContain(CostLimitSentence, WebUtility.HtmlDecode(SourceRow(page, "Fictional read-again feed")), StringComparison.Ordinal);
    }

    /// <summary>Two sources with a successful fetch; the first is then marked run_cost_limit. Returns the first one's key.</summary>
    private static async Task<string> SeedCostLimitRowsAsync(string db, string stoppedName, string plainName)
    {
        var at = new DateTimeOffset(2031, 1, 2, 3, 4, 0, TimeSpan.Zero);
        await using var context = PostgresContainerFixture.NewContext(db);
        var store = new OfferSourceStore(context);
        var stopped = await store.AddAsync(stoppedName, OfferSource.RssKind, FeedUrl, null, true, default);
        var plain = await store.AddAsync(plainName, OfferSource.RssKind, "https://feeds.example.test/plain.xml", null, true, default);
        await store.RecordFetchResultAsync(stopped.ArchiveKey, new(at, OfferSourceFetchStatus.Succeeded, 12, null) { OffersSaved = 5 }, default);
        await store.RecordFetchResultAsync(plain.ArchiveKey, new(at, OfferSourceFetchStatus.Succeeded, 3, null) { OffersSaved = 3 }, default);
        await store.MarkRunCostLimitAsync(stopped.ArchiveKey, default);
        return stopped.ArchiveKey;
    }

    private static async Task<string> SourcesPageAsync(string db)
    {
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var response = await browser.GetAsync("/sources");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }
}
