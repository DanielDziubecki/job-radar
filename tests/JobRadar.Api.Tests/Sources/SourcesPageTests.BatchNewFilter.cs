using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;

namespace JobRadar.Api.Tests.Sources;

/// <summary>
/// #363: the 'Add several boards' form with a new filter: 'Check filter' parses the sentence once, and the submit saves
/// it as one shared <c>source_filters</c> row that every added source uses, with no parse per address.
/// </summary>
public sealed partial class SourcesPageTests
{
    private const string BatchSentence = "remote B2B from 100 PLN an hour";

    private static readonly string[] FiveBatchAddresses =
    [
        "https://one.example.test/jobs",
        "https://two.example.test/jobs",
        "https://three.example.test/jobs",
        "https://four.example.test/jobs",
        "https://five.example.test/jobs",
    ];

    [Fact]
    public async Task ABatchCheckOfANewFilterMakesOneModelCallRecordsOneUseAndCarriesTheSentenceAndCriteriaHidden()
    {
        var db = await EnglishDatabaseAsync();
        var model = FilterModel();
        var setup = new FakeBoardSetup();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await BatchTokenAsync(browser);

        using var check = await browser.PostFormAsync("/sources?handler=BatchCheck", NewFilterFields(token, string.Join('\n', FiveBatchAddresses), BatchSentence));

        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        Assert.Single(model.Calls);
        Assert.Equal(1, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter));
        var raw = BatchForm(await check.Content.ReadAsStringAsync());
        var form = WebUtility.HtmlDecode(raw);
        Assert.Contains("value=\"new\" id=\"batch-choice-new\" checked=\"checked\"", form, StringComparison.Ordinal);
        foreach (var description in new[] { "Remote only", "B2B contract", "At least 100 PLN per hour" })
        {
            Assert.Contains($"<span class=\"desc\">{description}</span>", form, StringComparison.Ordinal);
        }

