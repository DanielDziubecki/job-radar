using System.Globalization;
using System.Net;
using JobRadar.Api.Pages;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace JobRadar.Api.Tests.Sources;

/// <summary>The 'Cancel / reset' / 'Anuluj / zresetuj' button of each requested, running or stalled row (?handler=CancelRun, #372).</summary>
public sealed partial class SourcesPageTests
{
    private const string CancelRunAction = "/sources?handler=CancelRun";

    [Fact]
    public async Task RequestedActiveAndStalledRowsShowCancelResetInsteadOfRunAgainOnThePageAndTheBoardFragment()
    {
        var db = await EnglishDatabaseAsync();
        var ids = new Dictionary<string, long>();
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            var requested = await store.AddAsync("Fictional requested feed", OfferSource.RssKind, FeedUrl, null, true, default);
            await store.RequestRunAsync(requested.Id, default);
            var active = await store.AddAsync("Fictional active feed", OfferSource.RssKind, FeedUrl, null, true, default);
            await store.StartRunAsync(active.ArchiveKey, ProgressClock.AddMinutes(-2), default);
            await store.ReportProgressAsync(active.ArchiveKey, "listing", 1, null, 3, ProgressClock.AddMinutes(-1), default);
            var stalled = await store.AddAsync("Fictional stalled feed", OfferSource.RssKind, FeedUrl, null, false, default);
            await store.StartRunAsync(stalled.ArchiveKey, ProgressClock - SourcesModel.StaleProgressAfter - TimeSpan.FromMinutes(10), default);
            var idle = await store.AddAsync("Fictional idle feed", OfferSource.RssKind, FeedUrl, null, true, default);
            foreach (var source in new[] { requested, active, stalled, idle })
            {
                ids[source.DisplayName] = source.Id;
            }
        }

