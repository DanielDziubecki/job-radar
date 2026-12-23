using System.Globalization;
using System.Net;
using System.Text.Json;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Storage;
using Microsoft.Extensions.AI;

namespace JobRadar.Api.Tests.Sources;

/// <summary>
/// #305: 'Check filter' asks for criteria in the stored language (Polish when none is stored); the confirm and saved
/// criteria don't depend on the language.
/// </summary>
public sealed partial class SourcesPageTests
{
    [Theory]
    [InlineData(null, "Polish")]
    [InlineData("pl", "Polish")]
    [InlineData("en", "English")]
    public async Task ACheckAsksTheModelForDescriptionsInTheStoredLanguageOrPolishWhenNoneIsStored(string? stored, string expected)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SourceFilterAllowanceSeeds.SeedApprovalAsync(db, SourceFilterAllowanceSeeds.Ample);
        if (stored is not null)
        {
            await ProfileTexts.StoreLanguageAsync(db, stored);
        }

        var model = FilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", Fields(token, "Fictional language", "JustJoinIt", PolishFilter));

        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        var call = Assert.Single(model.Calls);
        Assert.Equal(expected, UserJson(call).GetProperty("language").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AConfirmOfAPolishCheckSavesItsCriteriaUnchangedEvenAfterTheLanguageSwitchesToEnglish(bool switchToEnglish)
    {
        var db = await PolishDatabaseAsync();
        var model = PolishFilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");
        using var check = await browser.PostFormAsync("/sources?handler=Check", Fields(token, "Fictional zdalnie", "JustJoinIt", PolishFilter));
        var checkedForm = EditorForm(await check.Content.ReadAsStringAsync());
        var checkedCriteria = Hidden(checkedForm, "Criteria");
        if (switchToEnglish)
        {
            await ProfileTexts.StoreLanguageAsync(db, "en");
        }

        using var confirm = await browser.PostFormAsync("/sources", ConfirmFields(checkedForm, "Fictional zdalnie", "JustJoinIt", PolishFilter));

        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        var page = await confirm.Content.ReadAsStringAsync();
        Assert.DoesNotContain("id=\"filter-error\"", page, StringComparison.Ordinal);
        var stored = Assert.Single(await RowsAsync(db));
        Assert.Equal(PolishFilter, stored.Filter);
        var criteria = SourceCriteria.FromJson(Assert.IsType<string>(stored.Criteria));
        Assert.Equal(SourceCriteria.FromJson(checkedCriteria).ToJson(), criteria.ToJson());
        Assert.Equal(["Praca wyłącznie zdalna", "Umowa B2B", "Co najmniej 100 PLN za godzinę"], criteria.Criteria.Select(c => c.Description));
        Assert.Equal(1, SourceFilterCalls(model));
    }

    [Fact]
    public async Task CriteriaSavedInEnglishStayUnchangedWhenTheLanguageBecomesPolishAndTheSourceIsOpened()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var englishCriteria = new SourceCriteria([new SourceCriterion("c1", SourceCriterionKind.WorkMode, "Remote only", null, null)]).ToJson();
        long id;
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            id = (await new OfferSourceStore(context).AddAsync(
                "Fictional english board", "JustJoinIt", "https://justjoin.it/api/offers/search", "remote only", englishCriteria, true, default)).Id;
        }

        var before = Assert.Single(await RowsAsync(db));
        await ProfileTexts.StoreLanguageAsync(db, "pl");
        var model = FilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);

        using var list = await browser.GetAsync("/sources");
        using var edit = await browser.GetAsync("/sources?edit=" + id.ToString(CultureInfo.InvariantCulture));

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (list.StatusCode, edit.StatusCode));
        var after = Assert.Single(await RowsAsync(db));
        Assert.Equal((before.Filter, before.Criteria), (after.Filter, after.Criteria));
        Assert.Equal("Remote only", Assert.Single(SourceCriteria.FromJson(after.Criteria!).Criteria).Description);
        Assert.Empty(model.Calls);
    }

    /// <summary>A fake source-filter model that answers with Polish descriptions.</summary>
    private static ScriptedChatClient PolishFilterModel() =>
        new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("""
            {"criteria":[
              {"kind":"WorkMode","description":"Praca wyłącznie zdalna","salary":null,"board_field":null},
              {"kind":"Contract","description":"Umowa B2B","salary":null,"board_field":null},
              {"kind":"SalaryFloor","description":"Co najmniej 100 PLN za godzinę","salary":{"amount":100,"currency":"PLN","period":"Hour"},"board_field":null}
            ],"unusable":[]}
            """));

    private static JsonElement UserJson(FakeChatCall call)
    {
        using var document = JsonDocument.Parse(Assert.Single(call.Messages, m => m.Role == ChatRole.User).Text);
        return document.RootElement.Clone();
    }
}
