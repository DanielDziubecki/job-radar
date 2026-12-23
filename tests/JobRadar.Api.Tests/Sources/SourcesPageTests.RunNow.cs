using System.Globalization;
using System.Net;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;

namespace JobRadar.Api.Tests.Sources;

/// <summary>The 'Run again' / 'Ponów' button of each enabled row without a pending request (?handler=RunNow).</summary>
public sealed partial class SourcesPageTests
{
    private const string RunNowAction = "/sources?handler=RunNow";

    [Fact]
    public async Task EveryEnabledIdleOrFailedRowShowsRunAgainWhileDisabledAndPendingRowsDoNot()
    {
        var db = await EnglishDatabaseAsync();
        var at = new DateTimeOffset(2031, 1, 2, 3, 4, 0, TimeSpan.Zero);
        var ids = new Dictionary<string, long>();
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            const string url = "https://justjoin.it/api/offers/search";
            var never = await store.AddAsync("Fictional never run", OfferSource.JustJoinItKind, url, null, true, default);
            var succeeded = await store.AddAsync("Fictional succeeded", OfferSource.JustJoinItKind, url, null, true, default);
            var failed = await store.AddAsync("Fictional failed", OfferSource.JustJoinItKind, url, null, true, default);
            var unreadable = await store.AddAsync("Fictional unreadable", OfferSource.JustJoinItKind, url, null, true, default);
            var rss = await store.AddAsync("Fictional enabled feed", OfferSource.RssKind, FeedUrl, null, true, default);
            var disabled = await store.AddAsync("Fictional disabled", OfferSource.JustJoinItKind, url, null, false, default);
            var disabledRss = await store.AddAsync("Fictional disabled feed", OfferSource.RssKind, FeedUrl, null, false, default);
            var pending = await store.AddAsync("Fictional pending", OfferSource.JustJoinItKind, url, null, true, default);
            await store.RecordFetchResultAsync(succeeded.ArchiveKey, new(at, OfferSourceFetchStatus.Succeeded, 3, null), default);
            await store.RecordFetchResultAsync(failed.ArchiveKey, new(at, OfferSourceFetchStatus.Failed, 0, "source_failed"), default);
            await store.RecordFetchResultAsync(unreadable.ArchiveKey, new(at, OfferSourceFetchStatus.Failed, 0, OfferSource.BoardUnreadableReason), default);
            await store.RequestRunAsync(pending.Id, default);
            foreach (var source in new[] { never, succeeded, failed, unreadable, rss })
            {
                ids[source.DisplayName] = source.Id;
            }

            ids[disabled.DisplayName] = disabled.Id;
            ids[disabledRss.DisplayName] = disabledRss.Id;
            ids[pending.DisplayName] = pending.Id;
        }

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var response = await browser.GetAsync("/sources");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();

        foreach (var name in new[] { "Fictional never run", "Fictional succeeded", "Fictional failed", "Fictional unreadable", "Fictional enabled feed" })
        {
            var row = SourceRow(page, name);
            var form = Assert.Single(Forms().Matches(row), m => m.Groups["action"].Value == RunNowAction);
            Assert.Contains("method=\"post\"", form.Value, StringComparison.Ordinal);
            Assert.Contains($"name=\"Id\" value=\"{ids[name]}\"", form.Groups["body"].Value, StringComparison.Ordinal);
            Assert.NotEmpty(Token(form.Groups["body"].Value));
            Assert.Contains($"aria-label=\"Run source again: {name}\"", form.Groups["body"].Value, StringComparison.Ordinal);
            Assert.Contains("Run again</button>", form.Groups["body"].Value, StringComparison.Ordinal);
        }

        foreach (var name in new[] { "Fictional disabled", "Fictional disabled feed", "Fictional pending" })
        {
            Assert.DoesNotContain(Forms().Matches(SourceRow(page, name)), m => m.Groups["action"].Value == RunNowAction);
        }

