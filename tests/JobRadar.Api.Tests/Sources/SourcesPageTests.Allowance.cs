using System.Net;
using JobRadar.Api.Pages;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;

namespace JobRadar.Api.Tests.Sources;

/// <summary>
/// The monthly source-filter allowance on /sources (#301): a Check filter takes one use before its model call, and
/// with no valid approval or no use left it calls no model, shows the allowance notice next to the filter and saves nothing.
/// </summary>
public sealed partial class SourcesPageTests
{
    private const string RemoteFilter = "only remote work, B2B";

    /// <summary>A migrated English database with no cost approval at all.</summary>
    private async Task<string> EnglishDatabaseWithoutApprovalAsync()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        return db;
    }

    public static TheoryData<string> NoValidApprovals => new() { "none", "expired", "other_environment", "without_allowance" };

    [Theory]
    [MemberData(nameof(NoValidApprovals))]
    public async Task WithNoValidApprovalACheckCallsNoModelKeepsTheFormAndShowsTheNotApprovedNotice(string approval)
    {
        var db = await EnglishDatabaseWithoutApprovalAsync();
        switch (approval)
        {
            case "expired":
                await SourceFilterAllowanceSeeds.SeedApprovalAsync(db, 10, createdAt: DateTimeOffset.UtcNow.AddDays(-31));
                break;
            case "other_environment":
                await SourceFilterAllowanceSeeds.SeedApprovalAsync(db, 10, environment: "production");
                break;
            case "without_allowance":
                await SourceFilterAllowanceSeeds.SeedApprovalAsync(db, null, helperSubmits: 10);
                break;
        }

        var model = FilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: new FakeBoardSetup());
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional remote", BoardAddress, RemoteFilter));

        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        Assert.Empty(model.Calls);
        var form = WebUtility.HtmlDecode(EditorForm(await check.Content.ReadAsStringAsync()));
        Assert.Contains("<div class=\"check-status check-allowance\" role=\"status\">", form, StringComparison.Ordinal);
        Assert.Contains("Monthly allowance · not approved", form, StringComparison.Ordinal);
        Assert.Contains("Check filter isn’t approved for this month.", form, StringComparison.Ordinal);
        Assert.Contains("value=\"Fictional remote\"", form, StringComparison.Ordinal);
        Assert.Contains($"value=\"{BoardAddress}\"", form, StringComparison.Ordinal);
        Assert.Contains(RemoteFilter + "</textarea>", form, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"CheckedFilter\"", form, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"Criteria\"", form, StringComparison.Ordinal);
        Assert.Empty(await RowsAsync(db));
        Assert.Equal(0, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter));
    }

    [Fact]
    public async Task WithTheAllowanceUsedUpACheckCallsNoModelAndShowsTheLimitReachedNotice()
    {
        var db = await EnglishDatabaseWithoutApprovalAsync();
        await SourceFilterAllowanceSeeds.SeedApprovalAsync(db, 2);
        await SourceFilterAllowanceSeeds.SeedUsesAsync(db, UsageKinds.SourceFilter, 2, DateTimeOffset.UtcNow.AddDays(-3));
        var model = FilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: new FakeBoardSetup());
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional remote", BoardAddress, RemoteFilter));

        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        Assert.Empty(model.Calls);
        var form = WebUtility.HtmlDecode(EditorForm(await check.Content.ReadAsStringAsync()));
        Assert.Contains("Monthly allowance · limit reached", form, StringComparison.Ordinal);
        Assert.Contains("The monthly limit of filter checks is reached.", form, StringComparison.Ordinal);
        Assert.DoesNotContain("isn’t approved", form, StringComparison.Ordinal);
        Assert.Contains(RemoteFilter + "</textarea>", form, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"Criteria\"", form, StringComparison.Ordinal);
        Assert.Empty(await RowsAsync(db));
        Assert.Equal(2, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter));
    }

    [Fact]
    public async Task UsesOlderThanTheMonthlyWindowDoNotCountTowardTheAllowance()
    {
        var db = await EnglishDatabaseWithoutApprovalAsync();
        await SourceFilterAllowanceSeeds.SeedApprovalAsync(db, 1);
        await SourceFilterAllowanceSeeds.SeedUsesAsync(db, UsageKinds.SourceFilter, 3, DateTimeOffset.UtcNow.AddDays(-32));
        var model = FilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: new FakeBoardSetup());
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional remote", BoardAddress, RemoteFilter));

        Assert.Single(model.Calls);
        Assert.Contains("Confirm and save</button>", EditorForm(await check.Content.ReadAsStringAsync()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnderTheAllowanceACheckWorksAsBeforeAndRecordsOneUse()
    {
        var db = await EnglishDatabaseWithoutApprovalAsync();
        await SourceFilterAllowanceSeeds.SeedApprovalAsync(db, 2);
        await SourceFilterAllowanceSeeds.SeedUsesAsync(db, UsageKinds.SourceFilter, 1);
        var model = FilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: new FakeBoardSetup());
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Remote B2B", BoardAddress, PolishFilter));

        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        var form = EditorForm(await check.Content.ReadAsStringAsync());
        Assert.Equal(["Remote only"], Chips(form, "side-applied"));
        Assert.Contains("Confirm and save</button>", form, StringComparison.Ordinal);
        Assert.NotEmpty(Hidden(form, "PendingSetup"));
        Assert.DoesNotContain("<div class=\"check-status check-allowance\"", form, StringComparison.Ordinal);
        Assert.Single(model.Calls);
        Assert.Equal(2, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter));
    }

    [Fact]
    public async Task AFailedModelCallStillShowsTheCheckFailedNoticeAndRecordsOneUse()
    {
        var db = await EnglishDatabaseWithoutApprovalAsync();
        await SourceFilterAllowanceSeeds.SeedApprovalAsync(db, 5);
        var model = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Throw(new LlmRequestFailedException(500, "synthetic failure")));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: new FakeBoardSetup());
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional remote", BoardAddress, RemoteFilter));

        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        var page = WebUtility.HtmlDecode(await check.Content.ReadAsStringAsync());
        Assert.Contains("The filter could not be checked.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<div class=\"check-status check-allowance\"", page, StringComparison.Ordinal);
        Assert.Single(model.Calls);
        Assert.Equal(1, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter));
    }

    [Fact]
    public async Task AnEmptyFilterCheckNeedsNoApprovalAndRecordsNoUse()
    {
        var db = await EnglishDatabaseWithoutApprovalAsync();
        var model = FilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: new FakeBoardSetup());
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional whole board", BoardAddress, ""));

        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        var form = EditorForm(await check.Content.ReadAsStringAsync());
        // An empty sentence sets the board up with no filter: no model call and no use.
        Assert.Contains("Confirm and save</button>", form, StringComparison.Ordinal);
        Assert.DoesNotContain("<div class=\"check-status check-allowance\"", form, StringComparison.Ordinal);
        Assert.Empty(model.Calls);
        Assert.Equal(0, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter));
    }

    [Theory]
    [InlineData("", "Board", RemoteFilter)]
    [InlineData("Fictional remote", "Monster", RemoteFilter)]
    [InlineData("Fictional remote", "JustJoinIt", RemoteFilter)]
    [InlineData("Fictional remote", "Board", null)]
    public async Task ACheckThatFieldValidationRejectsMakesNoCallAndRecordsNoUse(string name, string website, string? filter)
    {
        var db = await EnglishDatabaseWithoutApprovalAsync();
        await SourceFilterAllowanceSeeds.SeedApprovalAsync(db, 5);
        var model = FilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: new FakeBoardSetup());
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, name, BoardAddress, filter ?? new string('x', SourcesModel.MaxSettingLength + 1), website: website));

        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        Assert.Empty(model.Calls);
        Assert.Equal(0, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter));
    }

    [Fact]
    public async Task HelperSubmitsDoNotUseUpTheSourceFilterAllowance()
    {
        var db = await EnglishDatabaseWithoutApprovalAsync();
        await SourceFilterAllowanceSeeds.SeedApprovalAsync(db, 1, helperSubmits: 10);
        await SourceFilterAllowanceSeeds.SeedUsesAsync(db, UsageKinds.ApplicationHelper, 4);
        var model = FilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: new FakeBoardSetup());
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fictional remote", BoardAddress, RemoteFilter));

        Assert.Single(model.Calls);
        Assert.DoesNotContain("<div class=\"check-status check-allowance\"", EditorForm(await check.Content.ReadAsStringAsync()), StringComparison.Ordinal);
        Assert.Equal(1, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter));
        Assert.Equal(4, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.ApplicationHelper));
    }

    [Fact]
    public async Task ARefusedAndACountedCheckLogOnlyReasonCodesAndLengthsAndNoContent()
    {
        var db = await EnglishDatabaseWithoutApprovalAsync();
        var canary = TelemetryCanary.Create();
        var model = FilterModel();
        var logs = new CollectingLoggerProvider();
        await using var otlp = new OtlpTestReceiver();
        await using var google = new FakeGoogle();
        using var output = new CapturedConsole();
        var name = "Fictional " + canary.Value;
        var filter = "remote " + canary.Value;
        await using (var factory = CreateFactory(db, google, otlp: otlp, logs: logs, model: model, boardSetup: new FakeBoardSetup()))
        {
            var browser = await SignInAsync(factory, google);
            var token = await EditorTokenAsync(browser, "/sources");
            using var refused = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, name, BoardAddress, filter));
            Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
            await SourceFilterAllowanceSeeds.SeedApprovalAsync(db, 1);
            using var counted = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, name, BoardAddress, filter));
            Assert.Equal(HttpStatusCode.OK, counted.StatusCode);
            using var usedUp = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, name, BoardAddress, filter));
            Assert.Equal(HttpStatusCode.OK, usedUp.StatusCode);
        }

        Assert.Single(model.Calls);
        var refusals = logs.Entries.Where(e => e.Message.StartsWith("source filter check refused by the monthly allowance:", StringComparison.Ordinal)).ToList();
        Assert.Equal(
            [UsageAllowance.NoApprovalReason, UsageAllowance.AllowanceUsedUpReason],
            refusals.Select(e => (string?)e.State.Single(p => p.Key == "Reason").Value));
        foreach (var refusal in refusals)
        {
            Assert.Equal(
                ["FilterLength", "NameLength", "Reason", "{OriginalFormat}"],
                refusal.State.Select(p => p.Key).Order(StringComparer.Ordinal));
            Assert.Contains(refusal.State, p => p.Key == "NameLength" && (int?)p.Value == name.Length);
            Assert.Contains(refusal.State, p => p.Key == "FilterLength" && (int?)p.Value == filter.Length);
        }

        Assert.Single(logs.Entries, e => e.Message.StartsWith("board set up:", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains(canary.Value, StringComparison.Ordinal));
        Assert.True(await otlp.WaitUntilAsync(r => Otlp.DetailedLogs(r.Where(x => x.Path == "/v1/logs"))
            .Any(l => l.Body.StartsWith("source filter check refused by the monthly allowance:", StringComparison.Ordinal))));
        canary.AssertAbsentFrom(otlp);
        canary.AssertAbsentFrom(output);
    }

    [Theory]
    [InlineData(false, "Miesięczny limit · brak zgody", "Sprawdzanie filtra nie ma zgody na ten miesiąc.")]
    [InlineData(true, "Miesięczny limit · wyczerpany", "Miesięczny limit sprawdzeń filtra został wyczerpany.")]
    public async Task InPolishARefusedCheckShowsThePolishAllowanceNotice(bool usedUp, string label, string title)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "pl");
        if (usedUp)
        {
            await SourceFilterAllowanceSeeds.SeedApprovalAsync(db, 1);
            await SourceFilterAllowanceSeeds.SeedUsesAsync(db, UsageKinds.SourceFilter, 1);
        }

        var model = FilterModel();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: new FakeBoardSetup());
        var browser = await SignInAsync(factory, google);
        var token = await EditorTokenAsync(browser, "/sources");

        using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, "Fikcyjne zdalnie", BoardAddress, PolishFilter));

        var form = WebUtility.HtmlDecode(EditorForm(await check.Content.ReadAsStringAsync()));
        Assert.Contains(label, form, StringComparison.Ordinal);
        Assert.Contains(title, form, StringComparison.Ordinal);
        Assert.Contains("Bez wywołania modelu", form, StringComparison.Ordinal);
        Assert.DoesNotContain("Monthly allowance", form, StringComparison.Ordinal);
        Assert.Empty(model.Calls);
    }
    [Theory]
    [InlineData(false, "Monthly allowance · not approved")]
    [InlineData(true, "Monthly allowance · limit reached")]
    public async Task ARefusedAllowanceMakesTheBatchCheckCallNoModelRenderNoCriteriaAndTheFollowingSubmitStartsNothing(bool usedUp, string label)
    {
        var db = await EnglishDatabaseWithoutApprovalAsync();
        if (usedUp)
        {
            await SourceFilterAllowanceSeeds.SeedApprovalAsync(db, 1);
            await SourceFilterAllowanceSeeds.SeedUsesAsync(db, UsageKinds.SourceFilter, 1);
        }

        var model = FilterModel();
        var setup = new FakeBoardSetup();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, model: model, boardSetup: setup);
        var browser = await SignInAsync(factory, google);
        var token = await BatchTokenAsync(browser);

        using var check = await browser.PostFormAsync("/sources?handler=BatchCheck", NewFilterFields(token, NewBatchAddress, RemoteFilter));

        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        Assert.Empty(model.Calls);
        var form = WebUtility.HtmlDecode(BatchForm(await check.Content.ReadAsStringAsync()));
        Assert.Contains("<div class=\"check-status check-allowance\" role=\"status\">", form, StringComparison.Ordinal);
        Assert.Contains(label, form, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"CheckedFilter\"", form, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"Criteria\"", form, StringComparison.Ordinal);
        Assert.Contains(RemoteFilter + "</textarea>", form, StringComparison.Ordinal);

        using var submit = await browser.PostFormAsync("/sources?handler=Batch", NewFilterFields(token, NewBatchAddress, RemoteFilter));

        Assert.Contains("data-reason=\"unchecked_filter\"", BatchForm(await submit.Content.ReadAsStringAsync()), StringComparison.Ordinal);
        Assert.Empty(model.Calls);
        await AssertNothingStartedAsync(db, setup);
    }
}
