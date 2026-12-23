using System.Net;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Storage;

namespace JobRadar.Api.Tests.Filters;

/// <summary>
/// #301: the monthly source-filter allowance on /filters. A sentence check and each board-fields call take one use
/// first; a refused check calls no model and offers no confirm, and a refused board step saves its source without board fields.
/// </summary>
public sealed partial class FiltersPageTests
{
    /// <summary>A migrated English database with no cost approval at all.</summary>
    private async Task<string> EnglishDatabaseWithoutApprovalAsync()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        return db;
    }

    [Theory]
    [InlineData(false, "Monthly allowance · not approved", "Checking a filter isn’t approved for this month.")]
    [InlineData(true, "Monthly allowance · limit reached", "The monthly limit for filter checks is reached.")]
    public async Task ARefusedSentenceCheckCallsNoModelOffersNoConfirmAndChangesNothing(bool usedUp, string label, string title)
    {
        var db = await EnglishDatabaseWithoutApprovalAsync();
        if (usedUp)
        {
            await SourceFilterAllowanceSeeds.SeedApprovalAsync(db, 3);
            await SourceFilterAllowanceSeeds.SeedUsesAsync(db, UsageKinds.SourceFilter, 3);
        }

        var id = await SeedFilterAsync(db, "Fictional remote B2B", RemoteSentence, RemoteCriteria);
        await SeedSourceAsync(db, "Fictional JJIT", id);
        await SeedSourceAsync(db, "Fictional NFJ", id, OfferSource.NoFluffJobsKind);
        var before = await SourceRowsAsync(db);
        var usesBefore = await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter);
        var model = EditModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var token = await EditTokenAsync(browser, id);

        using var response = await browser.PostFormAsync("/filters?handler=CheckSentence", CheckFields(token, id, NewSentence));
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var notice = Regex.Match(page, "<div class=\"notice notice-allowance\" role=\"status\">.*?</ul>", RegexOptions.Singleline).Value;
        Assert.Contains(label, notice, StringComparison.Ordinal);
        Assert.Contains(title, notice, StringComparison.Ordinal);
        Assert.Contains("No model call", notice, StringComparison.Ordinal);
        Assert.DoesNotContain(Forms().Matches(page), m => m.Groups["action"].Value == "/filters?handler=ConfirmSentence");
        Assert.Contains(NewSentence + "</textarea>", page, StringComparison.Ordinal);
        Assert.Contains("Your sentence is kept here.", page, StringComparison.Ordinal);
        Assert.Empty(model.Calls);
        var stored = Assert.Single(await FiltersAsync(db));
        Assert.Equal(RemoteSentence, stored.Filter.Sentence);
        Assert.Equal(Snapshot(before), Snapshot(await SourceRowsAsync(db)));
        Assert.Equal(usesBefore, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter));
    }

    [Fact]
    public async Task ASentenceCheckUnderTheAllowanceWorksAsBeforeAndRecordsOneUse()
    {
        var db = await EnglishDatabaseWithoutApprovalAsync();
        await SourceFilterAllowanceSeeds.SeedApprovalAsync(db, 5);
        var id = await SeedFilterAsync(db, "Fictional remote B2B", RemoteSentence, RemoteCriteria);
        await SeedSourceAsync(db, "Fictional JJIT", id);
        var model = EditModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);

        var (_, criteria) = await CheckAsync(browser, id, NewSentence);

        Assert.Equal(Confirmed, SourceCriteria.FromJson(criteria));
        Assert.Single(model.Calls);
        Assert.Equal(1, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter));
    }

    [Fact]
    public async Task AConfirmWithOneUseLeftGivesTheFirstSourceBoardFieldsAndSavesTheSecondWithoutThemAndNamesIt()
    {
        var db = await EnglishDatabaseWithoutApprovalAsync();
        // Two uses: the sentence check takes one, so the confirm has exactly one left.
        await SourceFilterAllowanceSeeds.SeedApprovalAsync(db, 2);
        var id = await SeedFilterAsync(db, "Fictional remote B2B", RemoteSentence, RemoteCriteria);
        var jjit = await SeedSourceAsync(db, "Fictional JJIT", id);
        var nfj = await SeedSourceAsync(db, "Fictional NFJ", id, OfferSource.NoFluffJobsKind);
        var model = EditModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var (token, criteria) = await CheckAsync(browser, id, NewSentence);
        Assert.Equal(1, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter));

        using var response = await browser.PostFormAsync("/filters?handler=ConfirmSentence", ConfirmFields(token, id, NewSentence, NewSentence, criteria));
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("New sentence saved in the filter and in 2 sources.", page, StringComparison.Ordinal);
        var held = Regex.Match(page, "<div class=\"notice-row notice-row-allowance\">.*?</ul>", RegexOptions.Singleline).Value;
        Assert.Contains("Monthly limit reached or not approved, so 1 source was saved without board fields:", held, StringComparison.Ordinal);
        Assert.Contains("<li>Fictional NFJ</li>", held, StringComparison.Ordinal);
        Assert.DoesNotContain("Fictional JJIT", held, StringComparison.Ordinal);
        Assert.DoesNotContain("<div class=\"notice-row notice-row-stop\">", page, StringComparison.Ordinal);
        Assert.Matches("<li class=\"held\">\\s*<span class=\"reach-name\">Fictional NFJ</span>", page);
        Assert.Equal(1, BoardFieldCalls(model));
        Assert.Equal(2, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter));
        Assert.Equal(NewSentence, Assert.Single(await FiltersAsync(db)).Filter.Sentence);
        var after = await SourceRowsAsync(db);
        Assert.Equal(new BoardField("workplaceType", "remote", true), SourceCriteria.FromJson(after.Single(s => s.Id == jjit).Criteria!).Criteria[0].BoardField);
        Assert.Equal(Confirmed, SourceCriteria.FromJson(after.Single(s => s.Id == nfj).Criteria!));
        Assert.Equal(NewSentence, after.Single(s => s.Id == nfj).Filter);
    }

    [Fact]
    public async Task AConfirmOfASourceWithoutBoardSearchFieldsRecordsNoUse()
    {
        var db = await EnglishDatabaseWithoutApprovalAsync();
        await SourceFilterAllowanceSeeds.SeedApprovalAsync(db, 1);
        var id = await SeedFilterAsync(db, "Fictional remote B2B", RemoteSentence, RemoteCriteria);
        await SeedSourceAsync(db, "Fictional feed", id, OfferSource.RssKind);
        var model = EditModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model);
        var browser = await SignInAsync(factory, google);
        var (token, criteria) = await CheckAsync(browser, id, NewSentence);

        using var response = await browser.PostFormAsync("/filters?handler=ConfirmSentence", ConfirmFields(token, id, NewSentence, NewSentence, criteria));
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("<div class=\"notice-row notice-row-allowance\">", page, StringComparison.Ordinal);
        Assert.Equal(0, BoardFieldCalls(model));
        Assert.Equal(1, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter));
    }

    [Fact]
    public async Task ARefusedSentenceCheckLogsOnlyItsReasonCodeAndLength()
    {
        var db = await EnglishDatabaseWithoutApprovalAsync();
        var canary = TelemetryCanary.Create();
        var id = await SeedFilterAsync(db, "Fictional remote B2B", RemoteSentence, RemoteCriteria);
        var logs = new CollectingLoggerProvider();
        await using var google = new FakeGoogle();
        await using (var factory = CreateFactory(db, google, logs: logs, model: EditModel()))
        {
            var browser = await SignInAsync(factory, google);
            var token = await EditTokenAsync(browser, id);
            using var response = await browser.PostFormAsync("/filters?handler=CheckSentence", CheckFields(token, id, "remote " + canary.Value));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        var refused = Assert.Single(logs.Entries, e => e.Message.StartsWith("filter sentence check refused by the monthly allowance:", StringComparison.Ordinal));
        Assert.Equal(["Id", "Reason", "SentenceLength", "{OriginalFormat}"], refused.State.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Contains(refused.State, p => p.Key == "Reason" && (string?)p.Value == UsageAllowance.NoApprovalReason);
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains(canary.Value, StringComparison.Ordinal));
    }
}
