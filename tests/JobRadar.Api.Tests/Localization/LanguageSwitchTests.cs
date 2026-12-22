using System.Net;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace JobRadar.Api.Tests.Localization;

/// <summary>
/// The owner's language through the app's real routes against Postgres, in production with the private-data guard
/// closed (the language is not private): Polish by default, the header switch storing English in app_settings,
/// persistence across sign-out and a second host, local-only return URLs and refused posts. All text is fictional.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed partial class LanguageSwitchTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    // ---- AC1: with nothing stored the layout is Polish -----------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithNoStoredLanguageTheOwnerSeesThePolishLayoutOnTheLatestDigest()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var response = await browser.GetAsync("/digests/latest");
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("<html lang=\"pl\">", page, StringComparison.Ordinal);
        Assert.Contains(">Przejdź do treści</a>", page, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Główna\"", page, StringComparison.Ordinal);
        Assert.Contains("aria-current=\"page\">Najnowsze</a>", page, StringComparison.Ordinal);
        foreach (var label in new[] { ">Archiwum</a>", ">Profil</a>", ">CV</a>", ">Materiały</a>", ">Źródła</a>", ">Zapytaj</a>" })
        {
            Assert.Contains(label, page, StringComparison.Ordinal);
        }

        Assert.Contains(">Wyloguj</button>", page, StringComparison.Ordinal);
        Assert.Contains("Job Radar · prywatny, jeden właściciel", page, StringComparison.Ordinal);
        Assert.Matches("<title>[^<]+ · Job Radar</title>", page);
        Assert.Contains("value=\"pl\" lang=\"pl\" aria-pressed=\"true\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Skip to content", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Sign out", page, StringComparison.Ordinal);
        Assert.DoesNotContain("private, single owner", page, StringComparison.Ordinal);
        Assert.Empty(await LanguageRowsAsync(db));
    }

    // ---- AC3: the switch on /profile stores English and returns to /profile -----------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SwitchingToEnglishOnProfileStoresItAndReturnsToProfileInEnglish()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        using var profile = await browser.GetAsync("/profile");
        var profilePage = WebUtility.HtmlDecode(await profile.Content.ReadAsStringAsync());
        Assert.Contains("<html lang=\"pl\">", profilePage, StringComparison.Ordinal);
        Assert.Contains("name=\"returnUrl\" value=\"/profile\"", profilePage, StringComparison.Ordinal);

        using var switched = await browser.PostFormAsync("/language", [new("__RequestVerificationToken", LanguageFormToken(profilePage)), new("language", "en"), new("returnUrl", "/profile")]);

        Assert.Equal(HttpStatusCode.SeeOther, switched.StatusCode);
        Assert.Equal("/profile", switched.Headers.Location?.OriginalString);
        Assert.Equal(["1 en"], await LanguageRowsAsync(db));
        Assert.DoesNotContain(browser.SetCookieHeaders, h => h.StartsWith("JobRadar.Language=", StringComparison.Ordinal));
        using var after = await browser.GetAsync("/profile");
        var afterPage = WebUtility.HtmlDecode(await after.Content.ReadAsStringAsync());
        Assert.Contains("<html lang=\"en\">", afterPage, StringComparison.Ordinal);
        Assert.Contains(">Sign out</button>", afterPage, StringComparison.Ordinal);
        Assert.Contains("<a href=\"/profile\" aria-current=\"page\">Profile</a>", afterPage, StringComparison.Ordinal);
        Assert.Contains("value=\"en\" lang=\"en\" aria-pressed=\"true\"", afterPage, StringComparison.Ordinal);
        Assert.DoesNotContain("Wyloguj", afterPage, StringComparison.Ordinal);
    }

    // ---- AC4: English survives a sign-out and sign-in, and a second host on the same database --------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StoredEnglishIsShownAfterSigningOutAndInAgainAndThroughTheNextHostOnTheSameDatabase()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using (var google = new FakeGoogle())
        await using (var first = CreateFactory(db, google))
        {
            var browser = new TestBrowser(CreateClient(first));
            await GoogleSignIn.SignInOwnerAsync(browser, google);
            using var latest = await browser.GetAsync("/digests/latest");
            var token = LanguageFormToken(await latest.Content.ReadAsStringAsync());
            using var switched = await browser.PostFormAsync("/language", [new("__RequestVerificationToken", token), new("language", "EN"), new("returnUrl", "/digests/latest")]);
            Assert.Equal(HttpStatusCode.SeeOther, switched.StatusCode);

            using var english = await browser.GetAsync("/digests/latest");
            using var signOut = await browser.PostFormAsync("/signout", [new("__RequestVerificationToken", LanguageFormToken(await english.Content.ReadAsStringAsync()))]);
            Assert.Equal(HttpStatusCode.Redirect, signOut.StatusCode);
            Assert.False(browser.Cookies.ContainsKey("JobRadar.Auth"));

            await GoogleSignIn.SignInOwnerAsync(browser, google);
            using var again = await browser.GetAsync("/digests/latest");
            AssertEnglishLayout(await again.Content.ReadAsStringAsync());
        }

        await using var google2 = new FakeGoogle();
        await using var second = CreateFactory(db, google2);
        var browser2 = new TestBrowser(CreateClient(second));
        await GoogleSignIn.SignInOwnerAsync(browser2, google2);

        using var restarted = await browser2.GetAsync("/digests/latest");

        AssertEnglishLayout(await restarted.Content.ReadAsStringAsync());
        Assert.Equal(["1 en"], await LanguageRowsAsync(db));
    }

    // ---- AC6: a return URL that can leave the site goes home, and the language is still saved ----------------------

    [Theory]
    [InlineData("https://evil.example/x")]
    [InlineData("//evil.example")]
    [InlineData("/\\evil.example")]
    [InlineData("")]
    [Trait("Category", "Integration")]
    public async Task AReturnUrlThatIsNotLocalRedirectsHomeAndTheLanguageIsStillSaved(string returnUrl)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        using var latest = await browser.GetAsync("/digests/latest");
        var token = LanguageFormToken(await latest.Content.ReadAsStringAsync());

        using var switched = await browser.PostFormAsync("/language", [new("__RequestVerificationToken", token), new("language", "en"), new("returnUrl", returnUrl)]);

        Assert.Equal(HttpStatusCode.SeeOther, switched.StatusCode);
        Assert.Equal("/", switched.Headers.Location?.OriginalString);
        Assert.Equal(["1 en"], await LanguageRowsAsync(db));
    }

    // ---- AC7: no valid token, or a language other than pl/en, is 400 and changes nothing ---------------------------

    [Theory]
    [InlineData(false, "en")]
    [InlineData(true, "de")]
    [InlineData(true, "")]
    [Trait("Category", "Integration")]
    public async Task APostWithoutAValidTokenOrWithAnotherLanguageIs400AndLeavesTheStoredLanguage(bool withToken, string language)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ExecuteAsync(db, "INSERT INTO app_settings (id, language, updated_at) VALUES (1, 'pl', '2031-01-02T03:04:05Z');");
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        using var latest = await browser.GetAsync("/digests/latest");
        var token = withToken ? LanguageFormToken(await latest.Content.ReadAsStringAsync()) : "not-a-token";

        using var refused = await browser.PostFormAsync("/language", [new("__RequestVerificationToken", token), new("language", language), new("returnUrl", "/digests/latest")]);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(["1 pl 2031-01-02T03:04:05Z"], await RowsAsync(db, "SELECT id || ' ' || language || ' ' || to_char(updated_at AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS\"Z\"') FROM app_settings"));
        Assert.DoesNotContain(browser.SetCookieHeaders, h => h.StartsWith("JobRadar.Language=", StringComparison.Ordinal));
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static void AssertEnglishLayout(string html)
    {
        var page = WebUtility.HtmlDecode(html);
        Assert.Contains("<html lang=\"en\">", page, StringComparison.Ordinal);
        Assert.Contains(">Skip to content</a>", page, StringComparison.Ordinal);
        Assert.Contains("aria-current=\"page\">Latest</a>", page, StringComparison.Ordinal);
        Assert.Contains(">Profile</a>", page, StringComparison.Ordinal);
        Assert.Contains(">Sign out</button>", page, StringComparison.Ordinal);
        Assert.Contains("Job Radar · private, single owner", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Wyloguj", page, StringComparison.Ordinal);
    }

    private static Task<List<string>> LanguageRowsAsync(string db) => RowsAsync(db, "SELECT id || ' ' || language FROM app_settings ORDER BY id");

    private static async Task<List<string>> RowsAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var batch = new NpgsqlBatch(connection) { BatchCommands = { new NpgsqlBatchCommand(sql) } };
        await using var reader = await batch.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var batch = new NpgsqlBatch(connection) { BatchCommands = { new NpgsqlBatchCommand(sql) } };
        await batch.ExecuteNonQueryAsync();
    }

    /// <summary>The antiforgery token inside the header's language form.</summary>
    private static string LanguageFormToken(string page) =>
        LanguageForm().Match(page) is { Success: true } match
            ? WebUtility.HtmlDecode(match.Groups["value"].Value)
            : throw new InvalidOperationException("The page has no language form with an antiforgery token.");

    [GeneratedRegex("<form class=\"lang\"[^>]*>\\s*<input name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<value>[^\"]+)\"")]
    private static partial Regex LanguageForm();

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri("https://localhost"),
        });

    /// <summary>The API in production on <paramref name="connectionString"/>, with the private-data guard closed.</summary>
    private static WebApplicationFactory<Program> CreateFactory(string connectionString, FakeGoogle google) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:JobRadar", connectionString);
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(
                TelemetryTestSettings.Isolated(new Dictionary<string, string?> { ["ConnectionStrings:JobRadar"] = connectionString })));
            builder.ConfigureTestServices(google.AttachTo);
        });
}