        Assert.Contains("Running…", SourceRow(page, "Fictional pending"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAgainMarksTheSourceAsRequestedForTheWorkerAndShowsTheRowAsRunning()
    {
        var db = await EnglishDatabaseAsync();
        var at = new DateTimeOffset(2031, 1, 2, 3, 4, 0, TimeSpan.Zero);
        long id;
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            var source = await store.AddAsync("Fictional retried board", OfferSource.JustJoinItKind, "https://justjoin.it/api/offers/search", null, true, default);
            await store.RecordFetchResultAsync(source.ArchiveKey, new(at, OfferSourceFetchStatus.Failed, 0, "source_failed"), default);
            id = source.Id;
        }

        var before = Assert.Single(await RowsAsync(db));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var list = await browser.GetAsync("/sources");
        var token = FormToken(SourceRow(await list.Content.ReadAsStringAsync(), "Fictional retried board"), RunNowAction);
        var requestedFrom = DateTimeOffset.UtcNow.AddSeconds(-1);

        using var post = await browser.PostFormAsync(RunNowAction, [new("__RequestVerificationToken", token), new("Id", id.ToString(CultureInfo.InvariantCulture))]);

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        var page = await post.Content.ReadAsStringAsync();
        Assert.Contains("<html", page, StringComparison.Ordinal);
        var stored = Assert.Single(await RowsAsync(db));
        Assert.InRange(Assert.NotNull(stored.RunRequestedAt), requestedFrom, DateTimeOffset.UtcNow.AddSeconds(1));
        Assert.Equal((before.ArchiveKey, before.Kind, before.Url, before.Filter, before.Enabled), (stored.ArchiveKey, stored.Kind, stored.Url, stored.Filter, stored.Enabled));
        Assert.Equal((before.LastRunAt, before.LastStatus, before.FailureReason), (stored.LastRunAt, stored.LastStatus, stored.FailureReason));
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            Assert.Contains(await new OfferSourceStore(context).ListRunRequestsAsync(default), s => s.Id == id);
        }

        var row = SourceRow(page, "Fictional retried board");
        Assert.Contains("Running…", row, StringComparison.Ordinal);
        Assert.Contains("Requested", row, StringComparison.Ordinal);
        Assert.DoesNotContain(Forms().Matches(row), m => m.Groups["action"].Value == RunNowAction);
        Assert.Contains("<section class=\"board\" aria-labelledby=\"board-title\" data-run-pending=\"true\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAgainForADisabledSourceIsRefusedWithAnAlertAndQueuesNothing()
    {
        var db = await EnglishDatabaseAsync();
        long id;
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            id = (await new OfferSourceStore(context).AddAsync("Fictional disabled board", OfferSource.JustJoinItKind, "https://justjoin.it/api/offers/search", null, false, default)).Id;
        }

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var post = await browser.PostFormAsync(RunNowAction, [new("__RequestVerificationToken", token), new("Id", id.ToString(CultureInfo.InvariantCulture))]);

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        var page = WebUtility.HtmlDecode(await post.Content.ReadAsStringAsync());
        Assert.Contains("role=\"alert\"", page, StringComparison.Ordinal);
        Assert.Contains("This source is disabled, so no run was requested. Enable it first, then run it again.", page, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(page, "role=\"alert\""));
        Assert.DoesNotContain("Nothing was saved.", VisibleText(MainContent(page)), StringComparison.Ordinal);
        Assert.Null(Assert.Single(await RowsAsync(db)).RunRequestedAt);
        await using var context2 = PostgresContainerFixture.NewContext(db);
        Assert.Empty(await new OfferSourceStore(context2).ListRunRequestsAsync(default));
    }

    [Fact]
    public async Task RunAgainForASourceWithAPendingRequestLeavesTheRequestTimeAsItWas()
    {
        var db = await EnglishDatabaseAsync();
        long id;
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            id = (await store.AddAsync("Fictional pending board", OfferSource.JustJoinItKind, "https://justjoin.it/api/offers/search", null, true, default)).Id;
            await store.RequestRunAsync(id, default);
        }

        var requested = Assert.Single(await RowsAsync(db)).RunRequestedAt;
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");
        await Task.Delay(20);

        using var post = await browser.PostFormAsync(RunNowAction, [new("__RequestVerificationToken", token), new("Id", id.ToString(CultureInfo.InvariantCulture))]);

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        var row = SourceRow(await post.Content.ReadAsStringAsync(), "Fictional pending board");
        Assert.Contains("Running…", row, StringComparison.Ordinal);
        Assert.DoesNotContain(Forms().Matches(row), m => m.Groups["action"].Value == RunNowAction);
        Assert.Equal(requested, Assert.Single(await RowsAsync(db)).RunRequestedAt);
    }
}
