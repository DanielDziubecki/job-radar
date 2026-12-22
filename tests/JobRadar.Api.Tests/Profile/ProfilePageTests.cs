using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace JobRadar.Api.Tests.Profile;

/// <summary>
/// GET and POST /profile through the app's real routes against Postgres: owner sign-in, the private-data guard, schema
/// readiness, the antiforgery-protected save, the canonical version, and content-free logging of rejected saves.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed partial class ProfilePageTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string Label = ">What I'm looking for</label>";
    private const string Note = "This text goes to the ranking model, which weighs every offer against it. It filters out no offer";
    private const string SavedNotice = "<div class=\"notice\" role=\"status\">";
    private const string LockedHeadline = "Your profile is locked in this environment.";

    // ---- AC2: before AddOwnerProfile is applied, /profile and /health answer 503 and never query owner_profile ----

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OnADatabaseWithoutAddOwnerProfileProfileAndHealthAnswer503WithoutQueryingOwnerProfile()
    {
        var db = await postgres.CreateDatabaseMigratedToAsync("AddDigestFeedback");
        var sql = new OwnerProfileSqlRecorder();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, sql);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AntiforgeryTokenAsync(browser, "/digests/latest");

        using var get = await browser.GetAsync("/profile");
        using var post = await browser.PostFormAsync("/profile", [new("__RequestVerificationToken", token), new("Preferences", "Fictional preferences.")]);
        using var health = await browser.GetAsync("/health");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, get.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, post.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, health.StatusCode);
        Assert.Empty(sql.Commands);
    }

    // ---- AC3: an open-guard round trip saves one row with the canonical version ------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheOwnerSeesAnEmptyBoxSavesPreferencesAndSeesThemAgainStoredWithTheCanonicalVersion()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        const string submitted = "Fictional preferences: small product teams.\r\nRemote within the EU, \"hands-on\" roles.";
        const string stored = "Fictional preferences: small product teams.\nRemote within the EU, \"hands-on\" roles.";

        using var first = await browser.GetAsync("/profile");
        var firstPage = await first.Content.ReadAsStringAsync();
        using var save = await browser.PostFormAsync("/profile", [new("__RequestVerificationToken", AntiforgeryToken(firstPage)), new("Preferences", submitted)]);
        using var second = await browser.GetAsync("/profile");
        var secondPage = await second.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Contains(Label, firstPage, StringComparison.Ordinal);
        Assert.Contains(Note, firstPage, StringComparison.Ordinal);
        Assert.Equal(string.Empty, TextareaContent(firstPage));
        Assert.DoesNotContain(SavedNotice, firstPage, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var row = Assert.Single(await RowsAsync(db));
        Assert.Equal(stored, row.Preferences);
        Assert.Equal("[]", row.HardFilters);
        Assert.Equal(CanonicalVersion(stored), row.Version);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Contains(SavedNotice, secondPage, StringComparison.Ordinal);
        Assert.Equal(stored, WebUtility.HtmlDecode(TextareaContent(secondPage)).Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SavingExactly8000CharactersIsAccepted()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var text = new string('q', 8000);

        using var save = await browser.PostFormAsync("/profile", [new("__RequestVerificationToken", await AntiforgeryTokenAsync(browser, "/profile")), new("Preferences", text)]);

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        Assert.Equal(text, Assert.Single(await RowsAsync(db)).Preferences);
    }

    // ---- AC4: rejected saves keep the row and keep the canary out of telemetry and the console ----------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OverlongAndBlankSavesAreRejectedWithTheirOwnMessageLeaveTheRowAndNeverExportTheCanary()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        var canary = TelemetryCanary.Create();
        await SeedAsync(db, "Fictional saved preferences.");
        var before = Assert.Single(await RowsAsync(db));
        await using var otlp = new OtlpTestReceiver();
        await using var google = new FakeGoogle();
        HttpResponseMessage tooLong;
        HttpResponseMessage blank;
        using var output = new CapturedConsole();
        await using (var factory = CreateFactory(db, google, otlp: otlp))
        {
            var browser = new TestBrowser(CreateClient(factory));
            await GoogleSignIn.SignInOwnerAsync(browser, google);
            var token = await AntiforgeryTokenAsync(browser, "/profile");
            var overlong = canary.Value + new string('x', 8001 - canary.Value.Length);
            tooLong = await browser.PostFormAsync("/profile", [new("__RequestVerificationToken", token), new("Preferences", overlong)]);
            blank = await browser.PostFormAsync("/profile", [new("__RequestVerificationToken", token), new("Preferences", " \r\n\t ")]);
        }

        using (tooLong)
        using (blank)
        {
            var tooLongPage = await tooLong.Content.ReadAsStringAsync();
            var blankPage = await blank.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, tooLong.StatusCode);
            Assert.Contains("Too long: 8,001 characters. Keep it to 8,000 or fewer.", tooLongPage, StringComparison.Ordinal);
            Assert.Contains("<strong>8,001</strong> of 8,000 characters", tooLongPage, StringComparison.Ordinal);
            Assert.Contains("Nothing was saved.", tooLongPage, StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.OK, blank.StatusCode);
            Assert.Contains("Write at least a few words; blank text can&#x27;t be saved.", blankPage, StringComparison.Ordinal);
            Assert.DoesNotContain("Too long", blankPage, StringComparison.Ordinal);
        }

        var after = Assert.Single(await RowsAsync(db));
        Assert.Equal((before.Preferences, before.Version, before.UpdatedAt), (after.Preferences, after.Version, after.UpdatedAt));
        Assert.True(
            await otlp.WaitUntilAsync(r => RejectedLogs(r).Any(l => l.Attributes["Reason"].Text == "too_long")),
            "the 'profile save rejected' log never reached OTLP");
        var rejected = Assert.Single(RejectedLogs(otlp.Requests), l => l.Attributes["Reason"].Text == "too_long");
        Assert.Equal("8001", rejected.Attributes["Length"].Text);
        Assert.Contains(RejectedLogs(otlp.Requests), l => l.Attributes["Reason"].Text == "blank");

        canary.AssertAbsentFrom(otlp);
        canary.AssertAbsentFrom(output);
    }

    // ---- AC5: a closed guard shows no stored text, refuses to save and never queries owner_profile -----------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithTheGuardClosedTheOwnerSeesTheLockedPageWith503WithoutTheStoredTextAndASaveIsRefusedWith403()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        var canary = TelemetryCanary.Create();
        await SeedAsync(db, $"Fictional saved preferences {canary}");
        var before = Assert.Single(await RowsAsync(db));
        var sql = new OwnerProfileSqlRecorder();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, sql, railway: FixedEnvironmentVariables.Production());
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AntiforgeryTokenAsync(browser, "/digests/latest");

        using var get = await browser.GetAsync("/profile");
        var page = await get.Content.ReadAsStringAsync();
        using var post = await browser.PostFormAsync("/profile", [new("__RequestVerificationToken", token), new("Preferences", "Fictional replacement.")]);
        var refused = await post.Content.ReadAsStringAsync();

        // M1-T9: the locked page answers 503, as the hard-filters save does.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, get.StatusCode);
        Assert.Contains(LockedHeadline, page, StringComparison.Ordinal);
        Assert.DoesNotContain(canary.Value, page, StringComparison.Ordinal);
        Assert.DoesNotContain("<textarea", page, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
        Assert.Contains(LockedHeadline, refused, StringComparison.Ordinal);
        Assert.DoesNotContain(canary.Value, refused, StringComparison.Ordinal);
        var after = Assert.Single(await RowsAsync(db));
        Assert.Equal((before.Preferences, before.Version, before.UpdatedAt), (after.Preferences, after.Version, after.UpdatedAt));
        Assert.Empty(sql.Commands);
    }

    // ---- AC6: without the owner's sign-in, M1-T3 applies and owner_profile is never queried -------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnAnonymousRequestIsSentToSignInAndANonOwnerIsDeniedWithoutQueryingOwnerProfile()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var canary = TelemetryCanary.Create();
        await SeedAsync(db, $"Fictional saved preferences {canary}");
        var sql = new OwnerProfileSqlRecorder();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, sql);
        var anonymous = new TestBrowser(CreateClient(factory));
        var stranger = new TestBrowser(CreateClient(factory));
        var run = await GoogleSignIn.RunAsync(stranger, google, "stranger@example.test");
        using var callback = run.Callback;

        using var anonymousGet = await anonymous.GetAsync("/profile");
        using var anonymousPost = await anonymous.PostFormAsync("/profile", [new("Preferences", "Fictional replacement.")]);
        using var strangerGet = await stranger.GetAsync("/profile");
        using var strangerPost = await stranger.PostFormAsync("/profile", [new("Preferences", "Fictional replacement.")]);

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/denied", callback.Headers.Location?.OriginalString);
        Assert.False(stranger.Cookies.ContainsKey("JobRadar.Auth"), "the non-owner's sign-in issued the auth cookie");
        Assert.DoesNotContain(stranger.SetCookieHeaders, h => h.StartsWith("JobRadar.Auth=", StringComparison.Ordinal) && !h.StartsWith("JobRadar.Auth=;", StringComparison.Ordinal));
        foreach (var response in new[] { anonymousGet, anonymousPost, strangerGet, strangerPost })
        {
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal("/signin?ReturnUrl=%2Fprofile", response.Headers.Location?.OriginalString);
        }

        foreach (var response in new[] { anonymousGet, anonymousPost, strangerGet, strangerPost })
        {
            Assert.DoesNotContain(canary.Value, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        Assert.Equal("Fictional saved preferences " + canary.Value, Assert.Single(await RowsAsync(db)).Preferences);
        Assert.Empty(sql.Commands);
    }

    // ---- #231: /profile in Polish ----------------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithPolishChosenTheEmptyProfileShowsItsHeadingsLabelsHintsAndButtonsInPolish()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "pl");
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var get = await browser.GetAsync("/profile");
        var page = WebUtility.HtmlDecode(await get.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        var limit = 8000.ToString("N0", ProfileTexts.Polish);
        foreach (var expected in new[]
        {
            ProfileTexts.Pl("EyebrowNotSet") + "</p>",
            "<h1>" + ProfileTexts.Pl("Headline") + "</h1>",
            ProfileTexts.Pl("Lead"),
            ">" + ProfileTexts.Pl("PreferencesLabel") + "</label>",
            ProfileTexts.Pl("PreferencesHint"),
            "placeholder=\"" + ProfileTexts.Pl("PreferencesPlaceholder") + "\"",
            ProfileTexts.Pl("UpToCharacters", limit),
            ">" + ProfileTexts.Pl("SavePreferences") + "</button>",
            "<h2 id=\"filters-title\">" + ProfileTexts.Pl("HardFilters") + "</h2>",
            ProfileTexts.Pl("DropNote"),
            ProfileTexts.Pl("RuleCompany"), ProfileTexts.Pl("HintCompany"),
            ProfileTexts.Pl("RuleWorkMode"), ProfileTexts.Pl("HintWorkMode"),
            ProfileTexts.Pl("SalaryFloor"), ProfileTexts.Pl("FloorHint"),
            ">" + ProfileTexts.Pl("Amount") + "</label>", ">" + ProfileTexts.Pl("Currency") + "</label>", ">" + ProfileTexts.Pl("Per") + "</label>",
            "placeholder=\"" + ProfileTexts.Pl("NoRule") + "\"",
            ProfileTexts.Pl("FootNoRules"),
            ">" + ProfileTexts.Pl("SaveHardFilters") + "</button>",
            ProfileTexts.Pl("UsageTitle"), ProfileTexts.Pl("FactPrivacyText"),
        })
        {
            Assert.Contains(expected, page, StringComparison.Ordinal);
        }

        Assert.Contains("Ustawiono <strong>0</strong> z 7 reguł", page, StringComparison.Ordinal);
        Assert.Contains("Do <strong>8\u00a0000</strong> znaków", page, StringComparison.Ordinal);
        foreach (var english in new[] { "Tell the radar", "Save preferences", "Save hard filters", "Matching offers are dropped before ranking.", "How the radar uses this", "What I'm looking for", "No rule" })
        {
            Assert.DoesNotContain(english, page, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithPolishChosenTheSavedProfileShowsPolishCountsAndStampAndTheStoredTextUnchanged()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "pl");
        var stored = "Zmyślone preferencje: zespół „produktowy”, praca zdalna, żadnych nadgodzin. " + new string('ą', 1200);
        await SeedAsync(db, stored);
        var row = Assert.Single(await RowsAsync(db));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var get = await browser.GetAsync("/profile");
        var raw = await get.Content.ReadAsStringAsync();
        var page = WebUtility.HtmlDecode(raw);

        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        var pl = ProfileTexts.Polish;
        Assert.Contains(ProfileTexts.Pl("EyebrowSaved") + "</p>", page, StringComparison.Ordinal);
        Assert.Contains(ProfileTexts.Pl("CharactersOf", stored.Length.ToString("N0", pl), 8000.ToString("N0", pl)), page, StringComparison.Ordinal);
        Assert.Contains("<strong>1\u00a0276</strong> z 8\u00a0000 znaków", page, StringComparison.Ordinal);
        var stamp = DateTime.SpecifyKind(row.UpdatedAt, DateTimeKind.Utc).ToString("d MMM yyyy, HH:mm", pl) + " UTC";
        Assert.Contains(ProfileTexts.Pl("LastSaved") + " <span class=\"mono\">" + stamp + "</span>", page, StringComparison.Ordinal);
        Assert.Contains(ProfileTexts.Pl("SavedNotice"), page, StringComparison.Ordinal);
        Assert.Equal(stored, WebUtility.HtmlDecode(TextareaContent(raw)));
        Assert.DoesNotContain("Profile · Saved", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Last saved", page, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithPolishChosenOverlongAndBlankSavesShowPolishMessagesWithPolishCountsAndLeaveTheRow()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "pl");
        var canary = TelemetryCanary.Create();
        await SeedAsync(db, "Zmyślone zapisane preferencje.");
        var before = Assert.Single(await RowsAsync(db));
        await using var otlp = new OtlpTestReceiver();
        await using var google = new FakeGoogle();
        HttpResponseMessage tooLong;
        HttpResponseMessage blank;
        using var output = new CapturedConsole();
        await using (var factory = CreateFactory(db, google, otlp: otlp))
        {
            var browser = new TestBrowser(CreateClient(factory));
            await GoogleSignIn.SignInOwnerAsync(browser, google);
            var token = await AntiforgeryTokenAsync(browser, "/profile");
            var overlong = canary.Value + new string('x', 8001 - canary.Value.Length);
            tooLong = await browser.PostFormAsync("/profile", [new("__RequestVerificationToken", token), new("Preferences", overlong)]);
            blank = await browser.PostFormAsync("/profile", [new("__RequestVerificationToken", token), new("Preferences", " \r\n\t ")]);
        }

        var pl = ProfileTexts.Polish;
        var tooLongMessage = ProfileTexts.Pl("TooLong", 8001.ToString("N0", pl), 8000.ToString("N0", pl));
        using (tooLong)
        using (blank)
        {
            var tooLongPage = WebUtility.HtmlDecode(await tooLong.Content.ReadAsStringAsync());
            var blankPage = WebUtility.HtmlDecode(await blank.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.OK, tooLong.StatusCode);
            Assert.Contains(tooLongMessage, tooLongPage, StringComparison.Ordinal);
            Assert.Contains("Za długi: 8\u00a0001 znaków. Zmieść się w 8\u00a0000 lub mniej.", tooLongPage, StringComparison.Ordinal);
            Assert.Contains("<strong>" + ProfileTexts.Pl("NothingSaved") + "</strong> " + ProfileTexts.Pl("EarlierStillUsed") + " " + ProfileTexts.Pl("ShortenAndSave"), tooLongPage, StringComparison.Ordinal);
            Assert.Contains(ProfileTexts.Pl("EyebrowNotSaved"), tooLongPage, StringComparison.Ordinal);
            var stamp = DateTime.SpecifyKind(before.UpdatedAt, DateTimeKind.Utc).ToString("d MMM yyyy, HH:mm", pl) + " UTC";
            Assert.Contains(ProfileTexts.Pl("LastSaved") + " <span class=\"mono\">" + stamp + "</span>" + ProfileTexts.Pl("Unchanged"), tooLongPage, StringComparison.Ordinal);
            Assert.DoesNotContain("Too long", tooLongPage, StringComparison.Ordinal);
            Assert.DoesNotContain("Nothing was saved", tooLongPage, StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.OK, blank.StatusCode);
            Assert.Contains(ProfileTexts.Pl("Blank"), blankPage, StringComparison.Ordinal);
            Assert.Contains("<strong>" + ProfileTexts.Pl("NothingSaved") + "</strong>", blankPage, StringComparison.Ordinal);
            Assert.DoesNotContain("Za długi", blankPage, StringComparison.Ordinal);
            Assert.DoesNotContain("blank text", blankPage, StringComparison.Ordinal);
        }

        var after = Assert.Single(await RowsAsync(db));
        Assert.Equal((before.Preferences, before.Version, before.UpdatedAt), (after.Preferences, after.Version, after.UpdatedAt));
        Assert.True(
            await otlp.WaitUntilAsync(r => RejectedLogs(r).Any(l => l.Attributes["Reason"].Text == "too_long")),
            "the 'profile save rejected' log never reached OTLP");
        var rejected = Assert.Single(RejectedLogs(otlp.Requests), l => l.Attributes["Reason"].Text == "too_long");
        Assert.Equal("8001", rejected.Attributes["Length"].Text);
        canary.AssertAbsentFrom(otlp);
        canary.AssertAbsentFrom(output);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithPolishChosenAndTheGuardClosedTheLockedPageIsPolishWithTheSameStatusesAndNoOwnerProfileSql()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "pl");
        var canary = TelemetryCanary.Create();
        await SeedAsync(db, $"Zmyślone preferencje {canary}");
        var sql = new OwnerProfileSqlRecorder();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, sql, railway: FixedEnvironmentVariables.Production());
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AntiforgeryTokenAsync(browser, "/digests/latest");

        using var get = await browser.GetAsync("/profile");
        var page = WebUtility.HtmlDecode(await get.Content.ReadAsStringAsync());
        using var post = await browser.PostFormAsync("/profile", [new("__RequestVerificationToken", token), new("Preferences", "Zmyślony zamiennik.")]);
        var refused = WebUtility.HtmlDecode(await post.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, get.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
        foreach (var body in new[] { page, refused })
        {
            Assert.Contains(ProfileTexts.Pl("EyebrowLocked"), body, StringComparison.Ordinal);
            Assert.Contains("<h1>" + ProfileTexts.Pl("LockedHeadline") + "</h1>", body, StringComparison.Ordinal);
            Assert.Contains(ProfileTexts.Pl("LockedLead"), body, StringComparison.Ordinal);
            Assert.Contains(ProfileTexts.Pl("LockedPanelText"), body, StringComparison.Ordinal);
            Assert.Contains(">" + ProfileTexts.Pl("BackToHome") + "</a>", body, StringComparison.Ordinal);
            Assert.Contains(ProfileTexts.Pl("WhyLocked"), body, StringComparison.Ordinal);
            Assert.DoesNotContain(LockedHeadline, body, StringComparison.Ordinal);
            Assert.DoesNotContain("Back to home", body, StringComparison.Ordinal);
            Assert.DoesNotContain(canary.Value, body, StringComparison.Ordinal);
            Assert.DoesNotContain("<textarea", body, StringComparison.Ordinal);
        }

        Assert.Empty(sql.Commands);
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static string CanonicalVersion(string preferences)
    {
        var json = "{\"preferences\":" + System.Text.Json.JsonSerializer.Serialize(preferences) + ",\"hardFilters\":[]}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    private static async Task SeedAsync(string db, string preferences)
    {
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO owner_profile (id, preferences, version, updated_at) VALUES (1, @text, repeat('d', 64), now());",
            connection);
        command.Parameters.AddWithValue("text", preferences);
        await command.ExecuteNonQueryAsync();
    }

    private sealed record Row(string Preferences, string HardFilters, string Version, DateTime UpdatedAt);

    private static async Task<List<Row>> RowsAsync(string db)
    {
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT preferences, hard_filters::text, version, updated_at FROM owner_profile ORDER BY id", connection);
        var rows = new List<Row>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new Row(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetDateTime(3)));
        }

        return rows;
    }

    private static IEnumerable<Otlp.DetailedLog> RejectedLogs(IEnumerable<OtlpRequest> requests) =>
        Otlp.DetailedLogs(requests.Where(r => r.Path == "/v1/logs"))
            .Where(l => l.Body.StartsWith("profile save rejected", StringComparison.Ordinal) && l.Attributes.ContainsKey("Reason"));

    private static async Task<string> AntiforgeryTokenAsync(TestBrowser browser, string path)
    {
        using var response = await browser.GetAsync(path);
        var token = AntiforgeryToken(await response.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrEmpty(token), $"{path} carries no antiforgery token");
        return token;
    }

    private static string AntiforgeryToken(string page) =>
        AntiforgeryField().Match(page) is { Success: true } match ? WebUtility.HtmlDecode(match.Groups["value"].Value) : string.Empty;

    private static string TextareaContent(string page) =>
        Textarea().Match(page) is { Success: true } match ? match.Groups["text"].Value : throw new InvalidOperationException("The page has no preferences box.");

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<value>[^\"]+)\"")]
    private static partial Regex AntiforgeryField();

    [GeneratedRegex("<textarea[^>]*id=\"preferences\"[^>]*>(?<text>.*?)</textarea>", RegexOptions.Singleline)]
    private static partial Regex Textarea();

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri("https://localhost"),
        });

    /// <summary>
    /// The API as deployed (Production) with substituted staging markers and the flag, so the guard is open unless
    /// <paramref name="railway"/> says otherwise; optionally recording owner_profile SQL and exporting to OTLP.
    /// </summary>
    private static WebApplicationFactory<Program> CreateFactory(
        string connectionString,
        FakeGoogle google,
        OwnerProfileSqlRecorder? sql = null,
        FixedEnvironmentVariables? railway = null,
        OtlpTestReceiver? otlp = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:JobRadar", connectionString);
            var settings = PrivateDataTestSettings.Open();
            settings["ConnectionStrings:JobRadar"] = connectionString;
            settings[TelemetryTestSettings.OtlpEndpoint] = otlp?.BaseUrl ?? string.Empty;
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings)));
            builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Information));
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

    /// <summary>Records every database command an OfferDbContext runs that references owner_profile.</summary>
    private sealed class OwnerProfileSqlRecorder : DbCommandInterceptor
    {
        private readonly ConcurrentQueue<string> _commands = new();

        public IReadOnlyCollection<string> Commands => _commands.ToArray();

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Record(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        private void Record(DbCommand command)
        {
            if (command.CommandText.Contains("owner_profile", StringComparison.Ordinal))
            {
                _commands.Enqueue(command.CommandText);
            }
        }
    }
}
