using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;

namespace JobRadar.Api.Tests.Filters;

/// <summary>#294: editing a saved filter's sentence on /filters, with a check, a warning and a confirm that updates every source.</summary>
public sealed partial class FiltersPageTests
{
    private const string NewSentence = "zdalnie albo hybrydowo w Krakowie, backend w Pythonie";

    private const string NewCriteriaAnswer = """
        {"criteria":[
          {"kind":"WorkMode","description":"Remote or hybrid in Kraków","salary":null,"board_field":null},
          {"kind":"Skill","description":"Python backend","salary":null,"board_field":null}
        ],"unusable":[]}
        """;

    private const string JustJoinItFields = """{"fields":[{"id":"c1","name":"workplaceType","value":"remote","covers_fully":true}]}""";
    private const string NoFluffJobsFields = """{"fields":[{"id":"c2","name":"technology","value":"python","covers_fully":false}]}""";

    private static readonly SourceCriteria Confirmed = new(
    [
        new SourceCriterion("c1", SourceCriterionKind.WorkMode, "Remote or hybrid in Kraków"),
        new SourceCriterion("c2", SourceCriterionKind.Skill, "Python backend"),
    ]);

    [Fact]
    public async Task CheckingANewSentenceShowsTheCriteriaBothSourcesAndTheWarningAndSavesNothing()
    {
        var db = await EnglishDatabaseAsync();
        var id = await SeedFilterAsync(db, "Fictional remote B2B", RemoteSentence, RemoteCriteria);
        await SeedSourceAsync(db, "Fictional JJIT", id);
        await SeedSourceAsync(db, "Fictional NFJ", id, OfferSource.NoFluffJobsKind);
        var before = await SourceRowsAsync(db);
        var model = EditModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var token = await EditTokenAsync(browser, id);

        using var response = await browser.PostFormAsync("/filters?handler=CheckSentence", CheckFields(token, id, NewSentence));
        var raw = ConfirmForm(await response.Content.ReadAsStringAsync());
        var confirm = WebUtility.HtmlDecode(raw);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        foreach (var text in new[] { "Remote or hybrid in Kraków", "Python backend", "Fictional JJIT", "Fictional NFJ", "justjoin.it", "No Fluff Jobs" })
        {
            Assert.Contains(text, confirm, StringComparison.Ordinal);
        }

        Assert.Contains("Offers that <strong>the next run fetches</strong> for these sources are judged with the new criteria.", confirm, StringComparison.Ordinal);
        Assert.Contains("costs money · model calls", confirm, StringComparison.Ordinal);
        Assert.Contains("Offers stored earlier <strong>are not judged again</strong>.", confirm, StringComparison.Ordinal);
        Assert.Equal(NewSentence, HiddenValue(raw, "CheckedSentence"));
        Assert.Equal(Confirmed, SourceCriteria.FromJson(HiddenValue(raw, "Criteria")));
        var stored = Assert.Single(await FiltersAsync(db));
        Assert.Equal(RemoteSentence, stored.Filter.Sentence);
        Assert.Equal(SourceCriteria.FromJson(RemoteCriteria), SourceCriteria.FromJson(stored.Filter.Criteria));
        Assert.Equal(Snapshot(before), Snapshot(await SourceRowsAsync(db)));
        Assert.Equal(0, BoardFieldCalls(model));
    }

    [Fact]
    public async Task ConfirmingGivesTheFilterTheNewCriteriaAndEachSourceItsOwnBoardFieldsANewKeyAndNeverFetched()
    {
        var db = await EnglishDatabaseAsync();
        var id = await SeedFilterAsync(db, "Fictional remote B2B", RemoteSentence, RemoteCriteria);
        var jjit = await SeedSourceAsync(db, "Fictional JJIT", id);
        var nfj = await SeedSourceAsync(db, "Fictional NFJ", id, OfferSource.NoFluffJobsKind);
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            var runAt = new DateTimeOffset(2026, 12, 20, 6, 0, 0, TimeSpan.Zero);
            foreach (var source in await store.ListAsync(default))
            {
                await store.RecordFetchResultAsync(source.ArchiveKey, new(runAt, OfferSourceFetchStatus.Succeeded, 12, null), default);
            }
        }

