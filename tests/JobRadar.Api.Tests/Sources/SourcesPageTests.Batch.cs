using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using JobRadar.Api.Sources;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace JobRadar.Api.Tests.Sources;

/// <summary>/sources: the 'Add several boards' form, its Batch post and the per-address summary panel (#362).</summary>
public sealed partial class SourcesPageTests
{
    private const string NewBatchAddress = "https://careers.northwind.example.test/jobs";
    private const string DuplicateAddress = "https://dup.example.test/jobs";
    private const string FtpAddress = "ftp://bad.example.test/jobs";

    [Fact]
    public async Task TheOwnerSeesTheAddSeveralBoardsFormWithSavedFiltersNoFilterAndEnabledNextToTheUnchangedEditor()
    {
        var db = await EnglishDatabaseAsync();
        var filterId = await SeedSavedFilterAsync(db, "Fictional remote");
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);

        using var response = await browser.GetAsync("/sources");

        var page = await response.Content.ReadAsStringAsync();
        var form = BatchForm(page);
        Assert.NotEmpty(Token(form));
        Assert.Contains("Add several boards", form, StringComparison.Ordinal);
        Assert.Matches("<textarea[^>]*name=\"BatchAddresses\"", form);
        Assert.Equal([filterId.ToString(CultureInfo.InvariantCulture), "new", "none"], ChoiceValues().Matches(form).Select(m => m.Groups["value"].Value));
        Assert.Contains(">Fictional remote</span>", form, StringComparison.Ordinal);
        Assert.Matches("<input type=\"checkbox\" name=\"BatchEnabled\" value=\"true\" checked=\"checked\"", form);
        Assert.Contains("Set up these boards</button>", form, StringComparison.Ordinal);
        var editor = EditorForm(page);
        Assert.Contains("value=\"new\" id=\"choice-new\" checked=\"checked\"", editor, StringComparison.Ordinal);
        Assert.Matches("<input[^>]*name=\"Address\"", editor);
    }

    [Fact]
    public async Task ThreeAddressesWithASavedFilterGiveOneAddedOneDuplicateAndOneInvalidShownByHost()
    {
        var db = await EnglishDatabaseAsync();
        var filterId = await SeedSavedFilterAsync(db, "Fictional remote");
        await SeedBoardAtAsync(db, "Fictional duplicate board", DuplicateAddress);
        var setup = new FakeBoardSetup();
        var model = FilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await BatchTokenAsync(browser);

        using var post = await browser.PostFormAsync("/sources?handler=Batch", BatchFields(token, $"{NewBatchAddress}\n{DuplicateAddress}\n{FtpAddress}", filterId.ToString(CultureInfo.InvariantCulture)));

        Assert.True(post.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.SeeOther, $"Expected a redirect, got {post.StatusCode}");
        var location = Assert.IsType<Uri>(post.Headers.Location).OriginalString;
        Assert.StartsWith("/sources?batch=", location, StringComparison.Ordinal);
        var panel = await FinishedPanelAsync(browser, location["/sources?batch=".Length..]);
        Assert.Equal(
            [("careers.northwind.example.test", "added"), ("dup.example.test", "duplicate"), ("bad.example.test", "invalid")],
            BatchRows().Matches(panel).Select(m => (m.Groups["host"].Value, m.Groups["status"].Value)));
        Assert.Equal([("added", "1"), ("skipped as duplicate", "1"), ("invalid", "1"), ("setup failed", "0")], Totals(panel));
        Assert.DoesNotContain("https://", panel, StringComparison.Ordinal);
        Assert.DoesNotContain("ftp://", panel, StringComparison.Ordinal);
        Assert.DoesNotContain("/jobs", panel, StringComparison.Ordinal);
        Assert.DoesNotContain("data-batch-url", panel, StringComparison.Ordinal);
        Assert.Equal(NewBatchAddress, Assert.Single(setup.Calls).AbsoluteUri);
        Assert.Equal(RemoteConfirmed.ToJson(), Assert.Single(setup.Criteria).ToJson());
        Assert.Empty(model.Calls);

        using var reload = await browser.GetAsync(location);
        var page = await reload.Content.ReadAsStringAsync();
        Assert.Contains("id=\"batch-status\"", page, StringComparison.Ordinal);
        Assert.Equal([("added", "1"), ("skipped as duplicate", "1"), ("invalid", "1"), ("setup failed", "0")], Totals(BatchPanel(page)));
    }

    [Fact]
    public async Task ABatchAddedRowIsListedWithTheSavedFilterAndCanBeRunEditedAndDeletedOnItsOwn()
    {
        var db = await EnglishDatabaseAsync();
        var filterId = await SeedSavedFilterAsync(db, "Fictional remote");
        await SeedBoardAtAsync(db, "Fictional duplicate board", DuplicateAddress);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: new FakeBoardSetup());
        var browser = await SignInAsync(factory, google);
        var token = await BatchTokenAsync(browser);
        using var post = await browser.PostFormAsync("/sources?handler=Batch", BatchFields(token, $"{NewBatchAddress}\n{DuplicateAddress}", filterId.ToString(CultureInfo.InvariantCulture)));
        await FinishedPanelAsync(browser, BatchId(post));

        using var reload = await browser.GetAsync("/sources");

        var page = await reload.Content.ReadAsStringAsync();
        var rows = await RowsAsync(db);
        var added = Assert.Single(rows, r => r.Url == NewBatchAddress);
        var other = Assert.Single(rows, r => r.Url == DuplicateAddress);
        Assert.Equal(((long?)filterId, RemoteSentence), (added.FilterId, added.Filter));
        var row = SourceRow(page, added.DisplayName);
        Assert.Contains(RemoteSentence, WebUtility.HtmlDecode(row), StringComparison.Ordinal);
        Assert.Contains($"href=\"/sources?edit={added.Id}#editor\"", row, StringComparison.Ordinal);
        Assert.Contains("action=\"/sources?handler=Delete\"", row, StringComparison.Ordinal);
        Assert.Contains("action=\"/sources?handler=RunNow\"", row, StringComparison.Ordinal);

        List<KeyValuePair<string, string>> idFields = [new("__RequestVerificationToken", token), new("Id", added.Id.ToString(CultureInfo.InvariantCulture))];
        using var runNow = await browser.PostFormAsync("/sources?handler=RunNow", idFields);
        Assert.Equal(HttpStatusCode.OK, runNow.StatusCode);
        var afterRun = await RowsAsync(db);
        Assert.NotNull(afterRun.Single(r => r.Id == added.Id).RunRequestedAt);
        Assert.Null(afterRun.Single(r => r.Id == other.Id).RunRequestedAt);

        using var edit = await browser.GetAsync($"/sources?edit={added.Id}");
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        Assert.Contains($"<input type=\"hidden\" name=\"Id\" value=\"{added.Id}\">", EditorForm(await edit.Content.ReadAsStringAsync()), StringComparison.Ordinal);

        using var delete = await browser.PostFormAsync("/sources?handler=Delete", idFields);
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        var remaining = Assert.Single(await RowsAsync(db));
        Assert.Equal((other.Id, other.UpdatedAt), (remaining.Id, remaining.UpdatedAt));
    }

    [Fact]
    public async Task ABatchWithNoFilterSetsUpWithEmptyCriteriaAndSavesTheRowWithoutAFilter()
    {
        var db = await EnglishDatabaseAsync();
        var setup = new FakeBoardSetup();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await BatchTokenAsync(browser);

        using var post = await browser.PostFormAsync("/sources?handler=Batch", BatchFields(token, NewBatchAddress, "none"));
        await FinishedPanelAsync(browser, BatchId(post));

        Assert.Empty(Assert.Single(setup.Criteria).Criteria);
        var row = Assert.Single(await RowsAsync(db));
        Assert.Equal(((long?)null, (string?)null, (string?)null), (row.FilterId, row.Filter, row.Criteria));
        using var reload = await browser.GetAsync("/sources");
        Assert.Contains("No filter · the whole board", WebUtility.HtmlDecode(SourceRow(await reload.Content.ReadAsStringAsync(), row.DisplayName)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABatchWithEnabledOffSavesTheRowDisabled()
    {
        var db = await EnglishDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: new FakeBoardSetup());
        var browser = await SignInAsync(factory, google);
        var token = await BatchTokenAsync(browser);

        using var post = await browser.PostFormAsync("/sources?handler=Batch", BatchFields(token, NewBatchAddress, "none", enabled: false));
        await FinishedPanelAsync(browser, BatchId(post));

        Assert.False(Assert.Single(await RowsAsync(db)).Enabled);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("abc")]
    public async Task ABatchWithAnUnknownSavedFilterIsRefusedOnTheBatchFormAndStartsNothing(string choice)
    {
        var db = await EnglishDatabaseAsync();
        var filterId = await SeedSavedFilterAsync(db, "Fictional remote");
        var setup = new FakeBoardSetup();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await BatchTokenAsync(browser);
        var posted = choice == "missing" ? (filterId + 1000).ToString(CultureInfo.InvariantCulture) : choice;

        using var post = await browser.PostFormAsync("/sources?handler=Batch", BatchFields(token, NewBatchAddress, posted));

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        var page = await post.Content.ReadAsStringAsync();
        Assert.Contains("That saved filter no longer exists. Choose another one.", BatchForm(page), StringComparison.Ordinal);
        Assert.DoesNotContain("That saved filter no longer exists.", EditorForm(page), StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"batch-status\"", page, StringComparison.Ordinal);
        await Task.Delay(200);
        Assert.Empty(setup.Calls);
        Assert.Empty(await RowsAsync(db));
    }

    [Fact]
    public async Task MoreThanTwentyAddressesAreRefusedOnTheTextareaAndStartNothing()
    {
        var db = await EnglishDatabaseAsync();
        var setup = new FakeBoardSetup();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await BatchTokenAsync(browser);
        var lines = string.Join('\n', Enumerable.Range(1, 21).Select(i => $"https://board{i}.example.test/jobs"));

        using var post = await browser.PostFormAsync("/sources?handler=Batch", BatchFields(token, lines, "none"));

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        var page = await post.Content.ReadAsStringAsync();
        var form = WebUtility.HtmlDecode(BatchForm(page));
        Assert.Contains("That is 21 addresses. Add at most 20 at once", form, StringComparison.Ordinal);
        Assert.Matches("<textarea[^>]*aria-invalid=\"true\"[^>]*>", form);
        Assert.DoesNotContain("That is 21 addresses", EditorForm(page), StringComparison.Ordinal);
        await Task.Delay(200);
        Assert.Empty(setup.Calls);
        Assert.Empty(await RowsAsync(db));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  \n \r\n ")]
    public async Task AnEmptyAddressListIsRefusedWithItsOwnMessageAndStartsNothing(string addresses)
    {
        var db = await EnglishDatabaseAsync();
        var setup = new FakeBoardSetup();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await BatchTokenAsync(browser);

        using var post = await browser.PostFormAsync("/sources?handler=Batch", BatchFields(token, addresses, "none"));

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Contains("Paste at least one board address, one per line.", WebUtility.HtmlDecode(BatchForm(await post.Content.ReadAsStringAsync())), StringComparison.Ordinal);
        Assert.Empty(setup.Calls);
        Assert.Empty(await RowsAsync(db));
    }

    [Fact]
    public async Task ARunningBatchShowsWaitingAndBeingSetUpWithThePollingMarkerAndARefreshLink()
    {
        var db = await EnglishDatabaseAsync();
        var setup = new GatedBoardSetup();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, extraServices: services => services.AddSingleton<IBoardSetupService>(setup));
        var browser = await SignInAsync(factory, google);
        var token = await BatchTokenAsync(browser);
        using var post = await browser.PostFormAsync("/sources?handler=Batch", BatchFields(token, "https://first.example.test/jobs\nhttps://second.example.test/jobs", "none"));
        var id = BatchId(post);
        await setup.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        using var status = await browser.GetAsync($"/sources?handler=BatchStatus&batch={id}");
        using var page = await browser.GetAsync($"/sources?batch={id}");

        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        var panel = await status.Content.ReadAsStringAsync();
        Assert.StartsWith("<section", panel.Trim(), StringComparison.Ordinal);
        Assert.Equal([("first.example.test", "working"), ("second.example.test", "waiting")], BatchRows().Matches(panel).Select(m => (m.Groups["host"].Value, m.Groups["status"].Value)));
        Assert.Contains("data-batch-finished=\"false\"", panel, StringComparison.Ordinal);
        Assert.Contains($"data-batch-url=\"/sources?handler=BatchStatus&amp;batch={id}\"", panel, StringComparison.Ordinal);
        Assert.Contains($"href=\"/sources?batch={id}#batch-status\"", panel, StringComparison.Ordinal);
        Assert.Contains("Refresh status", panel, StringComparison.Ordinal);
        var full = await page.Content.ReadAsStringAsync();
        Assert.Contains("data-batch-finished=\"false\"", BatchPanel(full), StringComparison.Ordinal);
        Assert.Contains("data-batch-url", full, StringComparison.Ordinal);
        setup.Release.SetResult();
        var finished = await FinishedPanelAsync(browser, id);
        Assert.DoesNotContain("data-batch-url", finished, StringComparison.Ordinal);
        Assert.DoesNotContain("Refresh status", finished, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("en", new[]
    {
        "The radar opened pages of this board looking for its job list and found none (pages opened: 5). Nothing was saved.",
        "The radar found what looked like this board's job list, but none of its reading attempts read any offers (pages opened: 4, reading attempts: 2). Nothing was saved.",
        "The board refused the radar's requests (pages opened: 1). Nothing was saved.",
    })]
    [InlineData("pl", new[]
    {
        "Radar otwierał strony tego portalu w poszukiwaniu listy ofert i jej nie znalazł (otwarte strony: 5). Nic nie zostało zapisane.",
        "Radar znalazł coś, co wyglądało na listę ofert portalu, ale żadna próba odczytu nie dała ofert (otwarte strony: 4, próby odczytu: 2). Nic nie zostało zapisane.",
        "Portal odrzucił zapytania radaru (otwarte strony: 1). Nic nie zostało zapisane.",
    })]
    public async Task EachFailedRowShowsTheSentenceOfItsOwnCodeWithItsOwnCounts(string language, string[] expected)
    {
        var db = language == "pl" ? await PolishDatabaseAsync() : await EnglishDatabaseAsync();
        var setup = new FakeBoardSetup
        {
            Answer = (address, _) => address.Host switch
            {
                "tailspin.example.test" => BoardSetupOutcome.Refuse(BoardSetupRefusals.NoListingFound) with { PagesOpened = 5 },
                "fabrikam.example.test" => BoardSetupOutcome.Refuse(BoardSetupRefusals.PlanMatchedNothing) with { PagesOpened = 4, PlansTried = 2 },
                _ => BoardSetupOutcome.Refuse(BoardSetupRefusals.Blocked) with { PagesOpened = 1 },
            },
        };
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await BatchTokenAsync(browser);
        const string addresses = "https://tailspin.example.test/jobs\nhttps://fabrikam.example.test/careers/list\nhttps://wingtip.example.test/oferty";

        using var post = await browser.PostFormAsync("/sources?handler=Batch", BatchFields(token, addresses, "none"));
        var panel = WebUtility.HtmlDecode(await FinishedPanelAsync(browser, BatchId(post)));

        Assert.Equal(
            [("tailspin.example.test", "failed"), ("fabrikam.example.test", "failed"), ("wingtip.example.test", "failed")],
            BatchRows().Matches(panel).Select(m => (m.Groups["host"].Value, m.Groups["status"].Value)));
        var notes = BatchNotes().Matches(panel).Select(m => m.Groups["note"].Value).ToList();
        Assert.Equal(expected, notes);
        Assert.All(notes, n => Assert.DoesNotContain("/", n, StringComparison.Ordinal));
        foreach (var workaround in new[] { "try", "spróbuj", "other", "inn", "network", "sieć", "address", "adres" })
        {
            Assert.DoesNotContain(workaround, notes[2], StringComparison.OrdinalIgnoreCase);
        }

        Assert.Empty(await RowsAsync(db));
    }

    [GeneratedRegex("<p class=\"batch-note\">(?<note>[^<]*)</p>")]
    private static partial Regex BatchNotes();

    [Fact]
    public async Task AnUnknownBatchShowsNoLongerAvailableWithoutPollingAndKeepsTheListAndBothForms()
    {
        var db = await EnglishDatabaseAsync();
        await SeedBoardAtAsync(db, "Fictional kept board", DuplicateAddress);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);

        using var page = await browser.GetAsync("/sources?batch=0123456789abcdef");
        using var status = await browser.GetAsync("/sources?handler=BatchStatus&batch=0123456789abcdef");

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var full = await page.Content.ReadAsStringAsync();
        var panel = BatchPanel(full);
        Assert.Contains("This batch is no longer available.", panel, StringComparison.Ordinal);
        Assert.DoesNotContain("data-batch-url", panel, StringComparison.Ordinal);
        Assert.Contains(">Fictional kept board</h3>", full, StringComparison.Ordinal);
        Assert.NotEmpty(BatchForm(full));
        Assert.NotEmpty(EditorForm(full));
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        var fragment = await status.Content.ReadAsStringAsync();
        Assert.Contains("This batch is no longer available.", fragment, StringComparison.Ordinal);
        Assert.DoesNotContain("data-batch-url", fragment, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheBatchHandlersLogOnlyCountsAndCodesNeverTheAddresses()
    {
        var db = await EnglishDatabaseAsync();
        var logs = new CollectingLoggerProvider();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, logs: logs, model: FilterModel(), boardSetup: new FakeBoardSetup());
        var browser = await SignInAsync(factory, google);
        var token = await BatchTokenAsync(browser);

        using var refused = await browser.PostFormAsync("/sources?handler=Batch", BatchFields(token, NewBatchAddress, "abc"));
        using var post = await browser.PostFormAsync("/sources?handler=Batch", BatchFields(token, $"{NewBatchAddress}\n{FtpAddress}", "none"));
        await FinishedPanelAsync(browser, BatchId(post));

        var entries = logs.Entries;
        Assert.Contains(entries, e => e.Message.StartsWith("source batch started", StringComparison.Ordinal));
        Assert.Contains(entries, e => e.Message.StartsWith("source batch rejected: unknown_filter", StringComparison.Ordinal));
        var text = entries.SelectMany(e => e.AllText()).ToList();
        Assert.DoesNotContain(text, t => t.Contains("northwind", StringComparison.Ordinal) || t.Contains("bad.example", StringComparison.Ordinal));
    }

    /// <summary>A Board row at <paramref name="address"/> with no filter.</summary>
    private static async Task SeedBoardAtAsync(string db, string name, string address)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        await new OfferSourceStore(context).AddAsync(name, OfferSource.BoardKind, address, null, null, VerifiedPlan("remote").ToJson(), null, true, default);
    }

    private static List<KeyValuePair<string, string>> BatchFields(string token, string addresses, string choice, bool enabled = true)
    {
        List<KeyValuePair<string, string>> fields = [new("__RequestVerificationToken", token), new("BatchAddresses", addresses), new("FilterChoice", choice)];
        if (enabled)
        {
            fields.Add(new("BatchEnabled", "true"));
        }

        return fields;
    }

    private static async Task<string> BatchTokenAsync(TestBrowser browser)
    {
        using var response = await browser.GetAsync("/sources");
        return Token(BatchForm(await response.Content.ReadAsStringAsync()));
    }

    private static string BatchId(HttpResponseMessage post)
    {
        var location = post.Headers.Location?.OriginalString ?? string.Empty;
        Assert.StartsWith("/sources?batch=", location, StringComparison.Ordinal);
        return location["/sources?batch=".Length..];
    }

    /// <summary>Polls ?handler=BatchStatus until the panel says the batch is finished, and returns that panel.</summary>
    private static async Task<string> FinishedPanelAsync(TestBrowser browser, string id)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            using var status = await browser.GetAsync($"/sources?handler=BatchStatus&batch={id}");
            Assert.Equal(HttpStatusCode.OK, status.StatusCode);
            var panel = await status.Content.ReadAsStringAsync();
            if (panel.Contains("data-batch-finished=\"true\"", StringComparison.Ordinal))
            {
                return panel;
            }

            Assert.True(DateTime.UtcNow < deadline, "The batch did not finish in time.");
            await Task.Delay(50);
        }
    }

    private static string BatchForm(string page)
    {
        var form = Assert.Single(Forms().Matches(page), m => m.Groups["action"].Value == "/sources?handler=Batch");
        return form.Groups["body"].Value;
    }

    private static string BatchPanel(string page)
    {
        var start = page.IndexOf("<section class=\"batch", StringComparison.Ordinal);
        Assert.True(start >= 0, "The page has no batch panel.");
        var end = page.IndexOf("</section>", start, StringComparison.Ordinal);
        return page[start..end];
    }

    private static List<(string, string)> Totals(string panel) =>
        [.. BatchTotals().Matches(panel).Select(m => (m.Groups["term"].Value, m.Groups["count"].Value))];

    [GeneratedRegex("<input type=\"radio\" name=\"FilterChoice\" value=\"(?<value>[^\"]+)\"")]
    private static partial Regex ChoiceValues();

    [GeneratedRegex("<li class=\"batch-row batch-row-(?<status>[a-z]+)\">.*?<span class=\"batch-host[^\"]*\">(?<host>[^<]*)</span>", RegexOptions.Singleline)]
    private static partial Regex BatchRows();

    [GeneratedRegex("<dt>(?<term>[^<]+)</dt><dd>(?<count>[^<]+)</dd>")]
    private static partial Regex BatchTotals();

    /// <summary>A setup that signals its first call and holds every call until <see cref="Release"/> is set.</summary>
    private sealed class GatedBoardSetup : IBoardSetupService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<BoardSetupOutcome> SetUpAsync(Uri address, SourceCriteria criteria, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return Outcome(VerifiedPlan("remote"), []);
        }
    }
}
