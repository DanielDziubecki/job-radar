using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Api.Tests.Sources;

/// <summary>#293: the sources form picks a saved filter, types a new one (saved with the source) or none.</summary>
public sealed partial class SourcesPageTests
{
    private const string RemoteSentence = "tylko zdalnie, .NET, B2B";

    private const string RemoteAnswer = """
        {"criteria":[
          {"kind":"WorkMode","description":"Remote only","salary":null,"board_field":null},
          {"kind":"Skill","description":".NET or C#","salary":null,"board_field":null}
        ],"unusable":[]}
        """;

    private const string JustJoinItFields = """{"fields":[{"id":"c1","name":"workplaceType","value":"remote","covers_fully":true}]}""";
    private const string NoFluffJobsFields = """{"fields":[{"id":"c2","name":"technology","value":".net","covers_fully":false}]}""";

    private static readonly SourceCriteria RemoteConfirmed = new(
    [
        new SourceCriterion("c1", SourceCriterionKind.WorkMode, "Remote only"),
        new SourceCriterion("c2", SourceCriterionKind.Skill, ".NET or C#"),
    ]);

    private static readonly SourceCriteria RemoteOnJustJoinIt = new(
    [
        new SourceCriterion("c1", SourceCriterionKind.WorkMode, "Remote only", null, new BoardField("workplaceType", "remote", true)),
        new SourceCriterion("c2", SourceCriterionKind.Skill, ".NET or C#"),
    ]);

    private static readonly SourceCriteria RemoteOnNoFluffJobs = new(
    [
        new SourceCriterion("c1", SourceCriterionKind.WorkMode, "Remote only"),
        new SourceCriterion("c2", SourceCriterionKind.Skill, ".NET or C#", null, new BoardField("technology", ".net", false)),
    ]);

    [Fact]
    public async Task TheAddFormListsTheSavedFiltersWithTheirSourcesThenNewFilterPreselectedThenNoFilter()
    {
        var db = await EnglishDatabaseAsync();
        var used = await SeedSavedFilterAsync(db, "Senior .NET remote");
        var unused = await SeedSavedFilterAsync(db, "AI engineering in Kraków");
        await SeedFilteredSourceAsync(db, "Fictional JJIT", used);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: SavedFilterModel());
        var browser = await SignInAsync(factory, google);

