using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using JobRadar.Api.Sources;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobRadar.Api.Tests.Sources;

[Collection(HostTestsGroup.Name)]
[Trait("Category", "Integration")]
public sealed partial class SourcesPageTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string PolishFilter = "tylko zdalnie, remote zarobki na b2b od 100zł/h";
    private const string FeedUrl = "https://fictional.example.test/jobs.atom";

    [Fact]
    public async Task TheOwnerSeesTheEmptyBoardAndAnAddFormWithNameAddressFilterEnabledAndRunNow()
    {
        var db = await EnglishDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);

        using var response = await browser.GetAsync("/sources");
        var page = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("No sources yet.", page, StringComparison.Ordinal);
        Assert.Contains("<a href=\"/sources\" aria-current=\"page\">Sources</a>", WebUtility.HtmlDecode(page), StringComparison.Ordinal);
        Assert.True(page.IndexOf("href=\"/material\"", StringComparison.Ordinal) < page.IndexOf("href=\"/sources\"", StringComparison.Ordinal));
        var form = EditorForm(page);
        Assert.NotEmpty(Token(form));
        Assert.Empty(WebsiteRadios().Matches(form));
        Assert.Contains("name=\"Name\"", form, StringComparison.Ordinal);
        Assert.Contains("name=\"Address\"", form, StringComparison.Ordinal);
        Assert.Matches("<textarea[^>]*name=\"Filter\"", form);
        Assert.Contains("name=\"Enabled\"", form, StringComparison.Ordinal);
        Assert.Contains("name=\"RunNow\"", form, StringComparison.Ordinal);
        Assert.Contains("formaction=\"/sources?handler=Check\"", form, StringComparison.Ordinal);
        Assert.Contains("Set up and test-read</button>", form, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"Kind\"", form, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"Url\"", form, StringComparison.Ordinal);
        Assert.DoesNotContain("RSS / Atom", form, StringComparison.Ordinal);
        Assert.DoesNotContain("http-equiv=\"refresh\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SavingWithRunNowShowsTheRowAsRunningAndRefreshesOnlyTheListUntilTheRequestClears()
    {
        var db = await EnglishDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: new FakeBoardSetup());
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");
        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional run now", BoardAddress, PolishFilter, runNow: true));
        var checkedForm = EditorForm(await check.Content.ReadAsStringAsync());
        Assert.Contains("name=\"RunNow\" value=\"true\" checked=\"checked\"", checkedForm, StringComparison.Ordinal);
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);

        using var save = await browser.PostFormAsync("/sources", BoardFields(token, "Fictional run now", BoardAddress, PolishFilter, runNow: true, pending: Hidden(checkedForm, "PendingSetup")));

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var stored = Assert.Single(await RowsAsync(db));
        Assert.InRange(Assert.NotNull(stored.RunRequestedAt), before, DateTimeOffset.UtcNow.AddSeconds(1));
        using var running = await browser.GetAsync("/sources");
        foreach (var response in new[] { save, running })
        {
            var page = await response.Content.ReadAsStringAsync();
            var row = SourceRow(page, "Fictional run now");
            Assert.Contains("Running…", row, StringComparison.Ordinal);
            Assert.DoesNotContain("Never fetched", row, StringComparison.Ordinal);
            Assert.DoesNotContain("http-equiv=\"refresh\"", page, StringComparison.Ordinal);
            Assert.Contains("<section class=\"board\" aria-labelledby=\"board-title\" data-run-pending=\"true\"", page, StringComparison.Ordinal);
            Assert.Contains("data-board-url=\"/sources?handler=Board\"", page, StringComparison.Ordinal);
            Assert.Contains("<script>", page, StringComparison.Ordinal);
            Assert.Contains("data-run-pending", page[page.IndexOf("<script>", StringComparison.Ordinal)..], StringComparison.Ordinal);
        }

        using var board = await browser.GetAsync("/sources?handler=Board");

        Assert.Equal(HttpStatusCode.OK, board.StatusCode);
        Assert.Equal("text/html", board.Content.Headers.ContentType?.MediaType);
        Assert.True(board.Headers.CacheControl?.NoStore, "the fragment must not be cached");
        var fragment = await board.Content.ReadAsStringAsync();
        Assert.StartsWith("<section class=\"board\"", fragment.Trim(), StringComparison.Ordinal);
        Assert.EndsWith("</section>", fragment.Trim(), StringComparison.Ordinal);
        Assert.Contains("data-run-pending=\"true\"", fragment, StringComparison.Ordinal);
        Assert.Contains("Running…", SourceRow(fragment, "Fictional run now"), StringComparison.Ordinal);
        Assert.DoesNotContain("<html", fragment, StringComparison.Ordinal);
        Assert.DoesNotContain("<main", fragment, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"topbar\"", fragment, StringComparison.Ordinal);
        Assert.DoesNotContain(Forms().Matches(fragment), m => m.Groups["action"].Value == "/sources");

        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            Assert.True(await new OfferSourceStore(context).ClearRunRequestAsync(stored.Id, stored.ArchiveKey, default));
        }

        using var doneBoard = await browser.GetAsync("/sources?handler=Board");
        var doneFragment = await doneBoard.Content.ReadAsStringAsync();
        var doneRow = SourceRow(doneFragment, "Fictional run now");
        Assert.Contains("Never fetched", doneRow, StringComparison.Ordinal);
        Assert.DoesNotContain("Running…", doneRow, StringComparison.Ordinal);
        Assert.Contains("data-run-pending=\"false\"", doneFragment, StringComparison.Ordinal);
        using var done = await browser.GetAsync("/sources");
        var donePage = await done.Content.ReadAsStringAsync();
        Assert.Contains("Never fetched", SourceRow(donePage, "Fictional run now"), StringComparison.Ordinal);
        Assert.DoesNotContain("http-equiv=\"refresh\"", donePage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheBoardFragmentOfAnEditedSourceKeepsItsHighlightAndBoardUrl()
    {
        var db = await EnglishDatabaseAsync();
        long id;
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            id = (await store.AddAsync("Fictional edited board", OfferSource.BoardKind, BoardAddress, null, null, VerifiedPlan("remote").ToJson(), true, default)).Id;
            await store.RequestRunAsync(id, default);
        }

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);

        using var board = await browser.GetAsync($"/sources?handler=Board&edit={id}");

        Assert.Equal(HttpStatusCode.OK, board.StatusCode);
        var fragment = await board.Content.ReadAsStringAsync();
        Assert.Contains($"data-board-url=\"/sources?handler=Board&amp;edit={id}\"", fragment, StringComparison.Ordinal);
        Assert.Contains("aria-current=\"true\"", SourceRow(fragment, "Fictional edited board"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunNowWithEnabledOffIsRefusedOnRunNowAndStoresNothing()
    {
        var db = await EnglishDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: new FakeBoardSetup());
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");
        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional off", BoardAddress, PolishFilter, enabled: false, runNow: true));
        var checkedForm = EditorForm(await check.Content.ReadAsStringAsync());

        using var save = await browser.PostFormAsync("/sources", BoardFields(token, "Fictional off", BoardAddress, PolishFilter, enabled: false, runNow: true, pending: Hidden(checkedForm, "PendingSetup")));

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var page = await save.Content.ReadAsStringAsync();
        Assert.Contains("Nothing was saved.", page, StringComparison.Ordinal);
        Assert.Contains("id=\"runnow-error\"", page, StringComparison.Ordinal);
        Assert.Contains("Run now needs Enabled on.", page, StringComparison.Ordinal);
        Assert.Empty(await RowsAsync(db));
    }

    [Fact]
    public async Task AnOlderRssSourceIsListedWithoutEditAndCanBeDisabledAndReenabled()
    {
        var db = await EnglishDatabaseAsync();
        var id = await SeedAsync(db);
        var before = Assert.Single(await RowsAsync(db));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var list = await browser.GetAsync("/sources");
        var row = SourceRow(await list.Content.ReadAsStringAsync(), "Fictional stored feed");
        Assert.Contains("RSS / Atom", row, StringComparison.Ordinal);
        Assert.Contains(FeedUrl, row, StringComparison.Ordinal);
        Assert.Contains("Never fetched", row, StringComparison.Ordinal);
        Assert.DoesNotContain("?edit=", row, StringComparison.Ordinal);
        const string action = "/sources?handler=Toggle";
        var token = FormToken(row, action);
        KeyValuePair<string, string>[] fields = [new("__RequestVerificationToken", token), new("Id", id.ToString(CultureInfo.InvariantCulture))];

        foreach (var enabled in new[] { false, true })
        {
            using var toggle = await browser.PostFormAsync(action, fields);
            Assert.Equal(HttpStatusCode.OK, toggle.StatusCode);
            var toggled = SourceRow(await toggle.Content.ReadAsStringAsync(), "Fictional stored feed");
            Assert.Contains(enabled ? ">Enabled</span>" : ">Disabled</span>", toggled, StringComparison.Ordinal);
            Assert.Contains(enabled ? ">Disable</button>" : ">Enable</button>", toggled, StringComparison.Ordinal);
            var stored = Assert.Single(await RowsAsync(db));
            Assert.Equal((id, enabled, before.ArchiveKey, before.Url, before.LastRunAt), (stored.Id, stored.Enabled, stored.ArchiveKey, stored.Url, stored.LastRunAt));
        }

        using var editRss = await browser.GetAsync($"/sources?edit={id}");
        Assert.Equal(HttpStatusCode.NotFound, editRss.StatusCode);
    }

    [Theory]
    [InlineData("Rss")]
    [InlineData("Fixture")]
    [InlineData("JustJoinIt")]
    public async Task ASaveOrCheckForAWebsiteTheFormDoesNotOfferIsRefusedAndCreatesNoRow(string website)
    {
        var db = await EnglishDatabaseAsync();
        var model = FilterModel();
        var setup = new FakeBoardSetup();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var save = await browser.PostFormAsync("/sources", Fields(token, "Fictional new feed", website, ""));
        using var check = await browser.PostFormAsync("/sources?handler=Check", Fields(token, "Fictional new feed", website, PolishFilter));
        List<KeyValuePair<string, string>> withKind = [.. Fields(token, "Fictional new feed", website, ""), new("Kind", "Rss"), new("Url", FeedUrl)];
        using var kind = await browser.PostFormAsync("/sources", withKind);

        foreach (var response in new[] { save, check, kind })
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var page = await response.Content.ReadAsStringAsync();
            var form = EditorForm(page);
            Assert.Contains("<p class=\"form-error\" id=\"website-error\" role=\"alert\">", form, StringComparison.Ordinal);
            Assert.Contains("Add a job board by its address.", form, StringComparison.Ordinal);
            Assert.Contains("Nothing was saved.", page, StringComparison.Ordinal);
            Assert.Contains("<input type=\"hidden\" name=\"Website\" value=\"Board\">", form, StringComparison.Ordinal);
        }

        Assert.Empty(model.Calls);
        Assert.Empty(setup.Calls);
        Assert.Empty(await RowsAsync(db));
        Assert.Empty(await SavedFiltersAsync(db));
    }

    [Fact]
    public async Task RemovingASourceRemovesItsRowAndStaleIdsReturnNotFound()
    {
        var db = await EnglishDatabaseAsync();
        var id = await SeedAsync(db);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var list = await browser.GetAsync("/sources");
        var row = SourceRow(await list.Content.ReadAsStringAsync(), "Fictional stored feed");
        const string action = "/sources?handler=Delete";
        var token = FormToken(row, action);
        var form = Assert.Single(Forms().Matches(row), m => m.Groups["action"].Value == action);
        Assert.Contains($"name=\"Id\" value=\"{id}\"", form.Groups["body"].Value, StringComparison.Ordinal);
        KeyValuePair<string, string>[] fields = [new("__RequestVerificationToken", token), new("Id", id.ToString(CultureInfo.InvariantCulture))];

        using var remove = await browser.PostFormAsync(action, fields);
        Assert.Equal(HttpStatusCode.OK, remove.StatusCode);
        Assert.DoesNotContain("Fictional stored feed", await remove.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Empty(await RowsAsync(db));

        using var staleRemove = await browser.PostFormAsync(action, fields);
        using var staleToggle = await browser.PostFormAsync("/sources?handler=Toggle", fields);
        using var staleRunNow = await browser.PostFormAsync("/sources?handler=RunNow", fields);
        using var runNowWithoutId = await browser.PostFormAsync("/sources?handler=RunNow", [new("__RequestVerificationToken", token)]);
        using var staleSave = await browser.PostFormAsync("/sources", Fields(token, "Fictional edit", "Board", "", id: id));
        using var staleInvalidSave = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "", BoardAddress, "", id: id));
        Assert.Equal(HttpStatusCode.NotFound, staleRemove.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, staleToggle.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, staleRunNow.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, runNowWithoutId.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, staleSave.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, staleInvalidSave.StatusCode);
        Assert.Empty(await RowsAsync(db));
    }

    [Fact]
    public async Task EachRowShowsItsOwnLastFetchOutcomeAndOnlyTheSafeReason()
    {
        var db = await EnglishDatabaseAsync();
        await SeedAsync(db);
        var now = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2031, 1, 2, 3, 4, 0, TimeSpan.Zero));
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            var failed = await store.AddAsync("Fictional throttled feed", "Rss", FeedUrl, null, true, default);
            var successful = await store.AddAsync("Fictional successful feed", "Rss", FeedUrl, null, true, default);
            await store.RecordFetchResultAsync(failed.ArchiveKey, new(now.GetUtcNow(), OfferSourceFetchStatus.Failed, 0, "http-status-429"), default);
            await store.RecordFetchResultAsync(successful.ArchiveKey, new(now.GetUtcNow(), OfferSourceFetchStatus.Succeeded, 27, null), default);
        }

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var response = await browser.GetAsync("/sources");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();

        Assert.Contains("Never fetched", SourceRow(page, "Fictional stored feed"), StringComparison.Ordinal);
        var success = SourceRow(page, "Fictional successful feed");
        Assert.Contains("2 Jan 2031, 03:04 UTC", success, StringComparison.Ordinal);
        Assert.Contains("<strong>27</strong> offers read", success, StringComparison.Ordinal);
        var failure = SourceRow(page, "Fictional throttled feed");
        Assert.Contains("2 Jan 2031, 03:04 UTC", failure, StringComparison.Ordinal);
        Assert.Contains("<strong>0</strong> offers read", failure, StringComparison.Ordinal);
        Assert.Contains("<code class=\"fetch-code\">http-status-429</code>", failure, StringComparison.Ordinal);
        Assert.DoesNotContain("Exception:", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Stack trace", page, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AnUnreadableBoardRowShowsCantBeReadAnyMoreWithoutAnOfferCountWhileOtherRowsRenderAsToday()
    {
        const string plan = """{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/api?page={page}","paging":{"start":1,"step":1,"maxPages":2},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[]}""";
        var db = await EnglishDatabaseAsync();
        var at = new DateTimeOffset(2031, 1, 2, 3, 4, 0, TimeSpan.Zero);
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            var broken = await store.AddAsync("Fictional broken board", OfferSource.BoardKind, "https://board.example.test/jobs", null, null, plan, true, default);
            var feed = await store.AddAsync("Fictional failed feed", OfferSource.RssKind, FeedUrl, null, true, default);
            var empty = await store.AddAsync("Fictional empty board", OfferSource.BoardKind, "https://board.example.test/empty", null, null, plan, true, default);
            var large = await store.AddAsync("Fictional oversized board", OfferSource.JustJoinItKind, "https://justjoin.it/api/offers/search", null, true, default);
            await store.RecordFetchResultAsync(broken.ArchiveKey, new(at, OfferSourceFetchStatus.Failed, 0, OfferSource.BoardUnreadableReason), default);
            await store.RecordFetchResultAsync(feed.ArchiveKey, new(at, OfferSourceFetchStatus.Failed, 0, "source_failed"), default);
            await store.RecordFetchResultAsync(empty.ArchiveKey, new(at, OfferSourceFetchStatus.Succeeded, 0, null), default);
            await store.RecordFetchResultAsync(large.ArchiveKey, new(at, OfferSourceFetchStatus.Failed, 0, SourceFetchFailedException.Reasons.ResponseTooLarge), default);
        }

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var response = await browser.GetAsync("/sources");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();

        var unreadable = WebUtility.HtmlDecode(SourceRow(page, "Fictional broken board"));
        Assert.Contains("Can't be read any more", unreadable, StringComparison.Ordinal);
        Assert.Contains("2 Jan 2031, 03:04 UTC", unreadable, StringComparison.Ordinal);
        Assert.Contains("<code class=\"fetch-code\">board_unreadable</code>", unreadable, StringComparison.Ordinal);
        Assert.DoesNotContain("offers read", unreadable, StringComparison.Ordinal);
        Assert.DoesNotContain("Last fetch failed", unreadable, StringComparison.Ordinal);
        var failed = WebUtility.HtmlDecode(SourceRow(page, "Fictional failed feed"));
        Assert.Contains("Last fetch failed", failed, StringComparison.Ordinal);
        Assert.Contains("<code class=\"fetch-code\">source_failed</code>", failed, StringComparison.Ordinal);
        Assert.DoesNotContain("Can't be read any more", failed, StringComparison.Ordinal);
        var zero = WebUtility.HtmlDecode(SourceRow(page, "Fictional empty board"));
        Assert.Contains("Last fetch", zero, StringComparison.Ordinal);
        Assert.Contains("<strong>0</strong> offers read", zero, StringComparison.Ordinal);
        Assert.DoesNotContain("Can't be read any more", zero, StringComparison.Ordinal);
        var tooLarge = WebUtility.HtmlDecode(SourceRow(page, "Fictional oversized board"));
        Assert.Contains("Last fetch failed", tooLarge, StringComparison.Ordinal);
        Assert.Contains("<code class=\"fetch-code\">response_too_large</code>", tooLarge, StringComparison.Ordinal);
        Assert.DoesNotContain("Can't be read any more", tooLarge, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunNowTimeoutAndRunNowFailedRowsExplainTheReasonWhileASourceFailedRowRendersAsToday()
    {
        var db = await EnglishDatabaseAsync();
        var at = new DateTimeOffset(2031, 1, 2, 3, 4, 0, TimeSpan.Zero);
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            var timedOut = await store.AddAsync("Fictional timed-out feed", OfferSource.RssKind, FeedUrl, null, true, default);
            var crashed = await store.AddAsync("Fictional crashed feed", OfferSource.RssKind, "https://feeds.example.test/crashed.xml", null, true, default);
            var failed = await store.AddAsync("Fictional failed feed", OfferSource.RssKind, "https://feeds.example.test/failed.xml", null, true, default);
            await store.RecordFetchResultAsync(timedOut.ArchiveKey, new(at, OfferSourceFetchStatus.Failed, 0, "run_now_timeout"), default);
            await store.RecordFetchResultAsync(crashed.ArchiveKey, new(at, OfferSourceFetchStatus.Failed, 0, "run_now_failed"), default);
            await store.RecordFetchResultAsync(failed.ArchiveKey, new(at, OfferSourceFetchStatus.Failed, 0, "source_failed"), default);
        }

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var response = await browser.GetAsync("/sources");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();

        const string timeoutSentence = "The run took longer than the run-now time limit and was stopped. Ask for a new run to try again.";
        const string failedSentence = "The run stopped on an unexpected error before it finished. Ask for a new run to try again.";
        var timeout = WebUtility.HtmlDecode(SourceRow(page, "Fictional timed-out feed"));
        Assert.Contains("Last fetch failed", timeout, StringComparison.Ordinal);
        Assert.Contains("<code class=\"fetch-code\">run_now_timeout</code>", timeout, StringComparison.Ordinal);
        Assert.Contains(timeoutSentence, timeout, StringComparison.Ordinal);
        Assert.DoesNotContain(failedSentence, timeout, StringComparison.Ordinal);
        var crash = WebUtility.HtmlDecode(SourceRow(page, "Fictional crashed feed"));
        Assert.Contains("Last fetch failed", crash, StringComparison.Ordinal);
        Assert.Contains("<code class=\"fetch-code\">run_now_failed</code>", crash, StringComparison.Ordinal);
        Assert.Contains(failedSentence, crash, StringComparison.Ordinal);
        Assert.DoesNotContain(timeoutSentence, crash, StringComparison.Ordinal);
        var other = WebUtility.HtmlDecode(SourceRow(page, "Fictional failed feed"));
        Assert.Contains("<code class=\"fetch-code\">source_failed</code>", other, StringComparison.Ordinal);
        Assert.DoesNotContain(timeoutSentence, other, StringComparison.Ordinal);
        Assert.DoesNotContain(failedSentence, other, StringComparison.Ordinal);
        Assert.DoesNotContain("fetch-note", other, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnExtractionStoppedRowShowsTheReasonCodeTheSentenceAndTheOffersSavedIngestionWrote()
    {
        var db = await EnglishDatabaseAsync();
        var at = new DateTimeOffset(2031, 1, 2, 3, 4, 0, TimeSpan.Zero);
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            var stopped = await store.AddAsync("Fictional stopped feed", OfferSource.RssKind, FeedUrl, null, true, default);
            await store.RecordFetchResultAsync(stopped.ArchiveKey, new(at, OfferSourceFetchStatus.Failed, 30, "extraction_stopped") { OffersSaved = 30 }, default);
        }

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var response = await browser.GetAsync("/sources");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();

        var row = WebUtility.HtmlDecode(SourceRow(page, "Fictional stopped feed"));
        Assert.Contains("Last fetch failed", row, StringComparison.Ordinal);
        Assert.Contains("<code class=\"fetch-code\">extraction_stopped</code>", row, StringComparison.Ordinal);
        Assert.Contains("Extraction stopped early: too many offers in a row failed the same way. The remaining offers wait for the next run.", row, StringComparison.Ordinal);
        Assert.Contains("fetch-note", row, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("blank_name", "Write a name.")]
    [InlineData("name_too_long", "The name is longer than 100 characters.")]
    [InlineData("unknown_website", "Add a job board by its address.")]
    [InlineData("blank_filter", "Write what you want, or leave the filter empty.")]
    [InlineData("filter_too_long", "The filter is longer than 2,000 characters.")]
    public async Task ARejectedEditKeepsTheRowAndReportsOnlySafeMessagesAndLengths(string reason, string message)
    {
        var db = await EnglishDatabaseAsync();
        var id = await SeedBoardAsync(db, VerifiedPlan("remote"));

        var before = Assert.Single(await RowsAsync(db));
        var canary = TelemetryCanary.Create();
        var name = reason switch { "blank_name" => "   ", "name_too_long" => canary.Value + new string('n', 101), _ => "Fictional edit" };
        var website = reason == "unknown_website" ? canary.Value : "Board";
        var filter = reason switch
        {
            "blank_filter" => "   ",
            "filter_too_long" => canary.Value + new string('f', 2001),
            _ => "",
        };
        var logs = new CollectingLoggerProvider();
        await using var otlp = new OtlpTestReceiver();
        await using var google = new FakeGoogle();
        using var output = new CapturedConsole();
        var setup = new FakeBoardSetup();
        await using (var factory = CreateFactory(db, google, otlp: otlp, logs: logs, boardSetup: setup))
        {
            var browser = await SignInAsync(factory, google);
            var token = await EditorTokenAsync(browser, $"/sources?edit={id}");

            using var save = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, name, BoardAddress, filter, enabled: false, id: id, website: website));
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);
            var page = await save.Content.ReadAsStringAsync();
            Assert.Contains(message, page, StringComparison.Ordinal);
            Assert.Contains("Nothing was saved.", page, StringComparison.Ordinal);
            Assert.Contains("aria-invalid=\"true\"", page, StringComparison.Ordinal);
            Assert.Contains($"name=\"Id\" value=\"{id}\"", page, StringComparison.Ordinal);
            Assert.Contains("Edit source", page, StringComparison.Ordinal);
            if (reason is "name_too_long" or "unknown_website" or "filter_too_long")
            {
                Assert.DoesNotContain(canary.Value, page, StringComparison.Ordinal);
            }

            // The server span ends just after the response is sent: wait for it while the host still runs, since a
            // span that ends after the host is disposed is never exported.
            Assert.True(await otlp.WaitUntilAsync(r => Otlp.Spans(r.Where(x => x.Path == "/v1/traces")).Any(s =>
                s.Kind == Otlp.SpanKindServer && s.Attributes.GetValueOrDefault("http.route") == "sources" && s.Attributes.GetValueOrDefault("http.request.method") == "POST")));
        }

        Assert.Empty(setup.Calls);
        var after = Assert.Single(await RowsAsync(db));
        Assert.Equal((before.Id, before.DisplayName, before.Kind, before.Url, before.Filter, before.Enabled, before.UpdatedAt),
            (after.Id, after.DisplayName, after.Kind, after.Url, after.Filter, after.Enabled, after.UpdatedAt));
        var rejection = Assert.Single(logs.Entries, e => e.Message.StartsWith("source check rejected:", StringComparison.Ordinal));
        Assert.Equal(
            [("FilterLength", (object?)filter.Length), ("NameLength", name.Length), ("Reason", reason), ("WebsiteLength", website.Length)],
            rejection.State.Where(p => p.Key != "{OriginalFormat}").OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => (p.Key, p.Value)));
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains(canary.Value, StringComparison.Ordinal));
        static IEnumerable<Otlp.DetailedLog> Rejections(IEnumerable<OtlpRequest> requests) =>
            Otlp.DetailedLogs(requests.Where(r => r.Path == "/v1/logs")).Where(l => l.Body.StartsWith("source check rejected:", StringComparison.Ordinal));
        Assert.True(await otlp.WaitUntilAsync(r => Rejections(r).Any()));
        Assert.Single(Rejections(otlp.Requests));
        canary.AssertAbsentFrom(otlp);
        canary.AssertAbsentFrom(output);
    }

    [Fact]
    public async Task ACheckAndConfirmLogOnlyLengthsCountsAndCodesNeverTheNameOrFilter()
    {
        var db = await EnglishDatabaseAsync();
        var canary = TelemetryCanary.Create();
        var name = "Fictional " + canary.Value;
        var filter = "remote " + canary.Value;
        var model = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(JsonSerializer.Serialize(new
        {
            criteria = new[] { new { kind = "WorkMode", description = "Remote only", salary = (object?)null, board_field = (object?)null } },
            unusable = new[] { canary.Value },
        })));
        var logs = new CollectingLoggerProvider();
        await using var otlp = new OtlpTestReceiver();
        await using var google = new FakeGoogle();
        using var output = new CapturedConsole();
        await using (var factory = CreateFactory(db, google, otlp: otlp, logs: logs, model: model, boardSetup: new FakeBoardSetup()))
        {
            var browser = await SignInAsync(factory, google);
            var token = await EditorTokenAsync(browser, "/sources");
            using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, name, BoardAddress, filter));
            var pending = Hidden(EditorForm(await check.Content.ReadAsStringAsync()), "PendingSetup");
            using var confirm = await browser.PostFormAsync("/sources", BoardFields(token, name, BoardAddress, filter, pending: pending));
            Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        }

        Assert.Single(await RowsAsync(db));
        var checkedEntry = Assert.Single(logs.Entries, e => e.Message.StartsWith("board set up:", StringComparison.Ordinal));
        Assert.Equal(
            [("AddressLength", (object?)BoardAddress.Length), ("AppliedCount", 1), ("CriteriaCount", 1), ("FilterLength", filter.Length), ("SampleCount", 3), ("WarningCount", 0)],
            checkedEntry.State.Where(p => p.Key != "{OriginalFormat}").OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => (p.Key, p.Value)));
        var saved = Assert.Single(logs.Entries, e => e.Message.StartsWith("source saved:", StringComparison.Ordinal));
        Assert.Equal(
            ["CriteriaCount", "FilterLength", "Id", "Kind", "NameLength", "RunNow"],
            saved.State.Where(p => p.Key != "{OriginalFormat}").Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains(canary.Value, StringComparison.Ordinal)
            || e.State.Any(p => p.Value?.ToString()?.Contains(canary.Value, StringComparison.Ordinal) == true));
        Assert.True(await otlp.WaitUntilAsync(r => Otlp.DetailedLogs(r.Where(x => x.Path == "/v1/logs")).Any(l => l.Body.StartsWith("source saved:", StringComparison.Ordinal))));
        canary.AssertAbsentFrom(otlp);
        canary.AssertAbsentFrom(output);
    }

    [Fact]
    public async Task AFailedCheckLogsOnlyItsReasonCodeAndLengths()
    {
        var db = await EnglishDatabaseAsync();
        var canary = TelemetryCanary.Create();
        var model = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Throw(new LlmRequestFailedException(500, canary.Value)));
        var logs = new CollectingLoggerProvider();
        await using var otlp = new OtlpTestReceiver();
        await using var google = new FakeGoogle();
        using var output = new CapturedConsole();
        await using (var factory = CreateFactory(db, google, otlp: otlp, logs: logs, model: model, boardSetup: new FakeBoardSetup()))
        {
            var browser = await SignInAsync(factory, google);
            var token = await EditorTokenAsync(browser, "/sources");
            using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional " + canary.Value, BoardAddress, "remote " + canary.Value));
            Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        }

        var failed = Assert.Single(logs.Entries, e => e.Message.StartsWith("source filter check failed:", StringComparison.Ordinal));
        Assert.Contains(failed.State, p => p.Key == "Reason" && (string?)p.Value == SourceFilterFailures.RequestFailed);
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains(canary.Value, StringComparison.Ordinal));
        Assert.True(await otlp.WaitUntilAsync(r => Otlp.DetailedLogs(r.Where(x => x.Path == "/v1/logs")).Any(l => l.Body.StartsWith("source filter check failed:", StringComparison.Ordinal))));
        canary.AssertAbsentFrom(otlp);
        canary.AssertAbsentFrom(output);
    }

    [Fact]
    public async Task SignedOutAndNonOwnerVisitorsAreSentToSignInWithoutSourceQueries()
    {
        var db = await EnglishDatabaseAsync();
        var id = await SeedAsync(db);
        var sql = new CountingCommandInterceptor();
        var model = FilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, sql, model: model);
        var anonymous = CreateBrowser(factory);
        var stranger = CreateBrowser(factory);
        var signIn = await GoogleSignIn.RunAsync(stranger, google, "stranger@example.test");
        using var callback = signIn.Callback;
        Assert.Equal("/denied", callback.Headers.Location?.OriginalString);
        KeyValuePair<string, string>[] idField = [new("Id", id.ToString(CultureInfo.InvariantCulture))];

        foreach (var browser in new[] { anonymous, stranger })
        {
            using var get = await browser.GetAsync("/sources");
            using var edit = await browser.GetAsync($"/sources?edit={id}");
            using var check = await browser.PostFormAsync("/sources?handler=Check", Fields("", "Fictional unauthorized edit", "Board", PolishFilter, id: id));
            using var save = await browser.PostFormAsync("/sources", Fields("", "Fictional unauthorized edit", "Board", "", id: id));
            using var toggle = await browser.PostFormAsync("/sources?handler=Toggle", idField);
            using var remove = await browser.PostFormAsync("/sources?handler=Delete", idField);
            using var runNow = await browser.PostFormAsync("/sources?handler=RunNow", idField);
            using var cancelRun = await browser.PostFormAsync("/sources?handler=CancelRun", idField);
            using var board = await browser.GetAsync("/sources?handler=Board");
            using var batch = await browser.PostFormAsync("/sources?handler=Batch", [new("BatchAddresses", "https://fictional.example.test/jobs"), new("FilterChoice", "none")]);
            using var batchStatus = await browser.GetAsync("/sources?handler=BatchStatus&batch=x");
            using var batchPage = await browser.GetAsync("/sources?batch=x");
            foreach (var response in new[] { get, edit, check, save, toggle, remove, runNow, cancelRun, board, batch, batchStatus, batchPage })
            {
                Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
                Assert.Equal("/signin?ReturnUrl=%2Fsources", response.Headers.Location?.OriginalString);
                var body = await response.Content.ReadAsStringAsync();
                Assert.DoesNotContain("Fictional stored feed", body, StringComparison.Ordinal);
                Assert.DoesNotContain(FeedUrl, body, StringComparison.Ordinal);
                Assert.DoesNotContain("Never fetched", body, StringComparison.Ordinal);
            }
        }

        Assert.Equal(0, sql.Count);
        Assert.Empty(model.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnerPostsWithoutAValidAntiforgeryTokenLeaveSourcesUnchanged(bool sendInvalidToken)
    {
        var db = await EnglishDatabaseAsync();
        var id = await SeedAsync(db);
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            Assert.True(await new OfferSourceStore(context).RequestRunAsync(id, default));
        }

        var before = Assert.Single(await RowsAsync(db));
        var model = FilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");
        var invalid = token + "-invalid";
        var saveFields = Fields(invalid, "Fictional unauthorized edit", "Board", "", enabled: false);
        var checkFields = Fields(invalid, "Fictional unauthorized edit", "Board", PolishFilter);
        List<KeyValuePair<string, string>> idFields = [new("Id", id.ToString(CultureInfo.InvariantCulture))];
        if (sendInvalidToken)
        {
            idFields.Add(new("__RequestVerificationToken", invalid));
        }
        else
        {
            saveFields.RemoveAt(0);
            checkFields.RemoveAt(0);
        }

        using var save = await browser.PostFormAsync("/sources", saveFields);
        using var check = await browser.PostFormAsync("/sources?handler=Check", checkFields);
        using var toggle = await browser.PostFormAsync("/sources?handler=Toggle", idFields);
        using var delete = await browser.PostFormAsync("/sources?handler=Delete", idFields);
        using var runNow = await browser.PostFormAsync("/sources?handler=RunNow", idFields);
        using var cancelRun = await browser.PostFormAsync("/sources?handler=CancelRun", idFields);
        List<KeyValuePair<string, string>> batchFields = [new("BatchAddresses", "https://fictional.example.test/jobs"), new("FilterChoice", "none"), new("BatchEnabled", "true")];
        if (sendInvalidToken)
        {
            batchFields.Add(new("__RequestVerificationToken", invalid));
        }

        using var batch = await browser.PostFormAsync("/sources?handler=Batch", batchFields);

        foreach (var response in new[] { save, check, toggle, delete, runNow, cancelRun, batch })
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        Assert.Null(batch.Headers.Location);

        var after = Assert.Single(await RowsAsync(db));
        Assert.Equal((before.Id, before.DisplayName, before.Enabled, before.UpdatedAt), (after.Id, after.DisplayName, after.Enabled, after.UpdatedAt));
        Assert.NotNull(after.RunRequestedAt);
        Assert.Equal(before.RunRequestedAt, after.RunRequestedAt);
        Assert.Equal(before.RunStage, after.RunStage);
        Assert.Empty(model.Calls);
    }

    [Fact]
    public async Task EveryHandlerReturns503BeforeTheSourcesMigrationWithoutQueryingSources()
    {
        var db = await postgres.CreateDatabaseMigratedToAsync("AddCvVersions");
        var sql = new CountingCommandInterceptor();
        var model = FilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, sql, model: model);
        var browser = await SignInAsync(factory, google);
        using var otherPage = await browser.GetAsync("/digests/latest");
        var token = Token(await otherPage.Content.ReadAsStringAsync());
        var before = sql.Count;
        KeyValuePair<string, string>[] idFields = [new("__RequestVerificationToken", token), new("Id", "1")];

        using var list = await browser.GetAsync("/sources");
        using var board = await browser.GetAsync("/sources?handler=Board");
        using var check = await browser.PostFormAsync("/sources?handler=Check", Fields(token, "Fictional new board", "Board", PolishFilter));
        using var save = await browser.PostFormAsync("/sources", Fields(token, "Fictional new board", "Board", ""));
        using var toggle = await browser.PostFormAsync("/sources?handler=Toggle", idFields);
        using var delete = await browser.PostFormAsync("/sources?handler=Delete", idFields);
        using var runNow = await browser.PostFormAsync("/sources?handler=RunNow", idFields);
        using var cancelRun = await browser.PostFormAsync("/sources?handler=CancelRun", idFields);
        using var batch = await browser.PostFormAsync("/sources?handler=Batch", [new("__RequestVerificationToken", token), new("BatchAddresses", "https://fictional.example.test/jobs"), new("FilterChoice", "none")]);
        using var batchStatus = await browser.GetAsync("/sources?handler=BatchStatus&batch=x");

        foreach (var response in new[] { list, board, check, save, toggle, delete, runNow, cancelRun, batch, batchStatus })
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }

        Assert.Equal(before, sql.Count);
        Assert.Empty(model.Calls);
    }

    /// <summary>A migrated database whose stored language is English, so /sources shows its English texts.</summary>
    private async Task<string> EnglishDatabaseAsync()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SourceFilterAllowanceSeeds.SeedApprovalAsync(db, SourceFilterAllowanceSeeds.Ample);
        return db;
    }

    /// <summary>A migrated database whose stored language is Polish.</summary>
    private async Task<string> PolishDatabaseAsync()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "pl");
        await SourceFilterAllowanceSeeds.SeedApprovalAsync(db, SourceFilterAllowanceSeeds.Ample);
        return db;
    }

    private static string MainContent(string page)
    {
        var start = page.IndexOf("<main", StringComparison.Ordinal);
        var end = page.IndexOf("</main>", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "the page has no <main>");
        return page[start..end];
    }

    /// <summary>A fake source-filter model that reads every sentence as remote only, B2B and at least 100 PLN per hour.</summary>
    private static ScriptedChatClient FilterModel() =>
        new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("""
            {"criteria":[
              {"kind":"WorkMode","description":"Remote only","salary":null,"board_field":null},
              {"kind":"Contract","description":"B2B contract","salary":null,"board_field":null},
              {"kind":"SalaryFloor","description":"At least 100 PLN per hour","salary":{"amount":100,"currency":"PLN","period":"Hour"},"board_field":null}
            ],"unusable":[]}
            """));

    private static async Task<long> SeedAsync(string db)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        var source = await new OfferSourceStore(context).AddAsync("Fictional stored feed", "Rss", FeedUrl, null, true, default);
        return source.Id;
    }

    private static List<KeyValuePair<string, string>> Fields(
        string token, string name, string website, string filter, bool enabled = true, bool runNow = false, long? id = null,
        string? checkedFilter = null, string? criteria = null)
    {
        List<KeyValuePair<string, string>> fields = [new("__RequestVerificationToken", token), new("Name", name), new("Website", website), new("Filter", filter)];
        if (enabled)
        {
            fields.Add(new("Enabled", "true"));
        }

        if (runNow)
        {
            fields.Add(new("RunNow", "true"));
        }

        if (id is { } sourceId)
        {
            fields.Add(new("Id", sourceId.ToString(CultureInfo.InvariantCulture)));
        }

        if (checkedFilter is not null)
        {
            fields.Add(new("CheckedFilter", checkedFilter));
        }

        if (criteria is not null)
        {
            fields.Add(new("Criteria", criteria));
        }

        return fields;
    }

    private static string Hidden(string form, string name)
    {
        var field = Regex.Match(form, $"<input type=\"hidden\" name=\"{name}\" value=\"(?<value>[^\"]*)\"");
        Assert.True(field.Success, $"No hidden {name} field in the form.");
        return WebUtility.HtmlDecode(field.Groups["value"].Value);
    }

    private static async Task<string> EditorTokenAsync(TestBrowser browser, string path)
    {
        using var response = await browser.GetAsync(path);
        return Token(EditorForm(await response.Content.ReadAsStringAsync()));
    }

    private static string EditorForm(string page)
    {
        var form = Assert.Single(Forms().Matches(page), m => m.Groups["action"].Value == "/sources");
        return form.Groups["body"].Value;
    }

    private static async Task<IReadOnlyList<OfferSource>> RowsAsync(string db)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        return await new OfferSourceStore(context).ListAsync(default);
    }

    private static string SourceRow(string page, string name) =>
        Assert.Single(SourceRows().Matches(page), m => m.Value.Contains($">{name}</h3>", StringComparison.Ordinal)).Value;

    [GeneratedRegex("<li class=\"source[ \"].*?</li>\\s*(?=<li class=\"source|</ul>\\s*</section>)", RegexOptions.Singleline)]
    private static partial Regex SourceRows();

    [GeneratedRegex("<input type=\"radio\" name=\"Website\" value=\"(?<value>[^\"]+)\"")]
    private static partial Regex WebsiteRadios();

    private static string FormToken(string page, string action)
    {
        var form = Assert.Single(Forms().Matches(page), m => m.Groups["action"].Value == action);
        return Token(form.Groups["body"].Value);
    }

    private static string Token(string html)
    {
        var field = AntiforgeryField().Match(html);
        Assert.True(field.Success, "No antiforgery field in the response or form.");
        return WebUtility.HtmlDecode(field.Groups["value"].Value);
    }

    [GeneratedRegex("<form[^>]*action=\"(?<action>[^\"]+)\"[^>]*>(?<body>.*?)</form>", RegexOptions.Singleline)]
    private static partial Regex Forms();

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<value>[^\"]+)\"")]
    private static partial Regex AntiforgeryField();

    private static async Task<TestBrowser> SignInAsync(WebApplicationFactory<Program> factory, FakeGoogle google)
    {
        var browser = CreateBrowser(factory);
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        return browser;
    }

    private static TestBrowser CreateBrowser(WebApplicationFactory<Program> factory) =>
        new(factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri("https://localhost"),
        }));

    private static WebApplicationFactory<Program> CreateFactory(
        string db, FakeGoogle google, CountingCommandInterceptor? sql = null, OtlpTestReceiver? otlp = null, CollectingLoggerProvider? logs = null,
        ScriptedChatClient? model = null, FakeBoardSetup? boardSetup = null,
        IReadOnlyDictionary<string, string?>? extraSettings = null, Action<IServiceCollection>? extraServices = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:JobRadar", db);
            var settings = PrivateDataTestSettings.Open();
            settings["ConnectionStrings:JobRadar"] = db;
            settings[TelemetryTestSettings.OtlpEndpoint] = otlp?.BaseUrl ?? string.Empty;
            settings[CostApprovals.RailwayEnvironmentSetting] = SourceFilterAllowanceSeeds.Environment;
            foreach (var (key, value) in extraSettings ?? new Dictionary<string, string?>())
            {
                settings[key] = value;
            }

            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings)));
            builder.ConfigureLogging(logging =>
            {
                logging.SetMinimumLevel(LogLevel.Information);
                if (logs is not null)
                {
                    logging.AddProvider(logs);
                }
            });
            builder.ConfigureTestServices(services =>
            {
                google.AttachTo(services);
                if (sql is not null)
                {
                    services.ConfigureDbContext<OfferDbContext>(options => options.AddInterceptors(sql));
                }

                if (model is not null)
                {
                    services.AddKeyedSingleton<IChatClient>(LlmSteps.SourceFilter, model);
                }

                if (boardSetup is not null)
                {
                    services.AddSingleton<IBoardSetupService>(boardSetup);
                }

                extraServices?.Invoke(services);
            });
        });
}
