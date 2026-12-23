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

    private static readonly SourceCriteria RemoteConfirmed = new(
    [
        new SourceCriterion("c1", SourceCriterionKind.WorkMode, "Remote only"),
        new SourceCriterion("c2", SourceCriterionKind.Skill, ".NET or C#"),
    ]);

    [Fact]
    public async Task TheAddFormListsTheSavedFiltersWithTheirSourcesThenNewFilterPreselectedThenNoFilter()
    {
        var db = await EnglishDatabaseAsync();
        var used = await SeedSavedFilterAsync(db, "Senior .NET remote");
        var unused = await SeedSavedFilterAsync(db, "AI engineering in Kraków");
        await SeedFilteredSourceAsync(db, "Fictional board A", used);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: SavedFilterModel());
        var browser = await SignInAsync(factory, google);

        using var response = await browser.GetAsync("/sources");
        var form = EditorForm(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([$"{used}", $"{unused}", "new", "none"], ChoiceRadios().Matches(form).Select(m => m.Groups["value"].Value));
        Assert.Contains("<legend>Filter</legend>", form, StringComparison.Ordinal);
        Assert.Contains("Saved filters · 2", form, StringComparison.Ordinal);
        Assert.Matches($"value=\"{used}\".*?Senior \\.NET remote</span>\\s*<span class=\"choice-users\"[^>]*>Used by <strong>Fictional board A</strong>", Regex.Replace(form, "\\s+", " "));
        Assert.Matches($"(?s)value=\"{unused}\".*?AI engineering in Kraków</span>\\s*<span class=\"choice-users\"[^>]*>\\s*<span class=\"unused\">Not used by any source</span>", WebUtility.HtmlDecode(form));
        Assert.Contains("value=\"new\" id=\"choice-new\" checked=\"checked\"", form, StringComparison.Ordinal);
        Assert.Contains("New filter</span>", form, StringComparison.Ordinal);
        Assert.Contains("No filter</span>", form, StringComparison.Ordinal);
        Assert.Contains("name=\"FilterName\"", form, StringComparison.Ordinal);
        Assert.Matches("<textarea[^>]*name=\"Filter\"", form);
        Assert.Contains("<input type=\"hidden\" name=\"Website\" value=\"Board\">", form, StringComparison.Ordinal);
        Assert.Contains("Set up and test-read</button>", FormActions(form), StringComparison.Ordinal);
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

    /// <summary>A fake model: any sentence reads as <see cref="RemoteConfirmed"/>.</summary>
    private static ScriptedChatClient SavedFilterModel() =>
        new ScriptedChatClient().Respond(user =>
            user.Contains("\"filter_text\"", StringComparison.Ordinal) ? ScriptedAnswer.Reply(RemoteAnswer) : null);

    private static int SourceFilterCalls(ScriptedChatClient model) =>
        model.Calls.Count(c => c.Messages.Any(m => m.Role == Microsoft.Extensions.AI.ChatRole.User && m.Text.Contains("\"filter_text\"", StringComparison.Ordinal)));

    private static async Task<long> SeedSavedFilterAsync(
        string db, string name, string sentence = RemoteSentence, string? criteria = null)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        return (await new SourceFilterStore(context).AddAsync(name, sentence, criteria ?? RemoteConfirmed.ToJson(), default)).Id;
    }

    /// <summary>A board source using saved filter <paramref name="filterId"/>, with its copy of the criteria and a recorded fetch.</summary>
    private static async Task<long> SeedFilteredSourceAsync(string db, string name, long filterId)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        var store = new OfferSourceStore(context);
        var source = await store.AddAsync(name, OfferSource.BoardKind, BoardAddress, RemoteSentence, RemoteConfirmed.ToJson(), VerifiedPlan("remote").ToJson(), filterId, true, default);
        await store.RecordFetchResultAsync(source.ArchiveKey, new(new DateTimeOffset(2026, 12, 20, 6, 0, 0, TimeSpan.Zero), OfferSourceFetchStatus.Succeeded, 12, null), default);
        return source.Id;
    }

    private static async Task<IReadOnlyList<SourceFilterListing>> SavedFiltersAsync(string db)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        return await new SourceFilterStore(context).ListAsync(default);
    }

    [GeneratedRegex("<input type=\"radio\" name=\"FilterChoice\" value=\"(?<value>[^\"]+)\"")]
    private static partial Regex ChoiceRadios();
}
