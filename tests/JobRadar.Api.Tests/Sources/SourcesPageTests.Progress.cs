using System.Net;
using JobRadar.Api.Pages;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace JobRadar.Api.Tests.Sources;

/// <summary>
/// /sources live run progress (#370): an active run shows its stage, counters, elapsed time and last update, a run
/// without progress for longer than <see cref="SourcesModel.StaleProgressAfter"/> is flagged as stalled, a finished run
/// shows its breakdown, and the board keeps refreshing while any run is active.
/// </summary>
public sealed partial class SourcesPageTests
{
    private static readonly DateTimeOffset ProgressClock = new(2031, 1, 2, 9, 52, 0, TimeSpan.Zero);

    [Fact]
    public async Task AnActiveRunShowsItsStagePagesOffersElapsedTimeAndLastUpdateOnThePageAndTheBoardFragment()
    {
        var db = await EnglishDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            var source = await store.AddAsync("Fictional active feed", OfferSource.RssKind, FeedUrl, null, true, default);
            await store.StartRunAsync(source.ArchiveKey, ProgressClock.AddMinutes(-12), default);
            await store.ReportProgressAsync(source.ArchiveKey, "listing", 3, 10, 42, ProgressClock.AddMinutes(-1), default);
        }

        var clock = new FakeTimeProvider(ProgressClock);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, extraServices: s => s.AddSingleton<TimeProvider>(clock));
        var browser = await SignInAsync(factory, google);

        using var page = await browser.GetAsync("/sources");
        using var fragment = await browser.GetAsync("/sources?handler=Board");

        foreach (var response in new[] { page, fragment })
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var row = WebUtility.HtmlDecode(SourceRow(await response.Content.ReadAsStringAsync(), "Fictional active feed"));
            Assert.Contains("<p class=\"fetch fetch-running fetch-live\" role=\"status\">", row, StringComparison.Ordinal);
            Assert.Contains("Listing pages", row, StringComparison.Ordinal);
            Assert.Contains("pages: <strong>3 / 10</strong>", row, StringComparison.Ordinal);
            Assert.Contains("<progress value=\"3\" max=\"10\"", row, StringComparison.Ordinal);
            Assert.Contains("offers: <strong>42</strong>", row, StringComparison.Ordinal);
            Assert.Contains("Running for <strong>12 min</strong>", row, StringComparison.Ordinal);
            Assert.Contains("Last update <time datetime=\"2031-01-02T09:51:00.0000000Z\">2 Jan 2031, 09:51 UTC</time>", row, StringComparison.Ordinal);
            Assert.DoesNotContain("Never fetched", row, StringComparison.Ordinal);
            Assert.DoesNotContain("fetch-stalled", row, StringComparison.Ordinal);
            Assert.DoesNotContain("No progress since", row, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ARunWithoutProgressForLongerThanTheThresholdIsFlaggedAsStalledWithTheHourFormat()
    {
        var db = await EnglishDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            var stalled = await store.AddAsync("Fictional stalled feed", OfferSource.RssKind, FeedUrl, null, true, default);
            await store.StartRunAsync(stalled.ArchiveKey, ProgressClock.AddMinutes(-65), default);
            await store.ReportProgressAsync(stalled.ArchiveKey, "offer_pages", 14, 40, 118, ProgressClock - SourcesModel.StaleProgressAfter - TimeSpan.FromMinutes(1), default);
            var fresh = await store.AddAsync("Fictional moving feed", OfferSource.RssKind, FeedUrl, null, true, default);
            await store.StartRunAsync(fresh.ArchiveKey, ProgressClock.AddMinutes(-30), default);
            await store.ReportProgressAsync(fresh.ArchiveKey, "offer_pages", 2, null, 5, ProgressClock - SourcesModel.StaleProgressAfter + TimeSpan.FromMinutes(1), default);
        }

        var clock = new FakeTimeProvider(ProgressClock);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, extraServices: s => s.AddSingleton<TimeProvider>(clock));
        var browser = await SignInAsync(factory, google);

        using var response = await browser.GetAsync("/sources");

        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        var stalledRow = SourceRow(page, "Fictional stalled feed");
        Assert.Contains("<p class=\"fetch fetch-stalled fetch-live\" role=\"status\">", stalledRow, StringComparison.Ordinal);
        Assert.Contains("No progress since <time datetime=\"2031-01-02T09:46:00.0000000Z\">", stalledRow, StringComparison.Ordinal);
        Assert.Contains("Running for <strong>1 h 05 min</strong>", stalledRow, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"sweep\"", stalledRow, StringComparison.Ordinal);
        var freshRow = SourceRow(page, "Fictional moving feed");
        Assert.DoesNotContain("fetch-stalled", freshRow, StringComparison.Ordinal);
        Assert.DoesNotContain("No progress since", freshRow, StringComparison.Ordinal);
        Assert.Contains("Offer pages", freshRow, StringComparison.Ordinal);
        Assert.Contains("pages: <strong>2</strong>", freshRow, StringComparison.Ordinal);
        Assert.DoesNotContain("<progress", freshRow, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARequestedRunThatHasNotStartedKeepsTheRunningAndRequestedLineWithoutProgressFields()
    {
        var db = await EnglishDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            var source = await store.AddAsync("Fictional requested feed", OfferSource.RssKind, FeedUrl, null, true, default);
            await store.RequestRunAsync(source.Id, default);
        }

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, extraServices: s => s.AddSingleton<TimeProvider>(new FakeTimeProvider(ProgressClock)));
        var browser = await SignInAsync(factory, google);

        using var response = await browser.GetAsync("/sources");

        var row = WebUtility.HtmlDecode(SourceRow(await response.Content.ReadAsStringAsync(), "Fictional requested feed"));
        Assert.Contains("Running…", row, StringComparison.Ordinal);
        Assert.Contains("Requested <time datetime=", row, StringComparison.Ordinal);
        Assert.DoesNotContain("fetch-live", row, StringComparison.Ordinal);
        Assert.DoesNotContain("pages:", row, StringComparison.Ordinal);
        Assert.DoesNotContain("offers:", row, StringComparison.Ordinal);
        Assert.DoesNotContain("Running for", row, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FinishedRunsShowPagesScannedOffersReadAndOffersSavedAndTheFailedOneItsReason()
    {
        var db = await EnglishDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            var doneSource = await store.AddAsync("Fictional finished feed", OfferSource.RssKind, FeedUrl, null, true, default);
            await store.StartRunAsync(doneSource.ArchiveKey, ProgressClock.AddMinutes(-20), default);
            await store.ReportProgressAsync(doneSource.ArchiveKey, "listing", 8, 8, 27, ProgressClock.AddMinutes(-15), default);
            await store.RecordFetchResultAsync(doneSource.ArchiveKey, new(ProgressClock.AddMinutes(-10), OfferSourceFetchStatus.Succeeded, 27, null) { OffersSaved = 4 }, default);
            var failedSource = await store.AddAsync("Fictional failed run feed", OfferSource.RssKind, FeedUrl, null, true, default);
            await store.StartRunAsync(failedSource.ArchiveKey, ProgressClock.AddMinutes(-20), default);
            await store.ReportProgressAsync(failedSource.ArchiveKey, "listing", 2, null, 11, ProgressClock.AddMinutes(-15), default);
            await store.RecordFetchResultAsync(failedSource.ArchiveKey, new(ProgressClock.AddMinutes(-10), OfferSourceFetchStatus.Failed, 11, "http-status-429") { OffersSaved = 0 }, default);
        }

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, extraServices: s => s.AddSingleton<TimeProvider>(new FakeTimeProvider(ProgressClock)));
        var browser = await SignInAsync(factory, google);

        using var response = await browser.GetAsync("/sources");

        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        var done = SourceRow(page, "Fictional finished feed");
        Assert.Contains("<time datetime=\"2031-01-02T09:42:00.0000000Z\">2 Jan 2031, 09:42 UTC</time>", done, StringComparison.Ordinal);
        Assert.Contains("<span class=\"fetch-step\">pages scanned: <strong>8</strong></span>", done, StringComparison.Ordinal);
        Assert.Contains("<span class=\"fetch-step\"><strong>27</strong> offers read</span>", done, StringComparison.Ordinal);
        Assert.Contains("<span class=\"fetch-step\">offers saved: <strong>4</strong></span>", done, StringComparison.Ordinal);
        Assert.DoesNotContain("fetch-live", done, StringComparison.Ordinal);
        var failed = SourceRow(page, "Fictional failed run feed");
        Assert.Contains("pages scanned: <strong>2</strong>", failed, StringComparison.Ordinal);
        Assert.Contains("<strong>11</strong> offers read", failed, StringComparison.Ordinal);
        Assert.Contains("offers saved: <strong>0</strong>", failed, StringComparison.Ordinal);
        Assert.Contains("Reason <code class=\"fetch-code\">http-status-429</code>", failed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFetchRecordedWithoutTheBreakdownShowsOnlyTheRunTimeAndOffersRead()
    {
        var db = await EnglishDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            var older = await store.AddAsync("Fictional older feed", OfferSource.RssKind, FeedUrl, null, true, default);
            await store.RecordFetchResultAsync(older.ArchiveKey, new(ProgressClock, OfferSourceFetchStatus.Succeeded, 3, null), default);
        }

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, extraServices: s => s.AddSingleton<TimeProvider>(new FakeTimeProvider(ProgressClock)));
        var browser = await SignInAsync(factory, google);

        using var response = await browser.GetAsync("/sources");

        var row = WebUtility.HtmlDecode(SourceRow(await response.Content.ReadAsStringAsync(), "Fictional older feed"));
        Assert.Contains("2 Jan 2031, 09:52 UTC", row, StringComparison.Ordinal);
        Assert.Contains("<strong>3</strong> offers read", row, StringComparison.Ordinal);
        Assert.DoesNotContain("pages scanned", row, StringComparison.Ordinal);
        Assert.DoesNotContain("offers saved", row, StringComparison.Ordinal);
        Assert.DoesNotContain("<strong>0</strong>", row, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheBoardKeepsRefreshingWhileAScheduledRunIsActiveAndStopsOnceItEnds()
    {
        var db = await EnglishDatabaseAsync();
        string archiveKey;
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            var source = await store.AddAsync("Fictional scheduled feed", OfferSource.RssKind, FeedUrl, null, true, default);
            archiveKey = source.ArchiveKey;
            await store.StartRunAsync(archiveKey, ProgressClock.AddMinutes(-2), default);
        }

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, extraServices: s => s.AddSingleton<TimeProvider>(new FakeTimeProvider(ProgressClock)));
        var browser = await SignInAsync(factory, google);

        using var page = await browser.GetAsync("/sources");
        using var fragment = await browser.GetAsync("/sources?handler=Board");
        Assert.Contains("data-run-pending=\"true\"", await page.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Contains("data-run-pending=\"true\"", await fragment.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            Assert.True(await new OfferSourceStore(context).EndRunAsync(archiveKey, default));
        }

        using var after = await browser.GetAsync("/sources?handler=Board");
        Assert.Contains("data-run-pending=\"false\"", await after.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task InPolishAnActiveOfferPagesRunWithAnUnknownTotalAndAFinishedBreakdownArePolish()
    {
        var db = await PolishDatabaseAsync();
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            var activeSource = await store.AddAsync("Fikcyjny aktywny kanal", OfferSource.RssKind, FeedUrl, null, true, default);
            await store.StartRunAsync(activeSource.ArchiveKey, ProgressClock.AddMinutes(-4), default);
            await store.ReportProgressAsync(activeSource.ArchiveKey, "offer_pages", 5, null, 7, ProgressClock.AddMinutes(-1), default);
            var doneSource = await store.AddAsync("Fikcyjny zakonczony kanal", OfferSource.RssKind, FeedUrl, null, true, default);
            await store.StartRunAsync(doneSource.ArchiveKey, ProgressClock.AddMinutes(-20), default);
            await store.ReportProgressAsync(doneSource.ArchiveKey, "listing", 8, 8, 27, ProgressClock.AddMinutes(-15), default);
            await store.RecordFetchResultAsync(doneSource.ArchiveKey, new(ProgressClock.AddMinutes(-10), OfferSourceFetchStatus.Succeeded, 27, null) { OffersSaved = 4 }, default);
        }

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, extraServices: s => s.AddSingleton<TimeProvider>(new FakeTimeProvider(ProgressClock)));
        var browser = await SignInAsync(factory, google);

        using var response = await browser.GetAsync("/sources");

        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        var active = SourceRow(page, "Fikcyjny aktywny kanal");
        Assert.Contains("Strony ofert", active, StringComparison.Ordinal);
        Assert.Contains("strony: <strong>5</strong>", active, StringComparison.Ordinal);
        var activeCell = active[active.IndexOf("<p class=\"fetch ", StringComparison.Ordinal)..active.IndexOf("</p>", active.IndexOf("<p class=\"fetch ", StringComparison.Ordinal), StringComparison.Ordinal)];
        Assert.DoesNotContain(" / ", VisibleText(activeCell), StringComparison.Ordinal);
        Assert.Contains("oferty: <strong>7</strong>", active, StringComparison.Ordinal);
        Assert.Contains("Trwa od <strong>4 min</strong>", active, StringComparison.Ordinal);
        Assert.Contains("Ostatnia aktualizacja <time datetime=\"2031-01-02T09:51:00.0000000Z\">2 sty 2031, 09:51 UTC</time>", active, StringComparison.Ordinal);
        var done = SourceRow(page, "Fikcyjny zakonczony kanal");
        Assert.Contains("zeskanowane strony: <strong>8</strong>", done, StringComparison.Ordinal);
        Assert.Contains("<strong>27</strong> przeczytanych ofert", done, StringComparison.Ordinal);
        Assert.Contains("zapisane oferty: <strong>4</strong>", done, StringComparison.Ordinal);
        foreach (var english in new[] { "pages:", "offers:", "Last update", "Running", "pages scanned", "offers saved", "Offer pages" })
        {
            Assert.DoesNotContain(english, VisibleText(active + done), StringComparison.Ordinal);
        }
    }
}