        Assert.Equal(BatchSentence, Hidden(raw, "CheckedFilter"));
        Assert.Equal(3, Core.Ingestion.SourceCriteria.FromJson(Hidden(raw, "Criteria")).Criteria.Count);
        Assert.Contains("shared by all <strong>5</strong> boards", form, StringComparison.Ordinal);
        Assert.Empty(await SavedFiltersAsync(db));
        Assert.Empty(await RowsAsync(db));
        Assert.Empty(setup.Calls);
    }

    [Fact]
    public async Task CheckingANewFilterThenAddingFiveAddressesMakesOneCallAndOneSharedFilterRowUsedByEveryAddedSource()
    {
        var db = await EnglishDatabaseAsync();
        var model = FilterModel();
        var setup = new FakeBoardSetup();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await BatchTokenAsync(browser);
        var addresses = string.Join('\n', FiveBatchAddresses);
        using var check = await browser.PostFormAsync("/sources?handler=BatchCheck", NewFilterFields(token, addresses, BatchSentence, name: "Fictional shared B2B"));
        var checkedForm = BatchForm(await check.Content.ReadAsStringAsync());

        using var post = await browser.PostFormAsync("/sources?handler=Batch", NewFilterFields(
            token, addresses, BatchSentence, name: "Fictional shared B2B", checkedFilter: Hidden(checkedForm, "CheckedFilter"), criteria: Hidden(checkedForm, "Criteria")));
        var panel = await FinishedPanelAsync(browser, BatchId(post));

        Assert.Equal(5, BatchRows().Matches(panel).Count(m => m.Groups["status"].Value == "added"));
        Assert.Single(model.Calls);
        var filter = Assert.Single(await SavedFiltersAsync(db)).Filter;
        Assert.Equal(("Fictional shared B2B", BatchSentence), (filter.Name, filter.Sentence));
        Assert.Equal(["Remote only", "B2B contract", "At least 100 PLN per hour"], Core.Ingestion.SourceCriteria.FromJson(filter.Criteria).Criteria.Select(c => c.Description));
        var rows = await RowsAsync(db);
        Assert.Equal(FiveBatchAddresses.Order(StringComparer.Ordinal), rows.Select(r => r.Url).Order(StringComparer.Ordinal));
        Assert.All(rows, r =>
        {
            Assert.Equal(((long?)filter.Id, BatchSentence), (r.FilterId, r.Filter));
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(filter.Criteria), JsonNode.Parse(r.Criteria!)), $"Row criteria {r.Criteria} differ from the filter's {filter.Criteria}");
        });
        Assert.Equal(5, setup.Calls.Count);

        using var filters = await browser.GetAsync("/filters");
        var entry = Assert.Single(FilterEntries().Matches(WebUtility.HtmlDecode(await filters.Content.ReadAsStringAsync()))).Value;
        Assert.Contains(">Fictional shared B2B</h3>", entry, StringComparison.Ordinal);
        foreach (var host in new[] { "one", "two", "three", "four", "five" })
        {
            Assert.Contains($"<li>{host}.example.test</li>", entry, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ABatchNewFilterWithAnEmptyNameIsSavedUnderTheProposedDefaultName()
    {
        var db = await EnglishDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: new FakeBoardSetup());
        var browser = await SignInAsync(factory, google);
        var token = await BatchTokenAsync(browser);
        using var check = await browser.PostFormAsync("/sources?handler=BatchCheck", NewFilterFields(token, NewBatchAddress, BatchSentence));
        var checkedForm = BatchForm(await check.Content.ReadAsStringAsync());

        using var post = await browser.PostFormAsync("/sources?handler=Batch", NewFilterFields(
            token, NewBatchAddress, BatchSentence, checkedFilter: Hidden(checkedForm, "CheckedFilter"), criteria: Hidden(checkedForm, "Criteria")));
        await FinishedPanelAsync(browser, BatchId(post));

        Assert.Equal("Shared filter", Assert.Single(await SavedFiltersAsync(db)).Filter.Name);
    }

    [Fact]
    public async Task ChangingTheSentenceAfterTheBatchCheckRefusesTheSubmitWithFilterChangedAndStartsNothing()
    {
        var db = await EnglishDatabaseAsync();
        var setup = new FakeBoardSetup();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await BatchTokenAsync(browser);
        using var check = await browser.PostFormAsync("/sources?handler=BatchCheck", NewFilterFields(token, NewBatchAddress, BatchSentence));
        var checkedForm = BatchForm(await check.Content.ReadAsStringAsync());

        using var post = await browser.PostFormAsync("/sources?handler=Batch", NewFilterFields(
            token, NewBatchAddress, "hybrid in Wrocław", checkedFilter: Hidden(checkedForm, "CheckedFilter"), criteria: Hidden(checkedForm, "Criteria")));

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        var form = WebUtility.HtmlDecode(BatchForm(await post.Content.ReadAsStringAsync()));
        Assert.Contains("<div class=\"check-status check-refused\" role=\"alert\" id=\"batch-filter-refused\" data-reason=\"filter_changed\">", form, StringComparison.Ordinal);
        Assert.Contains("The filter changed after its check. Check it again and confirm.", form, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"Criteria\"", form, StringComparison.Ordinal);
        await AssertNothingStartedAsync(db, setup);
    }

    [Fact]
    public async Task ABatchNewFilterSubmitWithoutTheCheckFieldsIsRefusedAsUncheckedAndStartsNothing()
    {
        var db = await EnglishDatabaseAsync();
        var setup = new FakeBoardSetup();
        var model = FilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await BatchTokenAsync(browser);

        using var post = await browser.PostFormAsync("/sources?handler=Batch", NewFilterFields(token, NewBatchAddress, BatchSentence));

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        var form = WebUtility.HtmlDecode(BatchForm(await post.Content.ReadAsStringAsync()));
        Assert.Contains("data-reason=\"unchecked_filter\"", form, StringComparison.Ordinal);
        Assert.Contains("Check this filter and confirm its criteria before saving.", form, StringComparison.Ordinal);
        Assert.Empty(model.Calls);
        await AssertNothingStartedAsync(db, setup);
    }

    [Theory]
    [InlineData("BatchCheck")]
    [InlineData("Batch")]
    public async Task AnEmptyNewFilterSentenceIsRefusedOnTheBatchCheckAndSubmitWithoutAModelCallOrUse(string handler)
    {
        var db = await EnglishDatabaseAsync();
        var setup = new FakeBoardSetup();
        var model = FilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await BatchTokenAsync(browser);

        using var post = await browser.PostFormAsync($"/sources?handler={handler}", NewFilterFields(token, NewBatchAddress, string.Empty));

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        var form = WebUtility.HtmlDecode(BatchForm(await post.Content.ReadAsStringAsync()));
        Assert.Contains("data-reason=\"empty_sentence\"", form, StringComparison.Ordinal);
        Assert.Contains("Write what you want, or choose No filter.", form, StringComparison.Ordinal);
        Assert.Empty(model.Calls);
        Assert.Equal(0, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter));
        await AssertNothingStartedAsync(db, setup);
    }

    [Fact]
    public async Task MoreThanTwentyAddressesAfterAValidBatchCheckAreRefusedAndWriteNoFilter()
    {
        var db = await EnglishDatabaseAsync();
        var setup = new FakeBoardSetup();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: FilterModel(), boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await BatchTokenAsync(browser);
        var lines = string.Join('\n', Enumerable.Range(1, 21).Select(i => $"https://board{i}.example.test/jobs"));
        using var check = await browser.PostFormAsync("/sources?handler=BatchCheck", NewFilterFields(token, lines, BatchSentence));
        var checkedForm = BatchForm(await check.Content.ReadAsStringAsync());

        using var post = await browser.PostFormAsync("/sources?handler=Batch", NewFilterFields(
            token, lines, BatchSentence, checkedFilter: Hidden(checkedForm, "CheckedFilter"), criteria: Hidden(checkedForm, "Criteria")));

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Contains("That is 21 addresses. Add at most 20 at once", WebUtility.HtmlDecode(BatchForm(await post.Content.ReadAsStringAsync())), StringComparison.Ordinal);
        await AssertNothingStartedAsync(db, setup);
    }

    [Fact]
    public async Task AFailedBatchCheckShowsCheckFailedRecordsOneUseAndRendersNoCriteriaFields()
    {
        var db = await EnglishDatabaseAsync();
        var model = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("not json"));
        var setup = new FakeBoardSetup();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await BatchTokenAsync(browser);

        using var check = await browser.PostFormAsync("/sources?handler=BatchCheck", NewFilterFields(token, NewBatchAddress, BatchSentence));

        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        var form = WebUtility.HtmlDecode(BatchForm(await check.Content.ReadAsStringAsync()));
        Assert.Contains("<div class=\"check-status check-failed\" role=\"alert\">", form, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"CheckedFilter\"", form, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"Criteria\"", form, StringComparison.Ordinal);
        Assert.Equal(1, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter));
        await AssertNothingStartedAsync(db, setup);
    }

    private static async Task AssertNothingStartedAsync(string db, FakeBoardSetup setup)
    {
        await Task.Delay(200);
        Assert.Empty(setup.Calls);
        Assert.Empty(await SavedFiltersAsync(db));
        Assert.Empty(await RowsAsync(db));
    }

    private static List<KeyValuePair<string, string>> NewFilterFields(
        string token, string addresses, string sentence, string? name = null, string? checkedFilter = null, string? criteria = null)
    {
        var fields = BatchFields(token, addresses, "new");
        fields.Add(new("BatchFilter", sentence));
        fields.Add(new("BatchFilterName", name ?? string.Empty));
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

    [System.Text.RegularExpressions.GeneratedRegex("<li class=\"filter[ \"].*?</li>\\s*(?=<li class=\"filter[ \"]|</ul>\\s*</section>)", System.Text.RegularExpressions.RegexOptions.Singleline)]
    private static partial System.Text.RegularExpressions.Regex FilterEntries();
}
