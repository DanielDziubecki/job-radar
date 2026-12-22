using System.Net;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Profile;
using JobRadar.Core.Redaction;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;

namespace JobRadar.Api.Tests.Profile;

/// <summary>
/// The 'Hard filters' section of /profile through the app's real routes against Postgres: what it shows, a valid save
/// and the next run's snapshot, refused saves, the closed guard, and content-free telemetry of both kinds of save.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed partial class HardFilterEditorTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string FiltersPath = "/profile?handler=HardFilters";
    private const string DropNote = "Matching offers are dropped before ranking.";
    private static readonly string[] InputIds = ["hf-company", "hf-seniority", "hf-contract", "hf-workmode", "hf-location", "hf-skill", "hf-amount", "hf-currency"];

    // ---- AC1: the section, separate from the free-text box, shows every stored value ----------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheOwnerSeesASeparateHardFiltersSectionWithTheDropNoteAndNineInputsHoldingTheStoredValues()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SeedAsync(db, new HardFilterInput(
            Company: "Fictional Co, Other Co", Seniority: "junior", ContractType: "UoP", WorkMode: "on-site",
            Location: "Invented City", Skill: "COBOL", SalaryAmount: "180.50", SalaryCurrency: "PLN", SalaryPeriod: "hour"));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var get = await browser.GetAsync("/profile");
        var page = await get.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        var preferencesForm = page.IndexOf("<form class=\"editor\"", StringComparison.Ordinal);
        var section = page.IndexOf("<section class=\"filters-section\"", StringComparison.Ordinal);
        Assert.True(preferencesForm >= 0 && section > page.IndexOf("</form>", preferencesForm, StringComparison.Ordinal), "the hard filters are not a section after the preferences form");
        var filters = page[section..page.IndexOf("</section>", section, StringComparison.Ordinal)];
        Assert.Contains("<h2 id=\"filters-title\">Hard filters</h2>", filters, StringComparison.Ordinal);
        Assert.Contains(DropNote, filters, StringComparison.Ordinal);
        Assert.Contains("action=\"/profile?handler=HardFilters\"", filters, StringComparison.Ordinal);
        Assert.DoesNotContain("<textarea", filters, StringComparison.Ordinal);
        Assert.Equal(
            ["Fictional Co, Other Co", "junior", "UoP", "on-site", "Invented City", "COBOL", "180.50", "PLN"],
            InputIds.Select(id => InputValue(filters, id)));
        Assert.Equal("hour", SelectedPeriod(filters));
        Assert.Equal(9, InputIds.Count(id => filters.Contains($"id=\"{id}\"", StringComparison.Ordinal)) + (filters.Contains("id=\"hf-period\"", StringComparison.Ordinal) ? 1 : 0));
    }

    // ---- AC2: a valid save shows again and the next snapshot holds its deal-breakers under a new version ---------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AValidSaveIsShownAgainAndTheNextSnapshotHoldsTheWorkModeThenSalaryDealBreakersUnderANewVersion()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SeedAsync(db, null);
        var before = (await RowAsync(db)).Version;
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AntiforgeryTokenAsync(browser);

        using var save = await browser.PostFormAsync(FiltersPath, Form(token, workMode: "on-site", amount: "180.50", currency: "pln", period: "hour"));
        using var get = await browser.GetAsync("/profile");
        var page = await get.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        Assert.Contains("Hard filters saved.", await save.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal("on-site", InputValue(page, "hf-workmode"));
        Assert.Equal("180.50", InputValue(page, "hf-amount"));
        Assert.Equal("PLN", InputValue(page, "hf-currency"));
        Assert.Equal("hour", SelectedPeriod(page));

        var snapshot = Assert.IsType<ProfileSnapshot>(await TakeSnapshotAsync(db));
        Assert.Equal(
            [
                new DealBreaker(DealBreakerKind.WorkMode, ["on-site"], null),
                new DealBreaker(DealBreakerKind.SalaryBelow, [], new SalaryFloor(180.50m, "PLN", SalaryPeriod.Hour)),
            ],
            snapshot.Profile.DealBreakers);
        Assert.NotEqual(before, snapshot.Version);
        Assert.Equal((await RowAsync(db)).Version, snapshot.Version);
    }

    // ---- AC3: refused saves show a fixed message per field and change nothing ------------------------------------

    public static TheoryData<string, string, string, string, string, string, string> RefusedSaves => new()
    {
        // case, field input id, work mode, skill, amount, currency, period
        { "unknown work mode", "hf-workmode", "teleport", "", "", "", "" },
        { "negative amount", "hf-amount", "", "", "-5", "PLN", "hour" },
        { "comma amount", "hf-amount", "", "", "1,5", "PLN", "hour" },
        { "4-letter currency", "hf-amount", "", "", "100", "PLNX", "hour" },
        { "week period", "hf-amount", "", "", "100", "PLN", "week" },
        { "partly filled floor", "hf-amount", "", "", "100", "", "" },
        { "empty list value", "hf-skill", "", "COBOL,,Delphi", "", "", "" },
    };

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(RefusedSaves))]
    public async Task AnInvalidSaveIsRefusedWithAFixedFieldMessageThatNeverEchoesTheValueAndTheRowIsUnchanged(
        string name, string field, string workMode, string skill, string amount, string currency, string period)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SeedAsync(db, new HardFilterInput(Company: "Seeded Fictional Co", WorkMode: "remote"));
        var before = await RowAsync(db);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AntiforgeryTokenAsync(browser);

        using var post = await browser.PostFormAsync(FiltersPath, Form(token, workMode: workMode, skill: skill, amount: amount, currency: currency, period: period));
        var page = await post.Content.ReadAsStringAsync();

        Assert.False(post.IsSuccessStatusCode, name);
        var errorId = field == "hf-amount" ? "hf-floor-error" : $"{field}-error";
        var message = FieldError(page, errorId);
        Assert.False(string.IsNullOrEmpty(message), $"{name}: no message next to the field");
        foreach (var submitted in new[] { workMode, skill, amount, currency, period }.Where(v => v.Length > 0 && v is not "PLN" and not "hour"))
        {
            Assert.DoesNotContain(submitted, message, StringComparison.Ordinal);
            Assert.DoesNotContain($"value=\"{WebUtility.HtmlEncode(submitted)}\"", page, StringComparison.Ordinal);
        }

        Assert.Contains("Nothing was saved.", page, StringComparison.Ordinal);
        var after = await RowAsync(db);
        Assert.Equal((before.HardFilters, before.Version, before.UpdatedAt), (after.HardFilters, after.Version, after.UpdatedAt));
    }

    // ---- AC7: a closed guard shows no stored value, refuses saving with 503 and runs no SQL ---------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithTheGuardClosedOnTheSameHostGetAndAValidTokenPostAnswer503WithNoStoredValueAndNoSql()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        var canary = TelemetryCanary.Create();
        await SeedAsync(db, new HardFilterInput(Company: canary.Value, WorkMode: "on-site"));
        var before = await RowAsync(db);
        var railway = FixedEnvironmentVariables.Staging();
        var sql = new CountingCommandInterceptor();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, railway: railway, sql: sql);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AntiforgeryTokenAsync(browser);

        railway.Set(PrivateDataGuard.EnvironmentNameVariable, null);
        var commands = sql.Count;
        using var get = await browser.GetAsync("/profile");
        var page = await get.Content.ReadAsStringAsync();
        using var post = await browser.PostFormAsync(FiltersPath, Form(token, company: "Replacement Fictional Co", workMode: "remote"));
        var refused = await post.Content.ReadAsStringAsync();

        Assert.Equal(0, sql.Count - commands);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, get.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, post.StatusCode);
        foreach (var body in new[] { page, refused })
        {
            Assert.Contains(ProfileLockedHeadline, body, StringComparison.Ordinal);
            Assert.DoesNotContain(canary.Value, body, StringComparison.Ordinal);
            Assert.DoesNotContain("on-site", body, StringComparison.Ordinal);
            Assert.DoesNotContain("id=\"hf-", body, StringComparison.Ordinal);
        }

        var after = await RowAsync(db);
        Assert.Equal((before.HardFilters, before.Version, before.UpdatedAt), (after.HardFilters, after.Version, after.UpdatedAt));
    }

    // ---- AC8: a canary in a valid and a refused save never reaches spans, logs or the console --------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACanaryHardFilterInAValidAndARefusedSaveReachesNoSpanNoLogAndNoConsole()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SeedAsync(db, null);
        var canary = TelemetryCanary.Create();
        await using var langfuse = new OtlpTestReceiver();
        await using var otlp = new OtlpTestReceiver();
        await using var google = new FakeGoogle();
        HttpResponseMessage saved;
        HttpResponseMessage refused;
        using var output = new CapturedConsole();
        await using (var factory = CreateFactory(db, google, otlp: otlp, langfuse: langfuse))
        {
            var browser = new TestBrowser(CreateClient(factory));
            await GoogleSignIn.SignInOwnerAsync(browser, google);
            var token = await AntiforgeryTokenAsync(browser);
            saved = await browser.PostFormAsync(FiltersPath, Form(token, company: canary.Value));
            refused = await browser.PostFormAsync(FiltersPath, Form(token, workMode: canary.Value));
            factory.Services.GetRequiredService<TracerProvider>().ForceFlush();
            factory.Services.GetRequiredService<LoggerProvider>().ForceFlush();

            foreach (var receiver in new[] { langfuse, otlp })
            {
                Assert.True(
                    await receiver.WaitUntilAsync(r => ProfilePostSpans(r).Count() >= 2),
                    "the two POST /profile server spans were not exported");
            }

            Assert.True(
                await otlp.WaitUntilAsync(r => SaveLogs(r, "hard filters saved").Any() && SaveLogs(r, "hard filters save rejected").Any()),
                "the save and refusal logs were not exported");
        }

        using (saved)
        using (refused)
        {
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
            Assert.Equal(
                ProfileModelMessage(HardFilterError.UnknownWorkMode),
                FieldError(await refused.Content.ReadAsStringAsync(), "hf-workmode-error"));
        }

        Assert.Equal([canary.Value], HardFilters.FromJson((await RowAsync(db)).HardFilters).Company);
        Assert.Single(SaveLogs(otlp.Requests, "hard filters saved"));
        Assert.Equal("WorkMode", Assert.Single(SaveLogs(otlp.Requests, "hard filters save rejected")).Attributes["Fields"].Text);
        canary.AssertAbsentFrom(langfuse, otlp);
        canary.AssertAbsentFrom(output);
    }

    // ---- #231: the hard-filter editor in Polish ---------------------------------------------------------------------

    public static TheoryData<string, string, string, string, string, string, string, HardFilterError> PolishRefusedSaves => new()
    {
        // case, field input id, work mode, skill, amount, currency, period, the error shown
        { "unknown work mode", "hf-workmode", "teleport", "", "", "", "", HardFilterError.UnknownWorkMode },
        { "negative amount", "hf-amount", "", "", "-5", "PLN", "hour", HardFilterError.SalaryAmount },
        { "comma amount", "hf-amount", "", "", "1,5", "PLN", "hour", HardFilterError.SalaryAmount },
        { "4-letter currency", "hf-amount", "", "", "100", "PLNX", "hour", HardFilterError.SalaryCurrency },
        { "week period", "hf-amount", "", "", "100", "PLN", "week", HardFilterError.SalaryPeriod },
        { "partly filled floor", "hf-amount", "", "", "100", "", "", HardFilterError.PartialSalaryFloor },
        { "empty list value", "hf-skill", "", "COBOL,,Delphi", "", "", "", HardFilterError.EmptyValue },
    };

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(PolishRefusedSaves))]
    public async Task WithPolishChosenAnInvalidSaveIsRefusedWithThePolishFieldMessageThatNeverEchoesTheValue(
        string name, string field, string workMode, string skill, string amount, string currency, string period, HardFilterError error)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "pl");
        await SeedAsync(db, new HardFilterInput(Company: "Seeded Fictional Co", WorkMode: "remote"));
        var before = await RowAsync(db);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AntiforgeryTokenAsync(browser);

        using var post = await browser.PostFormAsync(FiltersPath, Form(token, workMode: workMode, skill: skill, amount: amount, currency: currency, period: period));
        var raw = await post.Content.ReadAsStringAsync();
        var page = WebUtility.HtmlDecode(raw);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, post.StatusCode);
        var errorId = field == "hf-amount" ? "hf-floor-error" : $"{field}-error";
        var message = FieldError(raw, errorId);
        Assert.True(ProfileTexts.Pl(ErrorKey(error)) == message, $"{name}: '{message}' is not the Polish message of {error}");
        Assert.NotEqual(ProfileTexts.En(ErrorKey(error)), message);
        foreach (var submitted in new[] { workMode, skill, amount, currency, period }.Where(v => v.Length > 0 && v is not "PLN" and not "hour"))
        {
            Assert.DoesNotContain(submitted, message, StringComparison.Ordinal);
            Assert.DoesNotContain($"value=\"{WebUtility.HtmlEncode(submitted)}\"", raw, StringComparison.Ordinal);
        }

        Assert.Contains("<strong>1</strong> " + ProfileTexts.Pl("FieldsToFixOne"), page, StringComparison.Ordinal);
        if (field != "hf-amount")
        {
            // Only the list inputs carry a placeholder; the salary floor's inputs are cleared without one.
            Assert.Contains("placeholder=\"" + ProfileTexts.Pl("EnterAgain") + "\"", page, StringComparison.Ordinal);
        }
        Assert.Contains("<strong>" + ProfileTexts.Pl("NothingSaved") + "</strong> " + ProfileTexts.Pl("FiltersRejectedNotice"), page, StringComparison.Ordinal);
        Assert.Contains(ProfileTexts.Pl("FootRejected"), page, StringComparison.Ordinal);
        Assert.DoesNotContain("Nothing was saved", page, StringComparison.Ordinal);
        var after = await RowAsync(db);
        Assert.Equal((before.HardFilters, before.Version, before.UpdatedAt), (after.HardFilters, after.Version, after.UpdatedAt));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithPolishChosenAValidSaveShowsThePolishSavedNoticeAndTheStoredValuesAsWritten()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "pl");
        await SeedAsync(db, null);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AntiforgeryTokenAsync(browser);

        using var save = await browser.PostFormAsync(FiltersPath, Form(token, company: "Fictional Co, Other Co", workMode: "on-site", amount: "180.50", currency: "PLN", period: "hour"));
        var raw = await save.Content.ReadAsStringAsync();
        var page = WebUtility.HtmlDecode(raw);

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        Assert.Contains(ProfileTexts.Pl("FiltersSavedNotice"), page, StringComparison.Ordinal);
        Assert.Contains("Ustawiono <strong>3</strong> z 7 reguł", page, StringComparison.Ordinal);
        Assert.Contains(ProfileTexts.Pl("FootChecked"), page, StringComparison.Ordinal);
        Assert.Contains("<option value=\"hour\" selected=\"selected\">" + ProfileTexts.Pl("PeriodHour") + "</option>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Hard filters saved", page, StringComparison.Ordinal);
        Assert.Equal("Fictional Co, Other Co", InputValue(raw, "hf-company"));
        Assert.Equal("on-site", InputValue(raw, "hf-workmode"));
        Assert.Equal("180.50", InputValue(raw, "hf-amount"));
        Assert.Equal("PLN", InputValue(raw, "hf-currency"));
        Assert.Equal("hour", SelectedPeriod(raw));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithPolishChosenSavingHardFiltersBeforeAnyPreferencesIs409WithThePolishNoProfileYetMessage()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "pl");
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AntiforgeryTokenAsync(browser);

        using var save = await browser.PostFormAsync(FiltersPath, Form(token, workMode: "remote"));
        var page = WebUtility.HtmlDecode(await save.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Conflict, save.StatusCode);
        Assert.Contains("<strong>" + ProfileTexts.Pl("NothingSaved") + "</strong> " + ProfileTexts.Pl("NoProfileYet"), page, StringComparison.Ordinal);
        Assert.DoesNotContain("Save your preferences first", page, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithPolishChosenAndTheGuardClosedOnTheSameHostTheLockedPageIsPolishWith503AndNoSql()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "pl");
        var canary = TelemetryCanary.Create();
        await SeedAsync(db, new HardFilterInput(Company: canary.Value, WorkMode: "on-site"));
        var railway = FixedEnvironmentVariables.Staging();
        var sql = new CountingCommandInterceptor();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, railway: railway, sql: sql);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AntiforgeryTokenAsync(browser);

        railway.Set(PrivateDataGuard.EnvironmentNameVariable, null);
        var commands = sql.Count;
        using var get = await browser.GetAsync("/profile");
        var page = WebUtility.HtmlDecode(await get.Content.ReadAsStringAsync());
        using var post = await browser.PostFormAsync(FiltersPath, Form(token, company: "Replacement Fictional Co", workMode: "remote"));
        var refused = WebUtility.HtmlDecode(await post.Content.ReadAsStringAsync());

        Assert.Equal(0, sql.Count - commands);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, get.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, post.StatusCode);
        foreach (var body in new[] { page, refused })
        {
            Assert.Contains("<h1>" + ProfileTexts.Pl("LockedHeadline") + "</h1>", body, StringComparison.Ordinal);
            Assert.Contains(">" + ProfileTexts.Pl("BackToHome") + "</a>", body, StringComparison.Ordinal);
            Assert.DoesNotContain(ProfileLockedHeadline, body, StringComparison.Ordinal);
            Assert.DoesNotContain(canary.Value, body, StringComparison.Ordinal);
            Assert.DoesNotContain("id=\"hf-", body, StringComparison.Ordinal);
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private const string ProfileLockedHeadline = "Your profile is locked in this environment.";

    private static string ProfileModelMessage(HardFilterError error) => ProfileTexts.En(ErrorKey(error));

    /// <summary>The resource key of the message /profile shows for <paramref name="error"/>.</summary>
    private static string ErrorKey(HardFilterError error) => "Error" + error;

    private static IEnumerable<Otlp.DetailedSpan> ProfilePostSpans(IEnumerable<OtlpRequest> requests) =>
        Otlp.DetailedSpans(requests.Where(r => r.Path == "/v1/traces"))
            .Where(s => s.Attributes.TryGetValue("url.path", out var path) && path.Text == "/profile"
                && s.Attributes.TryGetValue("http.request.method", out var method) && method.Text == "POST");

    private static IEnumerable<Otlp.DetailedLog> SaveLogs(IEnumerable<OtlpRequest> requests, string prefix) =>
        Otlp.DetailedLogs(requests.Where(r => r.Path == "/v1/logs")).Where(l => l.Body.StartsWith(prefix, StringComparison.Ordinal));

    private static List<KeyValuePair<string, string>> Form(
        string token, string company = "", string workMode = "", string skill = "", string amount = "", string currency = "", string period = "") =>
    [
        new("__RequestVerificationToken", token),
        new("HardFilters.Company", company),
        new("HardFilters.Seniority", string.Empty),
        new("HardFilters.ContractType", string.Empty),
        new("HardFilters.WorkMode", workMode),
        new("HardFilters.Location", string.Empty),
        new("HardFilters.Skill", skill),
        new("HardFilters.SalaryAmount", amount),
        new("HardFilters.SalaryCurrency", currency),
        new("HardFilters.SalaryPeriod", period),
    ];

    /// <summary>An open guard, as the API has it on staging, for seeding through the Core store.</summary>
    private static PrivateDataGuard OpenGuard() => new(
        FixedEnvironmentVariables.Staging(),
        new ConfigurationBuilder().AddInMemoryCollection(PrivateDataTestSettings.Open()).Build(),
        new NamedHostEnvironment(Environments.Production));

    /// <summary>Saves fictional preferences and, when given, hard filters through the Core store.</summary>
    private static async Task SeedAsync(string db, HardFilterInput? filters)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        await OwnerProfileStore.SaveAsync(context, "Fictional saved preferences.", DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);
        if (filters is not null)
        {
            var valid = Assert.IsType<HardFilters>(HardFilters.Validate(filters).Filters);
            await OwnerProfileStore.SaveHardFiltersAsync(OpenGuard(), context, valid, DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);
        }
    }

    private sealed record Row(string HardFilters, string Version, DateTime UpdatedAt);

    /// <summary>The owner_profile row, read with plain SQL, not through the app.</summary>
    private static async Task<Row> RowAsync(string db)
    {
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT hard_filters::text, version, updated_at FROM owner_profile", connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new Row(reader.GetString(0), reader.GetString(1), reader.GetDateTime(2));
    }

    /// <summary>The next run's snapshot, through the worker's real snapshot source over the same database.</summary>
    private static async Task<ProfileSnapshot?> TakeSnapshotAsync(string db)
    {
        var settings = PrivateDataTestSettings.Open();
        settings["Profile:Path"] = string.Empty;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders());
        services.AddDbContext<OfferDbContext>(options => options.UseNpgsql(db));
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new NamedHostEnvironment(Environments.Production));
        services.AddSingleton<IEnvironmentVariableReader>(FixedEnvironmentVariables.Staging());
        services.AddSingleton<ProfileRedactionState>();
        services.AddJobRadarProfile(configuration);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        return await provider.GetRequiredService<IProfileSnapshotSource>().TakeAsync(CancellationToken.None);
    }

    private static async Task<string> AntiforgeryTokenAsync(TestBrowser browser)
    {
        using var response = await browser.GetAsync("/profile");
        var page = await response.Content.ReadAsStringAsync();
        var token = AntiforgeryField().Match(page) is { Success: true } match ? WebUtility.HtmlDecode(match.Groups["value"].Value) : string.Empty;
        Assert.False(string.IsNullOrEmpty(token), "/profile carries no antiforgery token");
        return token;
    }

    private static string? InputValue(string page, string id) =>
        Regex.Match(page, $"<input[^>]*id=\"{id}\"[^>]*value=\"(?<value>[^\"]*)\"") is { Success: true } match
            ? WebUtility.HtmlDecode(match.Groups["value"].Value)
            : null;

    private static string? SelectedPeriod(string page) =>
        SelectedOption().Match(page) is { Success: true } match ? match.Groups["value"].Value : null;

    private static string? FieldError(string page, string id) =>
        Regex.Match(page, $"<p class=\"field-error\" id=\"{id}\">.*?<span>(?<text>.*?)</span>", RegexOptions.Singleline) is { Success: true } match
            ? WebUtility.HtmlDecode(match.Groups["text"].Value)
            : null;

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<value>[^\"]+)\"")]
    private static partial Regex AntiforgeryField();

    [GeneratedRegex("<select[^>]*id=\"hf-period\".*?<option value=\"(?<value>[a-z]*)\" selected=\"selected\"", RegexOptions.Singleline)]
    private static partial Regex SelectedOption();

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri("https://localhost"),
        });

    /// <summary>
    /// The API as deployed (Production) with substituted staging markers and the flag, so the guard is open until the
    /// test changes <paramref name="railway"/>; optionally counting SQL and exporting to OTLP and Langfuse.
    /// </summary>
    private static WebApplicationFactory<Program> CreateFactory(
        string connectionString,
        FakeGoogle google,
        FixedEnvironmentVariables? railway = null,
        CountingCommandInterceptor? sql = null,
        OtlpTestReceiver? otlp = null,
        OtlpTestReceiver? langfuse = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:JobRadar", connectionString);
            var settings = PrivateDataTestSettings.Open();
            settings["ConnectionStrings:JobRadar"] = connectionString;
            settings[TelemetryTestSettings.OtlpEndpoint] = otlp?.BaseUrl ?? string.Empty;
            if (langfuse is not null)
            {
                var keys = SyntheticLangfuseKeys.Create("hard-filters");
                settings[TelemetryTestSettings.LangfusePublicKey] = keys.PublicValue;
                settings[TelemetryTestSettings.LangfuseSecretKey] = keys.SecretValue;
                settings[TelemetryTestSettings.LangfuseEndpoint] = langfuse.BaseUrl;
                settings["Logging:LogLevel:Default"] = "Trace";
            }

            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings)));
            builder.ConfigureLogging(logging => logging.SetMinimumLevel(langfuse is null ? LogLevel.Information : LogLevel.Trace));
            builder.ConfigureTestServices(services =>
            {
                google.AttachTo(services);
                services.AddSingleton<IEnvironmentVariableReader>(railway ?? FixedEnvironmentVariables.Staging());
                if (sql is not null)
                {
                    services.ConfigureDbContext<OfferDbContext>(options => options.AddInterceptors(sql));
                }
            });
        });
}