        using var response = await browser.GetAsync("/sources");
        var form = EditorForm(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([$"{used}", $"{unused}", "new", "none"], ChoiceRadios().Matches(form).Select(m => m.Groups["value"].Value));
        Assert.Contains("<legend>Filter</legend>", form, StringComparison.Ordinal);
        Assert.Contains("Saved filters · 2", form, StringComparison.Ordinal);
        Assert.Matches($"value=\"{used}\".*?Senior \\.NET remote</span>\\s*<span class=\"choice-users\"[^>]*>Used by <strong>Fictional JJIT</strong>", Regex.Replace(form, "\\s+", " "));
        Assert.Matches($"(?s)value=\"{unused}\".*?AI engineering in Kraków</span>\\s*<span class=\"choice-users\"[^>]*>\\s*<span class=\"unused\">Not used by any source</span>", WebUtility.HtmlDecode(form));
        Assert.Contains("value=\"new\" id=\"choice-new\" checked=\"checked\"", form, StringComparison.Ordinal);
        Assert.Contains("New filter</span>", form, StringComparison.Ordinal);
        Assert.Contains("No filter</span>", form, StringComparison.Ordinal);
        Assert.Contains("name=\"FilterName\"", form, StringComparison.Ordinal);
        Assert.Matches("<textarea[^>]*name=\"Filter\"", form);
        Assert.Contains("value=\"Board\" checked=\"checked\"", form, StringComparison.Ordinal);
        Assert.Contains("Set up and test-read</button>", FormActions(form), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckingANewFilterReadsItWithoutBoardFieldsProposesTheSourceNameAndSavesNothing()
    {
        var db = await EnglishDatabaseAsync();
        var model = SavedFilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", NewFilterFields(token, "Remote .NET", "JustJoinIt", RemoteSentence, filterName: ""));
        var form = EditorForm(await check.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        Assert.Contains("<span class=\"desc\">Remote only</span>", form, StringComparison.Ordinal);
        Assert.Contains("<span class=\"desc\">.NET or C#</span>", form, StringComparison.Ordinal);
        Assert.Matches("name=\"FilterName\"[^>]*value=\"Remote .NET\"", form);
        Assert.Contains("value=\"new\" id=\"choice-new\" checked=\"checked\"", form, StringComparison.Ordinal);
        Assert.Equal(RemoteConfirmed, SourceCriteria.FromJson(Hidden(form, "Criteria")));
        var call = Assert.Single(model.Calls);
        Assert.Contains(call.Messages, m => m.Text.Contains("\"board_fields\":[]", StringComparison.Ordinal));
        Assert.Empty(await RowsAsync(db));
        Assert.Empty(await SavedFiltersAsync(db));
    }

    [Theory]
    [InlineData(null, "Remote .NET")]
    [InlineData("My remote filter", "My remote filter")]
    public async Task ConfirmingANewFilterSavesItWithoutBoardFieldsAndTheSourceWithItsIdAndItsOwnBoardFields(string? typedName, string savedName)
    {
        var db = await EnglishDatabaseAsync();
        var model = SavedFilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");
        using var check = await browser.PostFormAsync("/sources?handler=Check", NewFilterFields(token, "Remote .NET", "JustJoinIt", RemoteSentence));
        var checkedForm = EditorForm(await check.Content.ReadAsStringAsync());

        using var save = await browser.PostFormAsync("/sources", NewFilterConfirmFields(checkedForm, "Remote .NET", "JustJoinIt", RemoteSentence, typedName ?? "Remote .NET"));
        var page = WebUtility.HtmlDecode(await save.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        Assert.Contains("Saved.</strong> The source is in the list.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("judged after the fetch", page, StringComparison.Ordinal);
        var filter = Assert.Single(await SavedFiltersAsync(db)).Filter;
        Assert.Equal((savedName, RemoteSentence), (filter.Name, filter.Sentence));
        Assert.Equal(RemoteConfirmed, SourceCriteria.FromJson(filter.Criteria));
        var source = Assert.Single(await RowsAsync(db));
        Assert.Equal((filter.Id, RemoteSentence), (source.FilterId, source.Filter));
        Assert.Equal(RemoteOnJustJoinIt, SourceCriteria.FromJson(source.Criteria!));
    }

    [Fact]
    public async Task ASecondSourceOnNoFluffJobsPicksTheSavedFilterAndGetsItsOwnBoardFieldsWhileTheFilterStaysUnchanged()
    {
        var db = await EnglishDatabaseAsync();
        var model = SavedFilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");
        using var check = await browser.PostFormAsync("/sources?handler=Check", NewFilterFields(token, "Remote .NET", "JustJoinIt", RemoteSentence));
        var checkedForm = EditorForm(await check.Content.ReadAsStringAsync());
        using var first = await browser.PostFormAsync("/sources", NewFilterConfirmFields(checkedForm, "Remote .NET", "JustJoinIt", RemoteSentence, "My remote filter"));
        var before = Assert.Single(await SavedFiltersAsync(db)).Filter;

        using var page = await browser.GetAsync("/sources");
        var secondToken = Token(EditorForm(await page.Content.ReadAsStringAsync()));
        using var second = await browser.PostFormAsync("/sources", PickFields(secondToken, "Remote .NET NFJ", "NoFluffJobs", before.Id));

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var listing = Assert.Single(await SavedFiltersAsync(db));
        Assert.Equal((before.Name, before.Sentence, before.Criteria, before.UpdatedAt), (listing.Filter.Name, listing.Filter.Sentence, listing.Filter.Criteria, listing.Filter.UpdatedAt));
        Assert.Equal(["Remote .NET", "Remote .NET NFJ"], listing.Sources.Select(s => s.DisplayName));
        var rows = await RowsAsync(db);
        Assert.All(rows, r => Assert.Equal((before.Id, RemoteSentence), (r.FilterId, r.Filter)));
        Assert.Equal(RemoteOnJustJoinIt, SourceCriteria.FromJson(rows[0].Criteria!));
        Assert.Equal(RemoteOnNoFluffJobs, SourceCriteria.FromJson(rows[1].Criteria!));
        Assert.Equal(1, SourceFilterCalls(model));
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("invalid-json")]
    [InlineData("out-of-schema")]
    public async Task AFailedBoardStepStillSavesTheSourceWithTheConfirmedCriteriaAndSaysItsOffersAreJudgedAfterTheFetch(string failure)
    {
        var db = await EnglishDatabaseAsync();
        var filterId = await SeedSavedFilterAsync(db, "Fictional remote");
        var logs = new CollectingLoggerProvider();
        var model = SavedFilterModel(failure switch
        {
            "throws" => ScriptedAnswer.Throw(new LlmRequestFailedException(503, "made-up failure")),
            "invalid-json" => ScriptedAnswer.Reply("not json"),
            _ => ScriptedAnswer.Reply("""{"fields":"none"}"""),
        });
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, logs: logs, model: model);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var save = await browser.PostFormAsync("/sources", PickFields(token, "Fictional NFJ", "NoFluffJobs", filterId));
        var page = WebUtility.HtmlDecode(await save.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        Assert.Contains("The board's search fields could not be worked out for this source.", page, StringComparison.Ordinal);
        Assert.Contains("its offers are judged after the fetch", page, StringComparison.Ordinal);
        var source = Assert.Single(await RowsAsync(db));
        Assert.Equal(filterId, source.FilterId);
        Assert.Equal(RemoteConfirmed, SourceCriteria.FromJson(source.Criteria!));
        var fellBack = Assert.Single(logs.Entries, e => e.Message.StartsWith("source board fields fell back:", StringComparison.Ordinal));
        Assert.Contains(fellBack.State, p => p.Key == "Reason" && p.Value is string reason && reason.Length > 0 && !reason.Contains(' ', StringComparison.Ordinal));
    }

    [Fact]
    public async Task ANewFilterIsStillSavedWhenTheBoardStepFails()
    {
        var db = await EnglishDatabaseAsync();
        var model = SavedFilterModel(ScriptedAnswer.Throw(new LlmRequestFailedException(503, "made-up failure")));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");
        using var check = await browser.PostFormAsync("/sources?handler=Check", NewFilterFields(token, "Fictional NFJ", "NoFluffJobs", RemoteSentence));
        var checkedForm = EditorForm(await check.Content.ReadAsStringAsync());

        using var save = await browser.PostFormAsync("/sources", NewFilterConfirmFields(checkedForm, "Fictional NFJ", "NoFluffJobs", RemoteSentence, "Fictional NFJ"));

        Assert.Contains("its offers are judged after the fetch", WebUtility.HtmlDecode(await save.Content.ReadAsStringAsync()), StringComparison.Ordinal);
        var filter = Assert.Single(await SavedFiltersAsync(db)).Filter;
        var source = Assert.Single(await RowsAsync(db));
        Assert.Equal(filter.Id, source.FilterId);
        Assert.Equal(RemoteConfirmed, SourceCriteria.FromJson(source.Criteria!));
    }

    [Fact]
    public async Task NoFilterSavesASourceWithoutFilterCriteriaOrSavedFilterAndWithoutAModelCall()
    {
        var db = await EnglishDatabaseAsync();
        await SeedSavedFilterAsync(db, "Fictional remote");
        var model = SavedFilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var save = await browser.PostFormAsync("/sources", [.. Fields(token, "Fictional whole board", "JustJoinIt", RemoteSentence), new("FilterChoice", "none")]);

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var source = Assert.Single(await RowsAsync(db));
        Assert.Equal(((string?)null, (string?)null, (long?)null), (source.Filter, source.Criteria, source.FilterId));
        Assert.Empty(model.Calls);
        Assert.Single(await SavedFiltersAsync(db));
    }

    [Theory]
    [InlineData("filter-b")]
    [InlineData("website")]
    public async Task PickingAnotherFilterOrBoardGivesFreshBoardFieldsANewKeyAndNeverFetchedAndLeavesTheFiltersAlone(string change)
    {
        var db = await EnglishDatabaseAsync();
        var a = await SeedSavedFilterAsync(db, "Fictional A");
        var b = await SeedSavedFilterAsync(db, "Fictional B", "zdalnie, Python", """{"criteria":[{"id":"c1","kind":"Skill","description":"Python"}]}""");
        var id = await SeedFilteredSourceAsync(db, "Fictional JJIT", a);
        var before = Assert.Single(await RowsAsync(db));
        var filtersBefore = FilterSnapshot(await SavedFiltersAsync(db));
        var model = SavedFilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, $"/sources?edit={id}");
        var (website, choice) = change == "website" ? ("NoFluffJobs", a) : ("JustJoinIt", b);

        using var save = await browser.PostFormAsync("/sources", PickFields(token, "Fictional JJIT", website, choice, id));
        using var reload = await browser.GetAsync("/sources");

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var after = Assert.Single(await RowsAsync(db));
        Assert.Equal((id, choice), (after.Id, after.FilterId));
        Assert.NotEqual(before.ArchiveKey, after.ArchiveKey);
        Assert.Null(after.LastRunAt);
        Assert.Equal(1, BoardFieldCalls(model));
        if (change == "website")
        {
            Assert.Equal((RemoteSentence, RemoteOnNoFluffJobs), (after.Filter, SourceCriteria.FromJson(after.Criteria!)));
        }
        else
        {
            Assert.Equal("zdalnie, Python", after.Filter);
            Assert.Equal(
                new SourceCriteria([new SourceCriterion("c1", SourceCriterionKind.Skill, "Python", null, new BoardField("workplaceType", "remote", true))]),
                SourceCriteria.FromJson(after.Criteria!));
        }

        Assert.Equal(filtersBefore, FilterSnapshot(await SavedFiltersAsync(db), withUsers: false));
        Assert.Contains("Never fetched", SourceRow(await reload.Content.ReadAsStringAsync(), "Fictional JJIT"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EditingToNoFilterClearsTheCopyAndTheLinkSoTheFilterCanBeRemoved()
    {
        var db = await EnglishDatabaseAsync();
        var a = await SeedSavedFilterAsync(db, "Fictional A");
        var id = await SeedFilteredSourceAsync(db, "Fictional JJIT", a);
        var before = Assert.Single(await RowsAsync(db));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: SavedFilterModel());
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, $"/sources?edit={id}");

        using var save = await browser.PostFormAsync("/sources", [.. Fields(token, "Fictional JJIT", "JustJoinIt", "", id: id), new("FilterChoice", "none")]);

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var after = Assert.Single(await RowsAsync(db));
        Assert.Equal(((string?)null, (string?)null, (long?)null), (after.Filter, after.Criteria, after.FilterId));
        Assert.NotEqual(before.ArchiveKey, after.ArchiveKey);
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.Equal(SourceFilterRemovalOutcome.Removed, (await new SourceFilterStore(context).RemoveAsync(a, default)).Outcome);
    }

    [Fact]
    public async Task ARenameOrToggleWithTheSameFilterPreselectsItKeepsTheKeyCriteriaAndLinkAndCallsNoModel()
    {
        var db = await EnglishDatabaseAsync();
        var a = await SeedSavedFilterAsync(db, "Fictional A");
        var id = await SeedFilteredSourceAsync(db, "Fictional JJIT", a);
        var before = Assert.Single(await RowsAsync(db));
        var model = SavedFilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        using var edit = await browser.GetAsync($"/sources?edit={id}");
        var form = EditorForm(await edit.Content.ReadAsStringAsync());
        Assert.Contains($"value=\"{a}\" checked=\"checked\"", form, StringComparison.Ordinal);

        using var save = await browser.PostFormAsync("/sources", PickFields(Token(form), "Fictional JJIT renamed", "JustJoinIt", a, id, enabled: false));

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var after = Assert.Single(await RowsAsync(db));
        Assert.Equal(("Fictional JJIT renamed", false), (after.DisplayName, after.Enabled));
        Assert.Equal((before.ArchiveKey, before.Criteria, before.Filter, (long?)a, before.LastRunAt), (after.ArchiveKey, after.Criteria, after.Filter, after.FilterId, after.LastRunAt));
        Assert.Empty(model.Calls);
    }

    [Fact]
    public async Task ABoardWithASavedFilterIsSetUpWithItsStoredCriteriaWithoutAModelCallOrUseAndSavedLinkedToIt()
    {
        var db = await EnglishDatabaseAsync();
        var filterId = await SeedSavedFilterAsync(db, "Fictional remote");
        var model = SavedFilterModel();
        var setup = new FakeBoardSetup();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");
        var choice = filterId.ToString(CultureInfo.InvariantCulture);

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional board", BoardAddress, "", choice: choice));
        var pending = Hidden(EditorForm(await check.Content.ReadAsStringAsync()), "PendingSetup");

        Assert.Equal(RemoteConfirmed, Assert.Single(setup.Criteria));
        Assert.Equal(0, SourceFilterCalls(model));
        Assert.Empty(model.Calls);
        Assert.Equal(0, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter));
        Assert.Empty(await RowsAsync(db));

        using var confirm = await browser.PostFormAsync("/sources", BoardFields(token, "Fictional board", BoardAddress, "", pending: pending, choice: choice));

        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        var stored = Assert.Single(await RowsAsync(db));
        Assert.Equal(("Board", (long?)filterId, RemoteSentence), (stored.Kind, stored.FilterId, stored.Filter));
        Assert.Equal(RemoteConfirmed, SourceCriteria.FromJson(stored.Criteria!));
        Assert.NotNull(stored.ReadPlan);
        var listing = Assert.Single(await SavedFiltersAsync(db));
        Assert.Equal(["Fictional board"], listing.Sources.Select(s => s.DisplayName));
        using var reload = await browser.GetAsync("/sources");
        Assert.Contains("Used by <strong>Fictional board</strong>", await reload.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABoardWithANewFilterParsesTheSentenceOnceAndSavesTheFilterAndTheBoardTogether()
    {
        var db = await EnglishDatabaseAsync();
        var model = FilterModel();
        var setup = new FakeBoardSetup();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional board", BoardAddress, BoardFilter, choice: "new", filterName: "Fictional B2B"));
        var pending = Hidden(EditorForm(await check.Content.ReadAsStringAsync()), "PendingSetup");
        using var confirm = await browser.PostFormAsync("/sources", BoardFields(token, "Fictional board", BoardAddress, BoardFilter, pending: pending, choice: "new", filterName: "Fictional B2B"));

        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        Assert.Single(model.Calls);
        Assert.Equal(1, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter));
        string[] parsed = ["Remote only", "B2B contract", "At least 100 PLN per hour"];
        Assert.Equal(parsed, Assert.Single(setup.Criteria).Criteria.Select(c => c.Description));
        var filter = Assert.Single(await SavedFiltersAsync(db)).Filter;
        Assert.Equal(("Fictional B2B", BoardFilter), (filter.Name, filter.Sentence));
        Assert.Equal(parsed, SourceCriteria.FromJson(filter.Criteria).Criteria.Select(c => c.Description));
        var stored = Assert.Single(await RowsAsync(db));
        Assert.Equal(((long?)filter.Id, BoardFilter), (stored.FilterId, stored.Filter));
        Assert.Equal(SourceCriteria.FromJson(filter.Criteria), SourceCriteria.FromJson(stored.Criteria!));
    }

    public static TheoryData<string, string> RefusedNewFilterSaves => new()
    {
        { "unchecked", "Check this filter and confirm its criteria before saving." },
        { "changed", "The filter changed after its check. Check it again and confirm." },
        { "blank-name", "Give the filter a name, up to 100 characters." },
        { "long-name", "The filter name is longer than 100 characters." },
        { "empty-sentence", "Write what you want, or choose No filter." },
        { "unknown-filter", "That saved filter no longer exists. Choose another one." },
    };

    [Theory]
    [MemberData(nameof(RefusedNewFilterSaves))]
    public async Task ARefusedSaveShowsAFixedMessageKeepsTheTypedValuesAndWritesNeitherTable(string reason, string message)
    {
        var db = await EnglishDatabaseAsync();
        var existing = await SeedSavedFilterAsync(db, "Fictional A");
        var model = SavedFilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");
        using var check = await browser.PostFormAsync("/sources?handler=Check", NewFilterFields(token, "Fictional kept", "JustJoinIt", RemoteSentence));
        var checkedForm = EditorForm(await check.Content.ReadAsStringAsync());
        var fields = reason switch
        {
            "unchecked" => NewFilterFields(token, "Fictional kept", "JustJoinIt", RemoteSentence, "My filter"),
            "changed" => NewFilterConfirmFields(checkedForm, "Fictional kept", "JustJoinIt", RemoteSentence + " i AI", "My filter"),
            "blank-name" => NewFilterConfirmFields(checkedForm, "Fictional kept", "JustJoinIt", RemoteSentence, "   "),
            "long-name" => NewFilterConfirmFields(checkedForm, "Fictional kept", "JustJoinIt", RemoteSentence, new string('f', 101)),
            "empty-sentence" => NewFilterFields(token, "Fictional kept", "JustJoinIt", "", "My filter"),
            _ => PickFields(token, "Fictional kept", "JustJoinIt", existing + 4242),
        };

        using var save = await browser.PostFormAsync("/sources", fields);
        var page = WebUtility.HtmlDecode(await save.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        Assert.Contains("Nothing was saved.", page, StringComparison.Ordinal);
        Assert.Contains($"<span>{message}</span>", page, StringComparison.Ordinal);
        Assert.Contains("value=\"Fictional kept\"", EditorForm(page), StringComparison.Ordinal);
        Assert.Empty(await RowsAsync(db));
        Assert.Equal(existing, Assert.Single(await SavedFiltersAsync(db)).Filter.Id);
        Assert.Equal(0, BoardFieldCalls(model));
    }

    [Fact]
    public async Task ANewFilterSaveWithAFallbackLogsOnlyIdsLengthsCountsAndCodes()
    {
        var db = await EnglishDatabaseAsync();
        var canary = TelemetryCanary.Create();
        var name = "Fictional " + canary.Value;
        var filterName = "Filter " + canary.Value;
        var sentence = "remote " + canary.Value;
        var model = new ScriptedChatClient().Respond(user =>
            user.Contains("\"filter_text\"", StringComparison.Ordinal)
                ? ScriptedAnswer.Reply($$"""{"criteria":[{"kind":"Skill","description":"Python {{canary.Value}}","salary":null,"board_field":null}],"unusable":[]}""")
                : ScriptedAnswer.Throw(new LlmRequestFailedException(503, canary.Value)));
        var logs = new CollectingLoggerProvider();
        await using var google = new FakeGoogle();
        await using (var factory = CreateFactory(db, google, logs: logs, model: model))
        {
            var browser = await SignInAsync(factory, google);
            var token = await EditorTokenAsync(browser, "/sources");
            using var check = await browser.PostFormAsync("/sources?handler=Check", NewFilterFields(token, name, "JustJoinIt", sentence, filterName));
            var checkedForm = EditorForm(await check.Content.ReadAsStringAsync());
            using var save = await browser.PostFormAsync("/sources", NewFilterConfirmFields(checkedForm, name, "JustJoinIt", sentence, filterName));
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        }

        Assert.Single(await RowsAsync(db));
        Assert.Contains(logs.Entries, e => e.Message.StartsWith("source saved:", StringComparison.Ordinal));
        Assert.Contains(logs.Entries, e => e.Message.StartsWith("source board fields fell back:", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains(canary.Value, StringComparison.Ordinal)
            || e.State.Any(p => p.Value?.ToString()?.Contains(canary.Value, StringComparison.Ordinal) == true));
    }

    /// <summary>
    /// A fake model: any sentence reads as <see cref="RemoteConfirmed"/>; justjoin.it adds one field to c1 and No Fluff
    /// Jobs one to c2, or answers No Fluff Jobs with <paramref name="noFluffJobs"/>.
    /// </summary>
    private static ScriptedChatClient SavedFilterModel(ScriptedAnswer? noFluffJobs = null) =>
        new ScriptedChatClient().Respond(user =>
            user.Contains("\"filter_text\"", StringComparison.Ordinal) ? ScriptedAnswer.Reply(RemoteAnswer)
            : user.Contains("\"board\":\"JustJoinIt\"", StringComparison.Ordinal) ? ScriptedAnswer.Reply(JustJoinItFields)
            : user.Contains("\"board\":\"NoFluffJobs\"", StringComparison.Ordinal) ? noFluffJobs ?? ScriptedAnswer.Reply(NoFluffJobsFields)
            : null);

    private static int SourceFilterCalls(ScriptedChatClient model) =>
        model.Calls.Count(c => c.Messages.Any(m => m.Role == Microsoft.Extensions.AI.ChatRole.User && m.Text.Contains("\"filter_text\"", StringComparison.Ordinal)));

    private static int BoardFieldCalls(ScriptedChatClient model) => model.Calls.Count - SourceFilterCalls(model);

    private static async Task<long> SeedSavedFilterAsync(
        string db, string name, string sentence = RemoteSentence, string? criteria = null)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        return (await new SourceFilterStore(context).AddAsync(name, sentence, criteria ?? RemoteConfirmed.ToJson(), default)).Id;
    }

    /// <summary>A justjoin.it source using saved filter <paramref name="filterId"/>, with its board-field copy and a recorded fetch.</summary>
    private static async Task<long> SeedFilteredSourceAsync(string db, string name, long filterId)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        var store = new OfferSourceStore(context);
        var source = await store.AddAsync(name, OfferSource.JustJoinItKind, JustJoinItOfferSource.SearchEndpoint, RemoteSentence, RemoteOnJustJoinIt.ToJson(), null, filterId, true, default);
        await store.RecordFetchResultAsync(source.ArchiveKey, new(new DateTimeOffset(2026, 12, 20, 6, 0, 0, TimeSpan.Zero), OfferSourceFetchStatus.Succeeded, 12, null), default);
        return source.Id;
    }

    private static async Task<IReadOnlyList<SourceFilterListing>> SavedFiltersAsync(string db)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        return await new SourceFilterStore(context).ListAsync(default);
    }

    private static List<string> FilterSnapshot(IEnumerable<SourceFilterListing> filters, bool withUsers = false) =>
        [.. filters.Select(f => string.Join('|', f.Filter.Id, f.Filter.Name, f.Filter.Sentence, f.Filter.Criteria,
            f.Filter.UpdatedAt.ToString("O", CultureInfo.InvariantCulture), withUsers ? f.Sources.Count : 0))];

    private static List<KeyValuePair<string, string>> NewFilterFields(
        string token, string name, string website, string filter, string? filterName = null) =>
        [.. Fields(token, name, website, filter), new("FilterChoice", "new"), new("FilterName", filterName ?? name)];

    private static List<KeyValuePair<string, string>> NewFilterConfirmFields(string checkedForm, string name, string website, string filter, string filterName) =>
        [.. ConfirmFields(checkedForm, name, website, filter), new("FilterChoice", "new"), new("FilterName", filterName)];

    private static List<KeyValuePair<string, string>> PickFields(string token, string name, string website, long filterId, long? id = null, bool enabled = true) =>
        [.. Fields(token, name, website, "", enabled: enabled, id: id), new("FilterChoice", filterId.ToString(CultureInfo.InvariantCulture))];

    [GeneratedRegex("<input type=\"radio\" name=\"FilterChoice\" value=\"(?<value>[^\"]+)\"")]
    private static partial Regex ChoiceRadios();
}