        var before = await SourceRowsAsync(db);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: EditModel());
        var browser = await SignInAsync(factory, google);
        var (token, criteria) = await CheckAsync(browser, id, NewSentence);

        using var response = await browser.PostFormAsync("/filters?handler=ConfirmSentence", ConfirmFields(token, id, NewSentence, NewSentence, criteria));
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("New sentence saved in the filter and in 2 sources.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be worked out", page, StringComparison.Ordinal);
        var filter = Assert.Single(await FiltersAsync(db));
        Assert.Equal(("Fictional remote B2B", NewSentence), (filter.Filter.Name, filter.Filter.Sentence));
        Assert.Equal(Confirmed, SourceCriteria.FromJson(filter.Filter.Criteria));
        var after = await SourceRowsAsync(db);
        Assert.Equal([jjit, nfj], after.Select(s => s.Id));
        var expected = new Dictionary<long, SourceCriteria>
        {
            [jjit] = new([
                new SourceCriterion("c1", SourceCriterionKind.WorkMode, "Remote or hybrid in Kraków", null, new BoardField("workplaceType", "remote", true)),
                new SourceCriterion("c2", SourceCriterionKind.Skill, "Python backend")]),
            [nfj] = new([
                new SourceCriterion("c1", SourceCriterionKind.WorkMode, "Remote or hybrid in Kraków"),
                new SourceCriterion("c2", SourceCriterionKind.Skill, "Python backend", null, new BoardField("technology", "python", false))]),
        };
        foreach (var source in after)
        {
            var old = before.Single(s => s.Id == source.Id);
            Assert.Equal(NewSentence, source.Filter);
            Assert.Equal(expected[source.Id], SourceCriteria.FromJson(source.Criteria!));
            Assert.NotEqual(old.ArchiveKey, source.ArchiveKey);
            Assert.Equal((old.DisplayName, old.Kind, old.Url, old.Enabled, id), (source.DisplayName, source.Kind, source.Url, source.Enabled, source.FilterId));
            Assert.Null(source.LastRunAt);
        }

        using var sources = await browser.GetAsync("/sources");
        var sourcesPage = WebUtility.HtmlDecode(await sources.Content.ReadAsStringAsync());
        Assert.Contains("Never fetched", SourceRowOf(sourcesPage, "Fictional JJIT"), StringComparison.Ordinal);
        Assert.Contains("Never fetched", SourceRowOf(sourcesPage, "Fictional NFJ"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("invalid-json")]
    public async Task AFailedBoardStepStillSavesTheFilterAndBothSourcesAndThePageNamesThatSource(string failure)
    {
        var db = await EnglishDatabaseAsync();
        var id = await SeedFilterAsync(db, "Fictional remote B2B", RemoteSentence, RemoteCriteria);
        var jjit = await SeedSourceAsync(db, "Fictional JJIT", id);
        var nfj = await SeedSourceAsync(db, "Fictional NFJ", id, OfferSource.NoFluffJobsKind);
        var model = EditModel(failure == "throws"
            ? ScriptedAnswer.Throw(new LlmRequestFailedException(503, "made-up failure"))
            : ScriptedAnswer.Reply("not json"));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var (token, criteria) = await CheckAsync(browser, id, NewSentence);

        using var response = await browser.PostFormAsync("/filters?handler=ConfirmSentence", ConfirmFields(token, id, NewSentence, NewSentence, criteria));
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("New sentence saved in the filter and in 2 sources.", page, StringComparison.Ordinal);
        var fallback = Regex.Match(page, "<div class=\"notice-row notice-row-stop\">.*?</ul>", RegexOptions.Singleline).Value;
        Assert.Contains("Board search fields could not be worked out for 1 source:", fallback, StringComparison.Ordinal);
        Assert.Contains("<li>Fictional NFJ</li>", fallback, StringComparison.Ordinal);
        Assert.DoesNotContain("Fictional JJIT", fallback, StringComparison.Ordinal);
        Assert.Equal(NewSentence, Assert.Single(await FiltersAsync(db)).Filter.Sentence);
        var after = await SourceRowsAsync(db);
        Assert.Equal(Confirmed, SourceCriteria.FromJson(after.Single(s => s.Id == nfj).Criteria!));
        Assert.Equal(NewSentence, after.Single(s => s.Id == nfj).Filter);
        Assert.Equal(new BoardField("workplaceType", "remote", true), SourceCriteria.FromJson(after.Single(s => s.Id == jjit).Criteria!).Criteria[0].BoardField);
    }

    public static TheoryData<string, string, string?, string?, string> RefusedEdits => new()
    {
        // handler, sentence, checked sentence, criteria (null: from the check), message
        { "CheckSentence", "", null, null, "Write the filter's sentence." },
        { "CheckSentence", "   ", null, null, "Write the filter's sentence." },
        { "ConfirmSentence", "   ", "   ", null, "Write the filter's sentence." },
        { "ConfirmSentence", NewSentence, "", "", "Check the sentence before saving it." },
        { "ConfirmSentence", NewSentence + " i AI", NewSentence, null, "The sentence changed after the check. Check it again." },
        { "ConfirmSentence", NewSentence, NewSentence, "not json", "Check the sentence before saving it." },
        { "ConfirmSentence", NewSentence, NewSentence, """{"criteria":[{"id":"c1","kind":"Skill","description":"Python","boardField":{"name":"technology","value":"python","coversFully":true}}]}""", "Check the sentence before saving it." },
    };

    [Theory]
    [MemberData(nameof(RefusedEdits))]
    public async Task ABlankUncheckedChangedOrInvalidSentenceShowsAFixedMessageAndChangesNothing(
        string handler, string sentence, string? checkedSentence, string? criteria, string message)
    {
        var db = await EnglishDatabaseAsync();
        var id = await SeedFilterAsync(db, "Fictional remote B2B", RemoteSentence, RemoteCriteria);
        await SeedSourceAsync(db, "Fictional JJIT", id);
        await SeedSourceAsync(db, "Fictional NFJ", id, OfferSource.NoFluffJobsKind);
        var before = await SourceRowsAsync(db);
        var model = EditModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var (token, checkedCriteria) = await CheckAsync(browser, id, NewSentence);
        var fields = handler == "CheckSentence"
            ? CheckFields(token, id, sentence)
            : ConfirmFields(token, id, sentence, checkedSentence ?? NewSentence, criteria ?? checkedCriteria);

        using var response = await browser.PostFormAsync($"/filters?handler={handler}", fields);
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("<strong>Nothing was saved.</strong>", page, StringComparison.Ordinal);
        Assert.Contains($"{message}</p>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("action=\"/filters?handler=ConfirmSentence\"", page, StringComparison.Ordinal);
        var stored = Assert.Single(await FiltersAsync(db));
        Assert.Equal(RemoteSentence, stored.Filter.Sentence);
        Assert.Equal(SourceCriteria.FromJson(RemoteCriteria), SourceCriteria.FromJson(stored.Filter.Criteria));
        Assert.Equal(Snapshot(before), Snapshot(await SourceRowsAsync(db)));
        Assert.Equal(0, BoardFieldCalls(model));
    }

    [Fact]
    public async Task AFailedCheckShowsTheCheckFailedMessageKeepsTheSentenceAndOffersNoConfirm()
    {
        var db = await EnglishDatabaseAsync();
        var id = await SeedFilterAsync(db, "Fictional remote B2B", RemoteSentence, RemoteCriteria);
        await SeedSourceAsync(db, "Fictional JJIT", id);
        var before = await SourceRowsAsync(db);
        var model = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Throw(new LlmRequestFailedException(503, "made-up failure")));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var token = await EditTokenAsync(browser, id);

        using var response = await browser.PostFormAsync("/filters?handler=CheckSentence", CheckFields(token, id, NewSentence));
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("The check failed. Try again.</p>", page, StringComparison.Ordinal);
        var form = Assert.Single(Forms().Matches(page), m => m.Groups["action"].Value == "/filters?handler=CheckSentence").Groups["body"].Value;
        Assert.Contains($">{NewSentence}</textarea>", form, StringComparison.Ordinal);
        Assert.Contains("aria-invalid=\"true\"", form, StringComparison.Ordinal);
        Assert.DoesNotContain("action=\"/filters?handler=ConfirmSentence\"", page, StringComparison.Ordinal);
        Assert.Equal(RemoteSentence, Assert.Single(await FiltersAsync(db)).Filter.Sentence);
        Assert.Equal(Snapshot(before), Snapshot(await SourceRowsAsync(db)));
    }

    [Fact]
    public async Task AFilterNoSourceUsesSaysSoAndIsReplacedWithoutABoardStep()
    {
        var db = await EnglishDatabaseAsync();
        var id = await SeedFilterAsync(db, "Fictional unused", UnusedSentence, UnusedCriteria);
        var model = EditModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var token = await EditTokenAsync(browser, id);
        using var check = await browser.PostFormAsync("/filters?handler=CheckSentence", CheckFields(token, id, NewSentence));
        var raw = ConfirmForm(await check.Content.ReadAsStringAsync());
        var confirm = WebUtility.HtmlDecode(raw);
        Assert.Contains("No source uses <em>this filter</em>", confirm, StringComparison.Ordinal);
        Assert.Contains("Nothing is judged again and nothing costs money.", confirm, StringComparison.Ordinal);

        using var response = await browser.PostFormAsync(
            "/filters?handler=ConfirmSentence", ConfirmFields(Token(raw), id, NewSentence, NewSentence, HiddenValue(raw, "Criteria")));
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("New sentence saved in the filter.", page, StringComparison.Ordinal);
        var stored = Assert.Single(await FiltersAsync(db));
        Assert.Equal(NewSentence, stored.Filter.Sentence);
        Assert.Equal(Confirmed, SourceCriteria.FromJson(stored.Filter.Criteria));
        Assert.Equal(0, BoardFieldCalls(model));
    }

    [Fact]
    public async Task AnUnknownFilterIdAnswersNotFoundOnTheEditFormCheckAndConfirmAndSavesNothing()
    {
        var db = await EnglishDatabaseAsync();
        var id = await SeedFilterAsync(db, "Fictional remote B2B", RemoteSentence, RemoteCriteria);
        await SeedSourceAsync(db, "Fictional JJIT", id);
        var before = await SourceRowsAsync(db);
        var model = EditModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var (token, criteria) = await CheckAsync(browser, id, NewSentence);
        var unknown = id + 4242;

        using var form = await browser.GetAsync($"/filters?edit={unknown}");
        using var check = await browser.PostFormAsync("/filters?handler=CheckSentence", CheckFields(token, unknown, NewSentence));
        using var confirm = await browser.PostFormAsync("/filters?handler=ConfirmSentence", ConfirmFields(token, unknown, NewSentence, NewSentence, criteria));

        foreach (var response in new[] { form, check, confirm })
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        Assert.Equal(RemoteSentence, Assert.Single(await FiltersAsync(db)).Filter.Sentence);
        Assert.Equal(Snapshot(before), Snapshot(await SourceRowsAsync(db)));
        Assert.Equal(0, BoardFieldCalls(model));
    }

    [Fact]
    public async Task ACheckAndAConfirmLogOnlyIdsLengthsCountsAndCodesNeverTheSentenceCriteriaOrSourceNames()
    {
        var db = await EnglishDatabaseAsync();
        var canary = TelemetryCanary.Create();
        var id = await SeedFilterAsync(db, "Fictional remote B2B", RemoteSentence, RemoteCriteria);
        await SeedSourceAsync(db, "Fictional JJIT " + canary.Value, id);
        await SeedSourceAsync(db, "Fictional NFJ " + canary.Value, id, OfferSource.NoFluffJobsKind);
        var sentence = "remote " + canary.Value;
        var model = new ScriptedChatClient().Respond(user =>
            user.Contains("\"filter_text\"", StringComparison.Ordinal)
                ? ScriptedAnswer.Reply($$"""{"criteria":[{"kind":"Skill","description":"Python {{canary.Value}}","salary":null,"board_field":null}],"unusable":[]}""")
                : user.Contains("\"board\":\"JustJoinIt\"", StringComparison.Ordinal)
                    ? ScriptedAnswer.Reply("""{"fields":[{"id":"c1","name":"categories","value":"python","covers_fully":true}]}""")
                    : ScriptedAnswer.Throw(new LlmRequestFailedException(503, canary.Value)));
        var logs = new CollectingLoggerProvider();
        await using var otlp = new OtlpTestReceiver();
        await using var google = new FakeGoogle();
        using var output = new CapturedConsole();
        await using (var factory = CreateFactory(db, google, otlp: otlp, logs: logs, model: model))
        {
            var browser = await SignInAsync(factory, google);
            var (token, criteria) = await CheckAsync(browser, id, sentence);
            using var confirmed = await browser.PostFormAsync("/filters?handler=ConfirmSentence", ConfirmFields(token, id, sentence, sentence, criteria));
            Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        }

        Assert.Equal(["CriteriaCount", "Id", "SentenceLength", "SourceCount"],
            Keys(Assert.Single(logs.Entries, e => e.Message.StartsWith("filter sentence checked:", StringComparison.Ordinal))));
        var saved = Assert.Single(logs.Entries, e => e.Message.StartsWith("filter sentence saved:", StringComparison.Ordinal));
        Assert.Equal(["CriteriaCount", "FallbackCount", "Id", "SentenceLength", "SourceCount"], Keys(saved));
        Assert.Contains(saved.State, p => p.Key == "FallbackCount" && p.Value is 1);
        var fallback = Assert.Single(logs.Entries, e => e.Message.StartsWith("filter source board fields fell back:", StringComparison.Ordinal));
        Assert.Equal(["Id", "Reason", "SourceId"], Keys(fallback));
        Assert.Contains(fallback.State, p => p.Key == "Reason" && (string?)p.Value == BoardFieldsFallbacks.RequestFailed);
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains(canary.Value, StringComparison.Ordinal)
            || e.State.Any(p => p.Value?.ToString()?.Contains(canary.Value, StringComparison.Ordinal) == true));
        Assert.True(await otlp.WaitUntilAsync(r => Otlp.DetailedLogs(r.Where(x => x.Path == "/v1/logs")).Any(l => l.Body.StartsWith("filter sentence saved:", StringComparison.Ordinal))));
        canary.AssertAbsentFrom(otlp);
        canary.AssertAbsentFrom(output);
    }

    /// <summary>
    /// A fake model on the source-filter step: it reads any sentence into <see cref="Confirmed"/>, adds one justjoin.it field
    /// to c1 and one No Fluff Jobs field to c2, or answers No Fluff Jobs with <paramref name="noFluffJobs"/>.
    /// </summary>
    private static ScriptedChatClient EditModel(ScriptedAnswer? noFluffJobs = null) =>
        new ScriptedChatClient().Respond(user =>
            user.Contains("\"filter_text\"", StringComparison.Ordinal) ? ScriptedAnswer.Reply(NewCriteriaAnswer)
            : user.Contains("\"board\":\"JustJoinIt\"", StringComparison.Ordinal) ? ScriptedAnswer.Reply(JustJoinItFields)
            : user.Contains("\"board\":\"NoFluffJobs\"", StringComparison.Ordinal) ? noFluffJobs ?? ScriptedAnswer.Reply(NoFluffJobsFields)
            : null);

    private static int BoardFieldCalls(ScriptedChatClient model) =>
        model.Calls.Count(c => c.Messages.Any(m => m.Role == Microsoft.Extensions.AI.ChatRole.User && !m.Text.Contains("\"filter_text\"", StringComparison.Ordinal)));

    private static async Task<string> EditTokenAsync(TestBrowser browser, long id)
    {
        using var response = await browser.GetAsync($"/filters?edit={id}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var form = Assert.Single(Forms().Matches(await response.Content.ReadAsStringAsync()), m => m.Groups["action"].Value == "/filters?handler=CheckSentence");
        return Token(form.Groups["body"].Value);
    }

    /// <summary>Opens the edit form and checks <paramref name="sentence"/>; returns the confirm form's token and criteria.</summary>
    private static async Task<(string Token, string Criteria)> CheckAsync(TestBrowser browser, long id, string sentence)
    {
        var token = await EditTokenAsync(browser, id);
        using var response = await browser.PostFormAsync("/filters?handler=CheckSentence", CheckFields(token, id, sentence));
        var confirm = ConfirmForm(await response.Content.ReadAsStringAsync());
        return (Token(confirm), HiddenValue(confirm, "Criteria"));
    }

    private static string ConfirmForm(string page) =>
        Assert.Single(Forms().Matches(page), m => m.Groups["action"].Value == "/filters?handler=ConfirmSentence").Groups["body"].Value;

    private static string HiddenValue(string form, string name)
    {
        var field = Regex.Match(form, $"<input type=\"hidden\" name=\"{name}\" value=\"(?<value>[^\"]*)\"");
        Assert.True(field.Success, $"No hidden {name} field in the form.");
        return WebUtility.HtmlDecode(field.Groups["value"].Value);
    }

    private static List<KeyValuePair<string, string>> CheckFields(string token, long id, string sentence) =>
        [new("__RequestVerificationToken", token), new("Id", id.ToString(CultureInfo.InvariantCulture)), new("Sentence", sentence)];

    private static List<KeyValuePair<string, string>> ConfirmFields(string token, long id, string sentence, string checkedSentence, string criteria) =>
        [.. CheckFields(token, id, sentence), new("CheckedSentence", checkedSentence), new("Criteria", criteria)];

    private static string SourceRowOf(string page, string name) =>
        Assert.Single(SourceRows().Matches(page), m => m.Value.Contains($">{name}</h3>", StringComparison.Ordinal)).Value;

    [GeneratedRegex("<li class=\"source[ \"].*?</li>\\s*(?=<li class=\"source|</ul>\\s*</section>)", RegexOptions.Singleline)]
    private static partial Regex SourceRows();
}
