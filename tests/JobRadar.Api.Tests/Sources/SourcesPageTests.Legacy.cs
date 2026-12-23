using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Api.Tests.Sources;

/// <summary>
/// /sources adds only a job board by its address (#364): a posted justjoin.it or No Fluff Jobs website is refused, and
/// existing justjoin.it and No Fluff Jobs rows are older rows, listed and removable but never edited or toggled.
/// </summary>
public sealed partial class SourcesPageTests
{
    private const string JustJoinItUrl = "https://justjoin.it/api/offers/search";
    private const string NoFluffJobsUrl = "https://nofluffjobs.com/api/posting";

    public static TheoryData<string, string, bool> RemovedWebsites => new()
    {
        { "/sources", "JustJoinIt", false },
        { "/sources", "NoFluffJobs", true },
        { "/sources", "justjoinit", false },
        { "/sources?handler=Check", "JustJoinIt", true },
        { "/sources?handler=Check", "NoFluffJobs", false },
        { "/sources?handler=Check", "justjoinit", true },
    };

    [Theory]
    [MemberData(nameof(RemovedWebsites))]
    public async Task APostedJustJoinItOrNoFluffJobsWebsiteIsRefusedAsUnknownAndSavesNothingWithoutAModelCall(string action, string website, bool withFilter)
    {
        var db = await EnglishDatabaseAsync();
        var model = FilterModel();
        var setup = new FakeBoardSetup();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var response = await browser.PostFormAsync(action, Fields(token, "Fictional remote", website, withFilter ? PolishFilter : ""));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();
        var form = EditorForm(page);
        Assert.Contains("<p class=\"form-error\" id=\"website-error\" role=\"alert\">", form, StringComparison.Ordinal);
        Assert.Contains("Add a job board by its address.", form, StringComparison.Ordinal);
        Assert.Contains("Nothing was saved.", page, StringComparison.Ordinal);
        Assert.Contains("<input type=\"hidden\" name=\"Website\" value=\"Board\">", form, StringComparison.Ordinal);
        Assert.Empty(await RowsAsync(db));
        Assert.Empty(await SavedFiltersAsync(db));
        Assert.Empty(model.Calls);
        Assert.Empty(setup.Calls);
    }

    [Fact]
    public async Task InPolishAPostedJustJoinItWebsiteIsRefusedWithThePolishText()
    {
        var db = await PolishDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel());
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var save = await browser.PostFormAsync("/sources", Fields(token, "Fikcyjne", "JustJoinIt", ""));
        using var check = await browser.PostFormAsync("/sources?handler=Check", Fields(token, "Fikcyjne", "NoFluffJobs", PolishFilter));

        foreach (var response in new[] { save, check })
        {
            var form = WebUtility.HtmlDecode(EditorForm(await response.Content.ReadAsStringAsync()));
            Assert.Contains("Dodaj portal po jego adresie.", form, StringComparison.Ordinal);
            Assert.DoesNotContain("Add a job board by its address.", form, StringComparison.Ordinal);
        }

