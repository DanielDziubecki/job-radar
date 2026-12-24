using System.Net;
using System.Text.RegularExpressions;
using JobRadar.Api.Sources;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Criteria;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using JobRadar.Worker.Tests.Ingestion;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace JobRadar.Api.Tests.Sources;

/// <summary>/sources: a job board added by its address, previewed from its test read and saved only on confirm (#266).</summary>
public sealed partial class SourcesPageTests
{
    private const string BoardAddress = "https://board.example.test/jobs";
    private const string BoardFilter = "remote B2B from 100 PLN an hour";

    [Fact]
    public async Task TheEditorAddsOnlyAJobBoardByItsAddressWithNoWebsiteSwitcherAndNamesNoOtherBoard()
    {
        var db = await EnglishDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);

        using var response = await browser.GetAsync("/sources");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();
        var form = EditorForm(page);
        Assert.Empty(WebsiteRadios().Matches(form));
        Assert.Contains("<input type=\"hidden\" name=\"Website\" value=\"Board\">", form, StringComparison.Ordinal);
        Assert.DoesNotContain("<legend>Website</legend>", form, StringComparison.Ordinal);
        Assert.Matches("<input[^>]*name=\"Name\"", form);
        Assert.Matches("<input[^>]*name=\"Address\"", form);
        Assert.Matches("<textarea[^>]*name=\"Filter\"", form);
        Assert.Contains("Set up and test-read</button>", form, StringComparison.Ordinal);
        Assert.DoesNotContain("justjoin.it", page, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("No Fluff Jobs", page, StringComparison.Ordinal);
        var decoded = WebUtility.HtmlDecode(page);
        Assert.Contains("Add a job board by its address below. The daily run reads each enabled source and its status appears here.", decoded, StringComparison.Ordinal);
        Assert.Contains("Any public job board by its address: the radar works out how to read it and shows a test read before anything is saved.", decoded, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABoardConfirmWithAnEmptySentenceSavesTheBoardWithNoFilterNoCriteriaAndNoModelCall()
    {
        var db = await EnglishDatabaseAsync();
        var model = FilterModel();
        var setup = new FakeBoardSetup();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");
        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional whole board", BoardAddress, ""));
        var pending = Hidden(EditorForm(await check.Content.ReadAsStringAsync()), "PendingSetup");

        using var confirm = await browser.PostFormAsync("/sources", BoardFields(token, "Fictional whole board", BoardAddress, "", pending: pending));

        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        var stored = Assert.Single(await RowsAsync(db));
        Assert.Equal(("Board", BoardAddress, (string?)null, (string?)null, (long?)null), (stored.Kind, stored.Url, stored.Filter, stored.Criteria, stored.FilterId));
        Assert.NotNull(stored.ReadPlan);
        Assert.Empty(Assert.Single(setup.Criteria).Criteria);
        Assert.Empty(model.Calls);
        Assert.Empty(await SavedFiltersAsync(db));
    }

    [Fact]
    public async Task ANewSourceIsAJobBoardWithThePrimarySetupButtonInTheFormActionsOutsideTheNewFilter()
    {
        var db = await EnglishDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);

        using var response = await browser.GetAsync("/sources");

        var form = EditorForm(await response.Content.ReadAsStringAsync());
        Assert.Contains("<input type=\"hidden\" name=\"Website\" value=\"Board\">", form, StringComparison.Ordinal);
        Assert.Empty(WebsiteRadios().Matches(form));
        var setup = Assert.Single(PrimaryButtons().Matches(FormActions(form)), m => m.Value.Contains("btn-setup", StringComparison.Ordinal)).Value;
        Assert.Contains("type=\"submit\"", setup, StringComparison.Ordinal);
        Assert.Contains("formaction=\"/sources?handler=Check\"", setup, StringComparison.Ordinal);
        Assert.EndsWith("Set up and test-read</button>", setup, StringComparison.Ordinal);
        Assert.DoesNotContain("btn-setup", NewFilterBlock(form), StringComparison.Ordinal);
        Assert.Contains("value=\"new\" id=\"choice-new\" checked=\"checked\"", form, StringComparison.Ordinal);
        Assert.Contains("No filter</span>", form, StringComparison.Ordinal);
        Assert.Matches("<input[^>]*name=\"Address\"", form);
    }

    [Fact]
    public async Task ABoardCheckShowsTheSampleOffersBothCriteriaListsAndTheTermsReminderAndSavesNothing()
    {
        var db = await EnglishDatabaseAsync();
        var setup = new FakeBoardSetup();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional board", BoardAddress, BoardFilter));

        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        var form = WebUtility.HtmlDecode(EditorForm(await check.Content.ReadAsStringAsync()));
        foreach (var title in new[] { "Platform Engineer", "Backend Developer", "Data Engineer" })
        {
            Assert.Contains($"<span class=\"sample-title\">{title}</span>", form, StringComparison.Ordinal);
        }

        Assert.Equal(["Remote only"], Chips(form, "side-applied"));
        Assert.Equal(["B2B contract", "At least 100 PLN per hour"], Chips(form, "side-judged"));
        Assert.Contains("check the board's terms and its robots.txt", form, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"robots\"", form, StringComparison.Ordinal);
        Assert.NotEmpty(Hidden(form, "PendingSetup"));
        Assert.DoesNotContain("name=\"Criteria\"", form, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"CheckedFilter\"", form, StringComparison.Ordinal);
        Assert.DoesNotContain("listingUrlTemplate", form, StringComparison.Ordinal);
        Assert.Contains("Confirm and save</button>", form, StringComparison.Ordinal);
        Assert.EndsWith("Confirm and save</button>", Assert.Single(PrimaryButtons().Matches(FormActions(form))).Value, StringComparison.Ordinal);
        Assert.Equal(BoardAddress, Assert.Single(setup.Calls).AbsoluteUri);
        Assert.Empty(await RowsAsync(db));
    }

    [Fact]
    public async Task ConfirmingThePreviewSavesOneEnabledBoardWithTheVerifiedPlanAndTheSameIdSavesNoSecondRow()
    {
        var db = await EnglishDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: new FakeBoardSetup());
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");
        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional board", BoardAddress, BoardFilter));
        var pending = Hidden(EditorForm(await check.Content.ReadAsStringAsync()), "PendingSetup");

        using var confirm = await browser.PostFormAsync("/sources", BoardFields(token, "Fictional board", BoardAddress, BoardFilter, pending: pending));

        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        var stored = Assert.Single(await RowsAsync(db));
        Assert.Equal(("Fictional board", "Board", BoardAddress, BoardFilter, true), (stored.DisplayName, stored.Kind, stored.Url, stored.Filter, stored.Enabled));
        Assert.Equal(["Remote only", "B2B contract", "At least 100 PLN per hour"],
            SourceCriteria.FromJson(Assert.IsType<string>(stored.Criteria)).Criteria.Select(c => c.Description));
        Assert.Equal(VerifiedPlan("remote"), ReadPlan.FromJson(Assert.IsType<string>(stored.ReadPlan)));
        Assert.StartsWith("src-", stored.ArchiveKey, StringComparison.Ordinal);
        var savedFilter = Assert.Single(await SavedFiltersAsync(db)).Filter;
        Assert.Equal((savedFilter.Id, "Fictional board", BoardFilter), (stored.FilterId, savedFilter.Name, savedFilter.Sentence));
        Assert.Contains(">Fictional board</h3>", await confirm.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var again = await browser.PostFormAsync("/sources", BoardFields(token, "Fictional board", BoardAddress, BoardFilter, pending: pending));

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Single(await RowsAsync(db));
    }

    [Fact]
    public async Task CancellingThePreviewIsALinkBackToSourcesAndLeavesNoRow()
    {
        var db = await EnglishDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: new FakeBoardSetup());
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");
        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional board", BoardAddress, BoardFilter));
        Assert.Contains("<a class=\"btn btn-quiet\" href=\"/sources\">Cancel</a>", EditorForm(await check.Content.ReadAsStringAsync()), StringComparison.Ordinal);

        using var reload = await browser.GetAsync("/sources");

        Assert.Equal(HttpStatusCode.OK, reload.StatusCode);
        Assert.Contains("No sources yet.", await reload.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Empty(await RowsAsync(db));
    }

    [Theory]
    [InlineData("no_listing_found", 7, 0, "The radar opened pages of this board looking for its job list and found none (pages opened: 7). Nothing was saved.")]
    [InlineData("plan_matched_nothing", 6, 3, "The radar found what looked like this board's job list, but none of its reading attempts read any offers (pages opened: 6, reading attempts: 3). Nothing was saved.")]
    [InlineData("no_offers", 4, 1, "The radar found this board's job list, but the test read showed no offers on it (pages opened: 4). Nothing was saved.")]
    [InlineData("blocked", 1, 0, "The board refused the radar's requests (pages opened: 1). Nothing was saved.")]
    [InlineData("sign_in_required", 2, 0, "This board shows its offers only after a sign-in (pages opened: 2). The radar reads only public boards, so nothing was saved.")]
    [InlineData("setup_cost_limit", 9, 2, "Setting up this board reached its cost limit before it finished (pages opened: 9, reading attempts: 2). Nothing was saved.")]
    [InlineData("setup_failed", 3, 0, "The radar couldn't work out how to read this board (pages opened: 3). Nothing was saved; try again in a moment.")]
    [InlineData("test_read_failed", 5, 1, "The test read of this board failed (pages opened: 5). Nothing was saved; try again in a moment.")]
    [InlineData("not_job_offers", 5, 3, "The radar found a list on this board, but what its reading attempts read were not job offers (pages opened: 5, reading attempts: 3). Nothing was saved.")]
    [InlineData("some_new_code", 0, 0, "The radar couldn't set up this board. Nothing was saved.")]
    public async Task ARefusedBoardShowsThePlainMessageOfItsCodeSavesNothingAndLogsNoAddressOrFilter(string code, int pages, int plans, string message)
    {
        var db = await EnglishDatabaseAsync();
        var logs = new CollectingLoggerProvider();
        var setup = new FakeBoardSetup { Answer = (_, _) => BoardSetupOutcome.Refuse(code) with { PagesOpened = pages, PlansTried = plans } };
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, logs: logs, model: FilterModel(), boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional board", BoardAddress, BoardFilter));

        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        var form = WebUtility.HtmlDecode(EditorForm(await check.Content.ReadAsStringAsync()));
        var sentence = Assert.Single(RefusalText().Matches(form)).Groups["text"].Value;
        Assert.Equal(message, sentence);
        Assert.DoesNotContain("/", sentence, StringComparison.Ordinal);
        Assert.DoesNotContain("example.test", sentence, StringComparison.Ordinal);
        Assert.Contains($"<code>{code}</code>", form, StringComparison.Ordinal);
        Assert.DoesNotContain("list of offers", form, StringComparison.Ordinal);
        Assert.DoesNotContain("Check the address points", form, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"PendingSetup\"", form, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"preview\"", form, StringComparison.Ordinal);
        Assert.DoesNotContain("Confirm and save", form, StringComparison.Ordinal);
        var again = Assert.Single(PrimaryButtons().Matches(FormActions(form)), m => m.Value.Contains("btn-setup", StringComparison.Ordinal)).Value;
        Assert.Contains("formaction=\"/sources?handler=Check\"", again, StringComparison.Ordinal);
        Assert.EndsWith("Set up again</button>", again, StringComparison.Ordinal);
        Assert.Empty(await RowsAsync(db));
        var refused = Assert.Single(logs.Entries, e => e.Message.StartsWith("board setup refused: " + code, StringComparison.Ordinal));
        Assert.Contains(refused.State, p => p.Key == "AddressLength" && (int?)p.Value == BoardAddress.Length);
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains("board.example.test", StringComparison.Ordinal)
            || e.Message.Contains(BoardFilter, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pl")]
    public async Task EachRefusalCodeShowsItsOwnSentenceInTheCurrentLanguage(string language)
    {
        string[] codes = ["no_listing_found", "plan_matched_nothing", "no_offers", "blocked", "sign_in_required", "setup_cost_limit", "setup_failed", "test_read_failed", "not_job_offers"];
        var db = language == "pl" ? await PolishDatabaseAsync() : await EnglishDatabaseAsync();
        var code = codes[0];
        var setup = new FakeBoardSetup { Answer = (_, _) => BoardSetupOutcome.Refuse(code) with { PagesOpened = 4, PlansTried = 2 } };
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");
        var sentences = new List<string>();

        foreach (var each in codes.Append("some_new_code"))
        {
            code = each;
            using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional board", BoardAddress, BoardFilter));
            var form = WebUtility.HtmlDecode(EditorForm(await check.Content.ReadAsStringAsync()));
            sentences.Add(Assert.Single(RefusalText().Matches(form)).Groups["text"].Value);
        }

        var unknown = language == "pl" ? "Radar nie mógł ustawić tego portalu" : "The radar couldn't set up this board";
        var pagesLabel = language == "pl" ? "otwarte strony: 4" : "pages opened: 4";
        Assert.Equal(codes.Length, sentences.Take(codes.Length).Distinct(StringComparer.Ordinal).Count());
        Assert.All(sentences.Take(codes.Length), s => Assert.Contains(pagesLabel, s, StringComparison.Ordinal));
        Assert.All(sentences.Take(codes.Length), s => Assert.DoesNotContain(unknown, s, StringComparison.Ordinal));
        Assert.StartsWith(unknown, sentences[^1], StringComparison.Ordinal);
        Assert.Contains(language == "pl" ? "próby odczytu: 2" : "reading attempts: 2", sentences[1], StringComparison.Ordinal);
        Assert.Contains(language == "pl" ? "próby odczytu: 2" : "reading attempts: 2", sentences[8], StringComparison.Ordinal);
        if (language == "pl")
        {
            Assert.DoesNotContain(sentences, s => s.Contains("The radar", StringComparison.Ordinal) || s.Contains("pages opened", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task ABlockedBoardReadsAsTheBoardRefusingTheRadarWithNoWorkaround()
    {
        var db = await EnglishDatabaseAsync();
        var setup = new FakeBoardSetup { Answer = (_, _) => BoardSetupOutcome.Refuse(BoardSetupRefusals.Blocked) with { PagesOpened = 1 } };
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional board", BoardAddress, BoardFilter));

        var sentence = Assert.Single(RefusalText().Matches(WebUtility.HtmlDecode(EditorForm(await check.Content.ReadAsStringAsync())))).Groups["text"].Value;
        Assert.Equal("The board refused the radar's requests (pages opened: 1). Nothing was saved.", sentence);
        foreach (var workaround in new[] { "try", "again", "another", "other", "network", "proxy", "VPN", "address" })
        {
            Assert.DoesNotContain(workaround, sentence, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Empty(await RowsAsync(db));
    }

    [GeneratedRegex("<p class=\"refusal-text\">(?<text>[^<]*)</p>")]
    private static partial Regex RefusalText();

    [Fact]
    public async Task ABoardPreviewShowsPayContractAndRequirementsMarksOnTheCheckedSamplesOnly()
    {
        var db = await EnglishDatabaseAsync();
        var setup = new FakeBoardSetup
        {
            Answer = (_, _) => FieldChecked(OfferPagesStatus.Working, [
            new BoardFieldCheck(true, null, null, FieldMark.Found, FieldMark.Found, FieldMark.Found),
            new BoardFieldCheck(true, null, null, FieldMark.NotFound, FieldMark.Found, FieldMark.Found),
        ])
        };
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional board", BoardAddress, BoardFilter));

        var form = WebUtility.HtmlDecode(EditorForm(await check.Content.ReadAsStringAsync()));
        Assert.Equal(2, Regex.Count(form, "class=\"fieldcheck\""));
        Assert.Equal(
            ["Pay:Found", "Contract type:Found", "Requirements:Found", "Pay:Not found", "Contract type:Found", "Requirements:Found"],
            FieldMarks(form));
        Assert.Contains("From its offer page", form, StringComparison.Ordinal);
        Assert.Contains("<span class=\"pages-label\">", form, StringComparison.Ordinal);
        Assert.Contains("Working", form, StringComparison.Ordinal);
        Assert.Contains("The test read checks fields on the first <strong>2</strong> offers only", form, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"pages-broken\"", form, StringComparison.Ordinal);
        Assert.Empty(await RowsAsync(db));
    }

    [Fact]
    public async Task ABoardPreviewWhoseOfferPagesDontWorkSaysSoShowsNotCheckedMarksAndStillOffersConfirm()
    {
        var db = await EnglishDatabaseAsync();
        var setup = new FakeBoardSetup
        {
            Answer = (_, _) => FieldChecked(OfferPagesStatus.NotWorking, [
            BoardFieldCheck.NotChecked(true, BoardOfferPageReader.FetchFailedReason, null),
            BoardFieldCheck.NotChecked(true, BoardOfferPageReader.HostNotAllowedReason, null),
            BoardFieldCheck.NotChecked(true, BoardOfferPageReader.NotFoundOnPageReason, null),
        ])
        };
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional board", BoardAddress, BoardFilter));

        var form = WebUtility.HtmlDecode(EditorForm(await check.Content.ReadAsStringAsync()));
        Assert.Contains("No sample offer page could be read", form, StringComparison.Ordinal);
        Assert.Contains("The plan's offer-page part doesn't work", form, StringComparison.Ordinal);
        Assert.All(FieldMarks(form), mark => Assert.EndsWith(":Not checked", mark, StringComparison.Ordinal));
        Assert.Equal(9, FieldMarks(form).Count);
        foreach (var code in new[] { "fetch_failed", "host_not_allowed", "not_found_on_page" })
        {
            Assert.Contains($"Offer page not read <code>{code}</code>", form, StringComparison.Ordinal);
        }

        Assert.Contains("Confirm and save</button>", form, StringComparison.Ordinal);
        Assert.Empty(await RowsAsync(db));
    }

    [Fact]
    public async Task ARobotsWarningIsShownNextToTheSamplesAndConfirmStillSavesTheBoard()
    {
        var db = await EnglishDatabaseAsync();
        var setup = new FakeBoardSetup { Warnings = [new BoardSetupWarning(BoardSetupWarning.RobotsDisallowsListing)] };
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional board", BoardAddress, BoardFilter));

        var form = WebUtility.HtmlDecode(EditorForm(await check.Content.ReadAsStringAsync()));
        Assert.Contains("robots.txt disallows this board's listing", form, StringComparison.Ordinal);
        Assert.True(form.IndexOf("class=\"robots\"", StringComparison.Ordinal) < form.IndexOf("class=\"samples\"", StringComparison.Ordinal));
        Assert.Contains("Confirm and save</button>", form, StringComparison.Ordinal);

        using var confirm = await browser.PostFormAsync("/sources", BoardFields(token, "Fictional board", BoardAddress, BoardFilter, pending: Hidden(form, "PendingSetup")));

        var stored = Assert.Single(await RowsAsync(db));
        Assert.Equal(("Board", true), (stored.Kind, stored.Enabled));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("none")]
    public async Task ABoardConfirmWithAnUnknownOrMissingPendingSetupSavesNothingAndAsksToSetUpAgain(string pending)
    {
        var db = await EnglishDatabaseAsync();
        var logs = new CollectingLoggerProvider();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, logs: logs, model: FilterModel(), boardSetup: new FakeBoardSetup());
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var confirm = await browser.PostFormAsync("/sources",
            BoardFields(token, "Fictional board", BoardAddress, BoardFilter, pending: pending == "unknown" ? "0123456789abcdef0123456789abcdef" : null));

        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        Assert.Contains("That setup has expired.", WebUtility.HtmlDecode(await confirm.Content.ReadAsStringAsync()), StringComparison.Ordinal);
        Assert.Empty(await RowsAsync(db));
        Assert.Single(logs.Entries, e => e.Message.StartsWith("source save rejected: setup_expired", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EditingABoardSourceShowsItsNameAddressAndFilterAndAWorkItOutAgainButton()
    {
        var db = await EnglishDatabaseAsync();
        var id = await SeedBoardAsync(db, VerifiedPlan("remote"));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);

        using var edit = await browser.GetAsync($"/sources?edit={id}");

        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        var form = WebUtility.HtmlDecode(EditorForm(await edit.Content.ReadAsStringAsync()));
        Assert.Contains("value=\"Fictional stored board\"", form, StringComparison.Ordinal);
        Assert.Contains($"value=\"{BoardAddress}\"", form, StringComparison.Ordinal);
        Assert.Contains(BoardFilter + "</textarea>", form, StringComparison.Ordinal);
        Assert.Contains($"<input type=\"hidden\" name=\"Id\" value=\"{id}\">", form, StringComparison.Ordinal);
        Assert.Matches("<button[^>]*formaction=\"/sources\\?handler=Check\"[^>]*>.*Work it out again</button>", form);
        Assert.Contains("<input type=\"hidden\" name=\"Website\" value=\"Board\">", form, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkingABoardOutAgainReplacesItsPlanAndKeyOnlyAfterConfirm()
    {
        var db = await EnglishDatabaseAsync();
        var id = await SeedBoardAsync(db, VerifiedPlan("remote"));
        await RecordFetchAsync(db, id);
        var before = Assert.Single(await RowsAsync(db));
        var setup = new FakeBoardSetup { Answer = (_, _) => Outcome(VerifiedPlan("fully-remote"), []) };
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, $"/sources?edit={id}");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional stored board", BoardAddress, BoardFilter, id: id));

        var pending = Hidden(EditorForm(await check.Content.ReadAsStringAsync()), "PendingSetup");
        var previewed = Assert.Single(await RowsAsync(db));
        Assert.Equal((before.ReadPlan, before.Criteria, before.ArchiveKey, before.LastStatus), (previewed.ReadPlan, previewed.Criteria, previewed.ArchiveKey, previewed.LastStatus));

        using var confirm = await browser.PostFormAsync("/sources", BoardFields(token, "Fictional stored board", BoardAddress, BoardFilter, id: id, pending: pending));

        var after = Assert.Single(await RowsAsync(db));
        Assert.Equal(id, after.Id);
        Assert.Equal(VerifiedPlan("fully-remote"), ReadPlan.FromJson(Assert.IsType<string>(after.ReadPlan)));
        Assert.NotEqual(before.ArchiveKey, after.ArchiveKey);
        Assert.Null(after.LastStatus);
        Assert.Null(after.LastRunAt);
    }

    [Fact]
    public async Task WorkingABoardOutAgainToTheSamePlanAndCriteriaKeepsItsKeyAndFetchStatus()
    {
        var db = await EnglishDatabaseAsync();
        var id = await SeedBoardAsync(db, VerifiedPlan("remote"));
        await RecordFetchAsync(db, id);
        var before = Assert.Single(await RowsAsync(db));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: new FakeBoardSetup());
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, $"/sources?edit={id}");
        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional stored board", BoardAddress, BoardFilter, id: id));
        var pending = Hidden(EditorForm(await check.Content.ReadAsStringAsync()), "PendingSetup");

        using var confirm = await browser.PostFormAsync("/sources", BoardFields(token, "Renamed board", BoardAddress, BoardFilter, id: id, pending: pending));

        var after = Assert.Single(await RowsAsync(db));
        Assert.Equal("Renamed board", after.DisplayName);
        Assert.Equal((before.ArchiveKey, before.LastStatus, before.OffersRead), (after.ArchiveKey, after.LastStatus, after.OffersRead));
        // A post with a sentence and no choice is a new filter: the link moves to a new row, the archive key stays.
        Assert.Null(before.FilterId);
        Assert.Equal(Assert.Single(await SavedFiltersAsync(db)).Filter.Id, after.FilterId);
    }

    [Fact]
    public async Task ABoardCheckWithNoFilterSetsUpWithNoCriteriaCallsNoModelAndSavesTheBoardWithoutAFilter()
    {
        var db = await EnglishDatabaseAsync();
        var model = FilterModel();
        var setup = new FakeBoardSetup();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional board", BoardAddress, BoardFilter, choice: "none"));
        var pending = Hidden(EditorForm(await check.Content.ReadAsStringAsync()), "PendingSetup");

        Assert.Empty(Assert.Single(setup.Criteria).Criteria);
        Assert.Empty(model.Calls);
        Assert.Equal(0, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter));

        using var confirm = await browser.PostFormAsync("/sources", BoardFields(token, "Fictional board", BoardAddress, BoardFilter, pending: pending, choice: "none"));

        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        var stored = Assert.Single(await RowsAsync(db));
        Assert.Equal(("Board", (long?)null, (string?)null, (string?)null), (stored.Kind, stored.FilterId, stored.Filter, stored.Criteria));
        Assert.Empty(await SavedFiltersAsync(db));
    }

    [Theory]
    [InlineData("new", "", "Write what you want, or choose No filter.")]
    [InlineData("999999", BoardFilter, "That saved filter no longer exists. Choose another one.")]
    [InlineData("abc", BoardFilter, "That saved filter no longer exists. Choose another one.")]
    public async Task ABoardCheckWithAnEmptyNewSentenceOrAnUnknownFilterIsRefusedBeforeAnySetupOrModelCall(string choice, string filter, string message)
    {
        var db = await EnglishDatabaseAsync();
        var model = FilterModel();
        var setup = new FakeBoardSetup();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional board", BoardAddress, filter, choice: choice));

        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        var form = WebUtility.HtmlDecode(EditorForm(await check.Content.ReadAsStringAsync()));
        Assert.Contains($"<span>{message}</span>", form, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"PendingSetup\"", form, StringComparison.Ordinal);
        Assert.Empty(setup.Calls);
        Assert.Empty(model.Calls);
        Assert.Equal(0, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter));
        Assert.Empty(await RowsAsync(db));
        Assert.Empty(await SavedFiltersAsync(db));
    }

    [Fact]
    public async Task WorkingABoardWithASavedFilterOutAgainWithNoFilterClearsItsFilterLinkAndCopy()
    {
        var db = await EnglishDatabaseAsync();
        var filterId = await SeedSavedFilterAsync(db, "Fictional remote");
        var id = await SeedFilteredBoardAsync(db, filterId);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: new FakeBoardSetup());
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, $"/sources?edit={id}");
        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional stored board", BoardAddress, "", id: id, choice: "none"));
        var pending = Hidden(EditorForm(await check.Content.ReadAsStringAsync()), "PendingSetup");

        using var confirm = await browser.PostFormAsync("/sources", BoardFields(token, "Fictional stored board", BoardAddress, "", id: id, pending: pending, choice: "none"));

        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        var after = Assert.Single(await RowsAsync(db));
        Assert.Equal((id, (long?)null, (string?)null, (string?)null), (after.Id, after.FilterId, after.Filter, after.Criteria));
        Assert.Empty(Assert.Single(await SavedFiltersAsync(db)).Sources);
    }

    [Fact]
    public async Task WorkingABoardWithASavedFilterOutAgainWithANewFilterLinksItToTheNewFilterRow()
    {
        var db = await EnglishDatabaseAsync();
        var filterId = await SeedSavedFilterAsync(db, "Fictional remote");
        var id = await SeedFilteredBoardAsync(db, filterId);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: new FakeBoardSetup());
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, $"/sources?edit={id}");
        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional stored board", BoardAddress, BoardFilter, id: id, choice: "new", filterName: "Fictional B2B"));
        var pending = Hidden(EditorForm(await check.Content.ReadAsStringAsync()), "PendingSetup");

        using var confirm = await browser.PostFormAsync("/sources", BoardFields(token, "Fictional stored board", BoardAddress, BoardFilter, id: id, pending: pending, choice: "new"));

        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        var after = Assert.Single(await RowsAsync(db));
        var filters = await SavedFiltersAsync(db);
        Assert.Equal(2, filters.Count);
        var added = Assert.Single(filters, f => f.Filter.Id != filterId).Filter;
        Assert.Equal((id, (long?)added.Id, BoardFilter, "Fictional B2B"), (after.Id, after.FilterId, after.Filter, added.Name));
        Assert.Empty(Assert.Single(filters, f => f.Filter.Id == filterId).Sources);
    }

    /// <summary>A Board row using saved filter <paramref name="filterId"/>, with its sentence and criteria.</summary>
    private static async Task<long> SeedFilteredBoardAsync(string db, long filterId)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        var source = await new OfferSourceStore(context).AddAsync(
            "Fictional stored board", OfferSource.BoardKind, BoardAddress, RemoteSentence, RemoteConfirmed.ToJson(), VerifiedPlan("remote").ToJson(), filterId, true, default);
        return source.Id;
    }

    [Theory]
    [InlineData("blank", "Type the board's web address.")]
    [InlineData("ftp", "Type the board's full web address, starting with https:// or http://.")]
    [InlineData("relative", "Type the board's full web address, starting with https:// or http://.")]
    [InlineData("long", "The address is longer than 2,000 characters.")]
    public async Task AnInvalidBoardAddressShowsAFieldErrorAndCallsNoModelOrSetup(string kind, string message)
    {
        var db = await EnglishDatabaseAsync();
        var model = FilterModel();
        var setup = new FakeBoardSetup();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");
        var address = kind switch
        {
            "blank" => "  ",
            "ftp" => "ftp://board.example.test/jobs",
            "relative" => "board.example.test/jobs",
            _ => BoardAddress + "?q=" + new string('a', 2000),
        };

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional board", address, BoardFilter));

        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        var form = WebUtility.HtmlDecode(EditorForm(await check.Content.ReadAsStringAsync()));
        Assert.Contains("id=\"address-error\"", form, StringComparison.Ordinal);
        Assert.Contains($"<span>{message}</span>", form, StringComparison.Ordinal);
        Assert.Empty(model.Calls);
        Assert.Empty(setup.Calls);
        Assert.Empty(await RowsAsync(db));
    }

    [Fact]
    public async Task EachBoardAddRunsWithItsOwnFreshCostBudgetAndOneOverTheCapStopsWithSetupCostLimitAndSavesNothing()
    {
        const string boardHost = "board.jobs.test";
        var db = await EnglishDatabaseAsync();
        await using var board = new LoopbackHttpServer(request => request.Path switch
        {
            "/jobs" => ServedResponse.Ok("<html><body>Offers</body></html>"),
            "/api" => ServedResponse.Ok(request.Target.Contains("page=1", StringComparison.Ordinal)
                ? "{\"items\":[" + string.Join(',', Enumerable.Range(1, 5).Select(i =>
                    $$"""{"id":"o{{i}}","url":"http://{{boardHost}}/o/{{i}}","title":"Offer {{i}}","content":"remote"}""")) + "]}"
                : "{\"items\":[]}"),
            _ => new ServedResponse(404),
        });
        var address = $"http://{boardHost}:{board.Port}/jobs";
        var setupModel = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply($$"""
            {
              "outcome": "plan",
              "open_url": null,
              "open_kind": null,
              "plan": {
                "method": "JsonApi",
                "listingUrlTemplate": "http://{{boardHost}}:{{board.Port}}/api?page={page}",
                "paging": { "start": 1, "step": 1, "maxPages": 3 },
                "items": { "itemsPath": "$.items", "idPath": "$.id", "urlPath": "$.url", "titlePath": "$.title", "contentPath": "$.content" },
                "searchOptions": [ { "parameter": "remote", "value": "true", "criterionId": "c1" } ],
                "detail": null,
                "listing": null,
                "embeddedJsonSelector": null
              }
            }
            """, 0.04));
        var judge = new CostlyJudge(0.04m);
        var settings = new Dictionary<string, string?>
        {
            [LlmLimits.BoardSetupMaxUsdSetting] = "0.10",
            [LlmLimits.BoardSetupMaxCallsSetting] = "1000",
        };
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), extraSettings: settings, extraServices: services =>
        {
            services.AddKeyedSingleton<IChatClient>(LlmSteps.BoardSetup, setupModel);
            services.AddSingleton<ICriteriaJudge>(judge);
            services.AddSingleton<Core.Telemetry.TelemetryHostResolver>(new StrictHostResolver().Map(boardHost, "93.184.216.34"));
            services.AddSingleton<ISourceConnector>(new RecordingConnector());
            // The fetchers' pacing between requests passes on this clock instead of in real seconds.
            services.AddSingleton<TimeProvider>(new SkipAheadTimeProvider());
        });
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var first = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional board", address, BoardFilter));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var form = WebUtility.HtmlDecode(EditorForm(await first.Content.ReadAsStringAsync()));
        Assert.Contains("<code>setup_cost_limit</code>", form, StringComparison.Ordinal);
        Assert.Contains("reached its cost limit", form, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"PendingSetup\"", form, StringComparison.Ordinal);
        // 1 setup call + 2 judge calls = 0.12 USD ≥ 0.10: no third judge call.
        Assert.Equal((1, 2), (setupModel.Calls.Count, judge.Calls));
        Assert.Empty(await RowsAsync(db));