        var clock = new FakeTimeProvider(ProgressClock);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, extraServices: s => s.AddSingleton<TimeProvider>(clock));
        var browser = await SignInAsync(factory, google);

        using var list = await browser.GetAsync("/sources");
        using var fragment = await browser.GetAsync("/sources?handler=Board");

        foreach (var response in new[] { list, fragment })
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var page = await response.Content.ReadAsStringAsync();
            foreach (var name in new[] { "Fictional requested feed", "Fictional active feed", "Fictional stalled feed" })
            {
                var row = SourceRow(page, name);
                var form = Assert.Single(Forms().Matches(row), m => m.Groups["action"].Value == CancelRunAction);
                Assert.Contains("method=\"post\"", form.Value, StringComparison.Ordinal);
                Assert.Contains($"name=\"Id\" value=\"{ids[name]}\"", form.Groups["body"].Value, StringComparison.Ordinal);
                Assert.NotEmpty(Token(form.Groups["body"].Value));
                Assert.Contains($"aria-label=\"Cancel or reset source run: {name}\"", form.Groups["body"].Value, StringComparison.Ordinal);
                Assert.Contains("Cancel / reset</button>", form.Groups["body"].Value, StringComparison.Ordinal);
                Assert.DoesNotContain(Forms().Matches(row), m => m.Groups["action"].Value == RunNowAction);
            }

            var idleRow = SourceRow(page, "Fictional idle feed");
            Assert.Single(Forms().Matches(idleRow), m => m.Groups["action"].Value == RunNowAction);
            Assert.DoesNotContain(Forms().Matches(idleRow), m => m.Groups["action"].Value == CancelRunAction);
        }
    }

    [Fact]
    public async Task CancelResetClearsTheRequestAndStageKeepsTheLastResultAndShowsTheRowIdleWithRunAgain()
    {
        var db = await EnglishDatabaseAsync();
        var at = new DateTimeOffset(2031, 1, 2, 3, 4, 0, TimeSpan.Zero);
        long id;
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            var source = await store.AddAsync("Fictional busy feed", OfferSource.RssKind, FeedUrl, null, true, default);
            await store.RecordFetchResultAsync(source.ArchiveKey, new(at, OfferSourceFetchStatus.Succeeded, 3, null) { OffersSaved = 2 }, default);
            await store.RequestRunAsync(source.Id, default);
            await store.StartRunAsync(source.ArchiveKey, at.AddMinutes(5), default);
            await store.ReportProgressAsync(source.ArchiveKey, "listing", 2, null, 9, at.AddMinutes(6), default);
            id = source.Id;
        }

        var before = Assert.Single(await RowsAsync(db));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var list = await browser.GetAsync("/sources");
        var token = FormToken(SourceRow(await list.Content.ReadAsStringAsync(), "Fictional busy feed"), CancelRunAction);

        using var post = await browser.PostFormAsync(CancelRunAction, [new("__RequestVerificationToken", token), new("Id", id.ToString(CultureInfo.InvariantCulture))]);

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        var page = await post.Content.ReadAsStringAsync();
        Assert.Contains("<html", page, StringComparison.Ordinal);
        var stored = Assert.Single(await RowsAsync(db));
        Assert.Null(stored.RunRequestedAt);
        Assert.Null(stored.RunStage);
        Assert.Equal((before.PagesScanned, before.OffersScanned, before.RunStartedAt, before.ProgressUpdatedAt), (stored.PagesScanned, stored.OffersScanned, stored.RunStartedAt, stored.ProgressUpdatedAt));
        Assert.Equal((before.LastRunAt, before.LastStatus, before.OffersRead, before.OffersSaved, before.FailureReason), (stored.LastRunAt, stored.LastStatus, stored.OffersRead, stored.OffersSaved, stored.FailureReason));
        var row = SourceRow(page, "Fictional busy feed");
        Assert.DoesNotContain("fetch-live", row, StringComparison.Ordinal);
        Assert.DoesNotContain("Running…", row, StringComparison.Ordinal);
        Assert.Single(Forms().Matches(row), m => m.Groups["action"].Value == RunNowAction);
        Assert.DoesNotContain(Forms().Matches(row), m => m.Groups["action"].Value == CancelRunAction);
        Assert.Contains("<section class=\"board\" aria-labelledby=\"board-title\" data-run-pending=\"false\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancelResetForAnUnknownOrMissingIdIsNotFoundAndChangesNoRow()
    {
        var db = await EnglishDatabaseAsync();
        long id;
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            id = (await store.AddAsync("Fictional requested feed", OfferSource.RssKind, FeedUrl, null, true, default)).Id;
            await store.RequestRunAsync(id, default);
        }

        var before = Assert.Single(await RowsAsync(db));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var unknown = await browser.PostFormAsync(CancelRunAction, [new("__RequestVerificationToken", token), new("Id", (id + 1000).ToString(CultureInfo.InvariantCulture))]);
        using var missing = await browser.PostFormAsync(CancelRunAction, [new("__RequestVerificationToken", token)]);

        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(before.RunRequestedAt, Assert.Single(await RowsAsync(db)).RunRequestedAt);
    }

    [Fact]
    public async Task InPolishTheCancelResetButtonReadsAnulujZresetujAndACancelledRunExplainsItself()
    {
        var db = await PolishDatabaseAsync();
        var at = new DateTimeOffset(2031, 1, 2, 3, 4, 0, TimeSpan.Zero);
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            var requested = await store.AddAsync("Fikcyjne zlecone zrodlo", OfferSource.RssKind, FeedUrl, null, true, default);
            await store.RequestRunAsync(requested.Id, default);
            var cancelled = await store.AddAsync("Fikcyjne anulowane zrodlo", OfferSource.RssKind, FeedUrl, null, true, default);
            await store.RecordFetchResultAsync(cancelled.ArchiveKey, new(at, OfferSourceFetchStatus.Failed, 0, "run_cancelled"), default);
        }

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var list = await browser.GetAsync("/sources");
        var page = WebUtility.HtmlDecode(await list.Content.ReadAsStringAsync());

        var form = Assert.Single(Forms().Matches(SourceRow(page, "Fikcyjne zlecone zrodlo")), m => m.Groups["action"].Value == CancelRunAction);
        Assert.Contains("Anuluj / zresetuj</button>", form.Groups["body"].Value, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Anuluj lub zresetuj uruchomienie źródła: Fikcyjne zlecone zrodlo\"", form.Groups["body"].Value, StringComparison.Ordinal);
        var cancelledRow = SourceRow(page, "Fikcyjne anulowane zrodlo");
        Assert.Contains("fetch-note fetch-note-cancelled", cancelledRow, StringComparison.Ordinal);
        Assert.Contains("Anulowano to uruchomienie przed jego końcem.", cancelledRow, StringComparison.Ordinal);
        Assert.Contains("Ponów</button>", cancelledRow, StringComparison.Ordinal);
    }
}