        Assert.Empty(await RowsAsync(db));
    }

    [Fact]
    public async Task JustJoinItAndNoFluffJobsRowsAreListedAsOlderRowsWithTheirUrlAndRemoveButNoEditOrToggle()
    {
        var db = await EnglishDatabaseAsync();
        var (jjit, nfj) = await SeedLegacyBoardsAsync(db);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);

        using var page = await browser.GetAsync("/sources");
        using var board = await browser.GetAsync("/sources?handler=Board");

        foreach (var response in new[] { page, board })
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var html = await response.Content.ReadAsStringAsync();
            foreach (var (name, id, label, url) in new[] { ("Fictional JJIT search", jjit, "justjoin.it", JustJoinItUrl), ("Fictional NFJ search", nfj, "No Fluff Jobs", NoFluffJobsUrl) })
            {
                var row = WebUtility.HtmlDecode(SourceRow(html, name));
                Assert.Contains(label, row, StringComparison.Ordinal);
                Assert.Contains("<span class=\"legacy-tag\">· older source, can't be edited</span>", row, StringComparison.Ordinal);
                Assert.Contains($"<dd>{url}</dd>", row, StringComparison.Ordinal);
                Assert.Contains("action=\"/sources?handler=Delete\"", row, StringComparison.Ordinal);
                Assert.Contains($"name=\"Id\" value=\"{id}\"", row, StringComparison.Ordinal);
                Assert.DoesNotContain("?edit=", row, StringComparison.Ordinal);
                Assert.DoesNotContain("handler=Toggle", row, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task OpeningAJustJoinItOrNoFluffJobsRowForEditIsNotFoundAndTheListMarksNoRowAsEdited()
    {
        var db = await EnglishDatabaseAsync();
        var (jjit, nfj) = await SeedLegacyBoardsAsync(db);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);

        foreach (var id in new[] { jjit, nfj })
        {
            using var edit = await browser.GetAsync($"/sources?edit={id}");
            using var board = await browser.GetAsync($"/sources?handler=Board&edit={id}");

            Assert.Equal(HttpStatusCode.NotFound, edit.StatusCode);
            Assert.Equal(HttpStatusCode.OK, board.StatusCode);
            var fragment = await board.Content.ReadAsStringAsync();
            Assert.DoesNotContain("aria-current=\"true\"", fragment, StringComparison.Ordinal);
            Assert.Contains("data-board-url=\"/sources?handler=Board\"", fragment, StringComparison.Ordinal);
        }
    }

    public static TheoryData<string, string> LegacyPosts => new()
    {
        { "JustJoinIt", "save" },
        { "JustJoinIt", "check" },
        { "JustJoinIt", "board-confirm" },
        { "NoFluffJobs", "save" },
        { "NoFluffJobs", "check" },
        { "NoFluffJobs", "board-confirm" },
    };

    [Theory]
    [MemberData(nameof(LegacyPosts))]
    public async Task ASaveOrCheckWithTheIdOfAJustJoinItOrNoFluffJobsRowIsRefusedAsLegacyAndLeavesTheRowUnchanged(string kind, string post)
    {
        var db = await EnglishDatabaseAsync();
        var (jjit, nfj) = await SeedLegacyBoardsAsync(db);
        var id = kind == "JustJoinIt" ? jjit : nfj;
        var before = Assert.Single(await RowsAsync(db), r => r.Id == id);
        var setup = new FakeBoardSetup();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        HttpResponseMessage response;
        if (post == "board-confirm")
        {
            // A valid pending setup of a new board, posted with the older row's id.
            using var setUp = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional board", BoardAddress, ""));
            var pending = Hidden(EditorForm(await setUp.Content.ReadAsStringAsync()), "PendingSetup");
            response = await browser.PostFormAsync("/sources", BoardFields(token, "Fictional renamed", BoardAddress, "", id: id, pending: pending));
        }
        else
        {
            response = await browser.PostFormAsync(post == "check" ? "/sources?handler=Check" : "/sources", Fields(token, "Fictional renamed", kind, post == "check" ? PolishFilter : "", enabled: false, id: id));
        }

        using (response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var form = WebUtility.HtmlDecode(EditorForm(await response.Content.ReadAsStringAsync()));
            Assert.Contains("<p class=\"form-error\" id=\"website-error\" role=\"alert\">", form, StringComparison.Ordinal);
            Assert.Contains("An older source can't be edited. Remove it in the list.", form, StringComparison.Ordinal);
        }

        var after = Assert.Single(await RowsAsync(db), r => r.Id == id);
        Assert.Equal((before.DisplayName, before.Kind, before.Url, before.ArchiveKey, before.Enabled, before.UpdatedAt),
            (after.DisplayName, after.Kind, after.Url, after.ArchiveKey, after.Enabled, after.UpdatedAt));
        Assert.Equal(2, (await RowsAsync(db)).Count);
    }

    [Fact]
    public async Task RemovingAJustJoinItAndANoFluffJobsRowDeletesThemButKeepsTheirArchivedOffers()
    {
        var db = await EnglishDatabaseAsync();
        var (jjit, nfj) = await SeedLegacyBoardsAsync(db);
        foreach (var row in await RowsAsync(db))
        {
            await SeedRawOfferAsync(db, row.ArchiveKey);
        }

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var list = await browser.GetAsync("/sources");
        var token = FormToken(SourceRow(await list.Content.ReadAsStringAsync(), "Fictional JJIT search"), "/sources?handler=Delete");

        foreach (var (id, name) in new[] { (jjit, "Fictional JJIT search"), (nfj, "Fictional NFJ search") })
        {
            using var remove = await browser.PostFormAsync("/sources?handler=Delete", [new("__RequestVerificationToken", token), new("Id", id.ToString(CultureInfo.InvariantCulture))]);

            Assert.Equal(HttpStatusCode.OK, remove.StatusCode);
            var page = await remove.Content.ReadAsStringAsync();
            Assert.Contains("Previously archived offers are kept.", page, StringComparison.Ordinal);
            Assert.DoesNotContain($">{name}</h3>", page, StringComparison.Ordinal);
            Assert.DoesNotContain(await RowsAsync(db), r => r.Id == id);
        }

        Assert.Empty(await RowsAsync(db));
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.Equal(2, await context.RawOffers.CountAsync());
    }

    [Fact]
    public async Task ToggleFlipsOnlyAnRssRowAndIsNotFoundForJustJoinItNoFluffJobsAndBoardRows()
    {
        var db = await EnglishDatabaseAsync();
        var rss = await SeedAsync(db);
        var (jjit, nfj) = await SeedLegacyBoardsAsync(db);
        var board = await SeedBoardAsync(db, VerifiedPlan("remote"));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var list = await browser.GetAsync("/sources");
        var token = FormToken(SourceRow(await list.Content.ReadAsStringAsync(), "Fictional stored feed"), "/sources?handler=Toggle");

        foreach (var id in new[] { rss, jjit, nfj, board })
        {
            using var toggle = await browser.PostFormAsync("/sources?handler=Toggle", [new("__RequestVerificationToken", token), new("Id", id.ToString(CultureInfo.InvariantCulture))]);
            Assert.Equal(id == rss ? HttpStatusCode.OK : HttpStatusCode.NotFound, toggle.StatusCode);
        }

        var rows = await RowsAsync(db);
        Assert.False(Assert.Single(rows, r => r.Id == rss).Enabled);
        Assert.All(rows.Where(r => r.Id != rss), r => Assert.True(r.Enabled));
    }

    /// <summary>A justjoin.it and a No Fluff Jobs row, as the removed editor saved them.</summary>
    private static async Task<(long JustJoinIt, long NoFluffJobs)> SeedLegacyBoardsAsync(string db)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        var store = new OfferSourceStore(context);
        var jjit = await store.AddAsync("Fictional JJIT search", OfferSource.JustJoinItKind, JustJoinItUrl, null, true, default);
        var nfj = await store.AddAsync("Fictional NFJ search", OfferSource.NoFluffJobsKind, NoFluffJobsUrl, null, true, default);
        return (jjit.Id, nfj.Id);
    }

    private static async Task SeedRawOfferAsync(string db, string archiveKey)
    {
        var payload = $$"""{ "externalId": "{{archiveKey}}-1", "content": "Made-up offer for tests." }""";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        await using var context = PostgresContainerFixture.NewContext(db);
        await new RawOfferStore(context).SaveAsync(new RawOffer(archiveKey, archiveKey + "-1", DateTimeOffset.UtcNow, payload, hash), default);
    }
}