        using var second = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional board", address, BoardFilter));

        // A budget shared with the first add would refuse at once; a fresh one makes the same three calls again.
        Assert.Contains("<code>setup_cost_limit</code>", WebUtility.HtmlDecode(EditorForm(await second.Content.ReadAsStringAsync())), StringComparison.Ordinal);
        Assert.Equal((2, 4), (setupModel.Calls.Count, judge.Calls));
        Assert.Empty(await RowsAsync(db));
    }

    /// <summary>Answers every criterion with Meets and reports <paramref name="cost"/> USD per call.</summary>
    private sealed class CostlyJudge(decimal cost) : ICriteriaJudge
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<CriteriaJudgment> JudgeAsync(string offerText, SourceCriteria criteria, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            var verdicts = criteria.Criteria.Select(c => new CriterionVerdict(
                c.Id, CriterionVerdictStatus.Answered, CriterionAnswer.Meets, new CriterionProbabilities(0.8, 0.1, 0.1))).ToList();
            return Task.FromResult(new CriteriaJudgment(verdicts, cost, null));
        }
    }

    /// <summary>A fake setup: the plan with one kept option (c1 applied, c2 and c3 judged after reading) and 3 samples.</summary>
    private sealed class FakeBoardSetup : IBoardSetupService
    {
        private readonly List<Uri> _calls = [];
        private readonly List<SourceCriteria> _criteria = [];

        public IReadOnlyList<BoardSetupWarning> Warnings { get; init; } = [];

        public Func<Uri, SourceCriteria, BoardSetupOutcome>? Answer { get; init; }

        public IReadOnlyList<Uri> Calls
        {
            get
            {
                lock (_calls)
                {
                    return [.. _calls];
                }
            }
        }

        /// <summary>The criteria of each setup call, in call order.</summary>
        public IReadOnlyList<SourceCriteria> Criteria
        {
            get
            {
                lock (_calls)
                {
                    return [.. _criteria];
                }
            }
        }

        public Task<BoardSetupOutcome> SetUpAsync(Uri address, SourceCriteria criteria, CancellationToken cancellationToken)
        {
            lock (_calls)
            {
                _calls.Add(address);
                _criteria.Add(criteria);
            }

            return Task.FromResult(Answer?.Invoke(address, criteria) ?? Outcome(VerifiedPlan("remote"), Warnings));
        }
    }

    private static BoardSetupOutcome Outcome(ReadPlan plan, IReadOnlyList<BoardSetupWarning> warnings) => new(null, warnings, new BoardTestReadResult(
        BoardTestReadStatus.Read,
        plan,
        [
            new BoardTestSample("Platform Engineer", "https://board.example.test/jobs/1"),
            new BoardTestSample("Backend Developer", "https://board.example.test/jobs/2"),
            new BoardTestSample("Data Engineer", "https://board.example.test/jobs/3"),
        ],
        ["c1"],
        ["c2", "c3"],
        [],
        0m));

    /// <summary>The default outcome with <paramref name="checks"/> as the field checks of its first samples.</summary>
    private static BoardSetupOutcome FieldChecked(OfferPagesStatus pages, IReadOnlyList<BoardFieldCheck> checks)
    {
        var outcome = Outcome(VerifiedPlan("remote"), []);
        return outcome with { TestRead = outcome.TestRead! with { FieldChecks = checks, OfferPages = pages } };
    }

    /// <summary>Each field mark of the preview as "name:state", in page order.</summary>
    private static List<string> FieldMarks(string form) => FieldMarkPattern().Matches(form)
        .Select(m => $"{m.Groups["name"].Value}:{m.Groups["state"].Value}").ToList();

    [GeneratedRegex("<span class=\"mark-name\">(?<name>[^<]+)</span><span class=\"mark-state\">(?:<svg.*?</svg>)?(?<state>[^<]+)</span>")]
    private static partial Regex FieldMarkPattern();

    private static ReadPlan VerifiedPlan(string remoteValue) => new(
        ReadMethod.JsonApi, "board.example.test", "https://board.example.test/api/jobs?page={page}", new ReadPaging(1, 1, 3),
        new ItemLocators("$.items", "$.id", "$.url", "$.title", null), [new PlanSearchOption("remote", remoteValue, "c1")], null);

    /// <summary>A Board row with the criteria the fake filter model reads and <paramref name="plan"/>.</summary>
    private static async Task<long> SeedBoardAsync(string db, ReadPlan plan)
    {
        var criteria = new SourceCriteria([
            new SourceCriterion("c1", SourceCriterionKind.WorkMode, "Remote only"),
            new SourceCriterion("c2", SourceCriterionKind.Contract, "B2B contract"),
            new SourceCriterion("c3", SourceCriterionKind.SalaryFloor, "At least 100 PLN per hour", new SalaryFloor(100, "PLN", SalaryPeriod.Hour)),
        ]);
        await using var context = PostgresContainerFixture.NewContext(db);
        var source = await new OfferSourceStore(context).AddAsync(
            "Fictional stored board", OfferSource.BoardKind, BoardAddress, BoardFilter, criteria.ToJson(), plan.ToJson(), true, default);
        return source.Id;
    }

    private static async Task RecordFetchAsync(string db, long id)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        var store = new OfferSourceStore(context);
        var source = Assert.IsType<OfferSource>(await store.FindAsync(id, default));
        await store.RecordFetchResultAsync(source.ArchiveKey, new OfferSourceFetchResult(DateTimeOffset.UtcNow.AddHours(-1).ToUniversalTime(), OfferSourceFetchStatus.Succeeded, 4, null), default);
    }

    private static List<KeyValuePair<string, string>> BoardFields(
        string token, string name, string address, string filter, long? id = null, string? pending = null,
        string? choice = null, string? filterName = null, bool enabled = true, bool runNow = false, string website = "Board")
    {
        var fields = Fields(token, name, website, filter, enabled, runNow, id);
        fields.Add(new("Address", address));
        if (choice is not null)
        {
            fields.Add(new("FilterChoice", choice));
        }

        if (filterName is not null)
        {
            fields.Add(new("FilterName", filterName));
        }

        if (pending is not null)
        {
            fields.Add(new("PendingSetup", pending));
        }

        return fields;
    }

    /// <summary>The chip texts of the preview's side with <paramref name="side"/> as its class.</summary>
    private static List<string> Chips(string form, string side)
    {
        var section = Regex.Match(form, $"<section class=\"side {side}\".*?</section>", RegexOptions.Singleline);
        Assert.True(section.Success, $"No {side} list in the preview.");
        return Regex.Matches(section.Value, "<li>(?<text>[^<]*)</li>").Select(m => m.Groups["text"].Value).ToList();
    }

    private static string FormActions(string form) => Assert.Single(FormActionsBlock().Matches(form)).Groups["body"].Value;

    private static string NewFilterBlock(string form)
    {
        var start = form.IndexOf("<div class=\"new-filter\">", StringComparison.Ordinal);
        Assert.True(start >= 0, "the form has no .new-filter block");
        var end = form.IndexOf("<div class=\"picked-note\">", start, StringComparison.Ordinal);
        return form[start..end];
    }

    [GeneratedRegex("<div class=\"form-actions\">(?<body>.*?)</div>", RegexOptions.Singleline)]
    private static partial Regex FormActionsBlock();

    [GeneratedRegex("<button class=\"btn btn-primary[^\"]*\"[^>]*>.*?</button>", RegexOptions.Singleline)]
    private static partial Regex PrimaryButtons();
}
