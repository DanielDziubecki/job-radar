using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobRadar.Api.Tests.Sources;

[Collection(HostTestsGroup.Name)]
[Trait("Category", "Integration")]
public sealed partial class SourcesPageTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    [Fact]
    public async Task TheOwnerSeesTheEmptyBoardAndAProtectedAddForm()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);

        using var response = await browser.GetAsync("/sources");
        var page = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("No sources yet.", page, StringComparison.Ordinal);
        Assert.Contains("<a href=\"/sources\" aria-current=\"page\">Źródła</a>", WebUtility.HtmlDecode(page), StringComparison.Ordinal);
        Assert.True(page.IndexOf("href=\"/material\"", StringComparison.Ordinal) < page.IndexOf("href=\"/sources\"", StringComparison.Ordinal));
        Assert.NotEmpty(FormToken(page, "/sources"));
    }

    [Theory]
    [InlineData("Rss", "RSS / Atom", "")]
    [InlineData("JustJoinIt", "justjoin.it", "skills=fictional")]
    [InlineData("NoFluffJobs", "No Fluff Jobs", "category=fictional")]
    public async Task TheOwnerAddsAnEnabledSourceAndItsSettingsSurviveReload(string kind, string label, string filter)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var first = await browser.GetAsync("/sources");
        var token = FormToken(await first.Content.ReadAsStringAsync(), "/sources");

        using var add = await browser.PostFormAsync("/sources", SaveFields(token, "Fictional jobs", kind, FeedUrl, filter));
        Assert.Equal(HttpStatusCode.OK, add.StatusCode);
        using var reload = await browser.GetAsync("/sources");
        Assert.Equal(HttpStatusCode.OK, reload.StatusCode);
        foreach (var response in new[] { add, reload })
        {
            var row = SourceRow(await response.Content.ReadAsStringAsync(), "Fictional jobs");
            foreach (var text in new[] { label, FeedUrl, filter.Length == 0 ? "None" : filter, "Enabled", "Never fetched" })
            {
                Assert.Contains(text, row, StringComparison.Ordinal);
            }
        }

        var stored = Assert.Single(await RowsAsync(db));
        Assert.Equal(("Fictional jobs", kind, FeedUrl, filter.Length == 0 ? null : filter, true), (stored.DisplayName, stored.Kind, stored.Url, stored.Filter, stored.Enabled));
    }

    [Fact]
    public async Task TheOwnerEditsTheSameSourceAndCanDisableAndReenableIt()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var id = await SeedAsync(db);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var edit = await browser.GetAsync($"/sources?edit={id}");
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        var editPage = await edit.Content.ReadAsStringAsync();
        Assert.Contains("value=\"Fictional stored feed\"", editPage, StringComparison.Ordinal);
        Assert.Contains("Save changes", editPage, StringComparison.Ordinal);
        Assert.Contains($"name=\"Id\" value=\"{id}\"", editPage, StringComparison.Ordinal);
        var token = FormToken(editPage, "/sources");
        const string changedUrl = "https://fictional.example.test/other.xml";

        foreach (var enabled in new[] { false, true })
        {
            using var save = await browser.PostFormAsync("/sources", SaveFields(token, "Fictional renamed feed", "Rss", changedUrl, "", enabled, id));
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);
            using var reload = await browser.GetAsync("/sources");
            Assert.Equal(HttpStatusCode.OK, reload.StatusCode);
            foreach (var response in new[] { save, reload })
            {
                var row = SourceRow(await response.Content.ReadAsStringAsync(), "Fictional renamed feed");
                Assert.Contains(changedUrl, row, StringComparison.Ordinal);
                Assert.Contains(enabled ? ">Enabled</span>" : ">Disabled</span>", row, StringComparison.Ordinal);
            }

            var stored = Assert.Single(await RowsAsync(db));
            Assert.Equal((id, "Fictional renamed feed", changedUrl, enabled), (stored.Id, stored.DisplayName, stored.Url, stored.Enabled));
        }

        using var unknown = await browser.GetAsync("/sources?edit=99999");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task RemovingASourceRemovesItsRowAndStaleIdsReturnNotFound()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var id = await SeedAsync(db);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var list = await browser.GetAsync("/sources");
        var row = SourceRow(await list.Content.ReadAsStringAsync(), "Fictional stored feed");
        const string action = "/sources?handler=Delete";
        var token = FormToken(row, action);
        var form = Assert.Single(Forms().Matches(row));
        Assert.Contains($"name=\"Id\" value=\"{id}\"", form.Groups["body"].Value, StringComparison.Ordinal);
        KeyValuePair<string, string>[] fields = [new("__RequestVerificationToken", token), new("Id", id.ToString(CultureInfo.InvariantCulture))];

        using var remove = await browser.PostFormAsync(action, fields);
        Assert.Equal(HttpStatusCode.OK, remove.StatusCode);
        Assert.DoesNotContain("Fictional stored feed", await remove.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Empty(await RowsAsync(db));

        using var staleRemove = await browser.PostFormAsync(action, fields);
        using var staleSave = await browser.PostFormAsync("/sources", SaveFields(token, "Fictional edit", "Rss", FeedUrl, "", id: id));
        using var staleInvalidSave = await browser.PostFormAsync("/sources", SaveFields(token, "", "Rss", FeedUrl, "", id: id));
        Assert.Equal(HttpStatusCode.NotFound, staleRemove.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, staleSave.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, staleInvalidSave.StatusCode);
        Assert.Empty(await RowsAsync(db));
    }

    [Fact]
    public async Task EachRowShowsItsOwnLastFetchOutcomeAndOnlyTheSafeReason()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedAsync(db);
        var now = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2031, 1, 2, 3, 4, 0, TimeSpan.Zero));
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            var failed = await store.AddAsync("Fictional throttled feed", "Rss", FeedUrl, null, true, default);
            var successful = await store.AddAsync("Fictional successful feed", "Rss", FeedUrl, null, true, default);
            await store.RecordFetchResultAsync(failed.ArchiveKey, new(now.GetUtcNow(), OfferSourceFetchStatus.Failed, 0, "http-status-429"), default);
            await store.RecordFetchResultAsync(successful.ArchiveKey, new(now.GetUtcNow(), OfferSourceFetchStatus.Succeeded, 27, null), default);
        }

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var response = await browser.GetAsync("/sources");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();

        Assert.Contains("Never fetched", SourceRow(page, "Fictional stored feed"), StringComparison.Ordinal);
        var success = SourceRow(page, "Fictional successful feed");
        Assert.Contains("2 Jan 2031, 03:04 UTC", success, StringComparison.Ordinal);
        Assert.Contains("<strong>27</strong> offers read", success, StringComparison.Ordinal);
        var failure = SourceRow(page, "Fictional throttled feed");
        Assert.Contains("2 Jan 2031, 03:04 UTC", failure, StringComparison.Ordinal);
        Assert.Contains("<strong>0</strong> offers read", failure, StringComparison.Ordinal);
        Assert.Contains("<code class=\"fetch-code\">http-status-429</code>", failure, StringComparison.Ordinal);
        Assert.DoesNotContain("Exception:", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Stack trace", page, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("blank_name", "Write a name.")]
    [InlineData("name_too_long", "The name is longer than 100 characters.")]
    [InlineData("unknown_kind", "Choose justjoin.it, No Fluff Jobs or RSS / Atom.")]
    [InlineData("blank_address", "Enter an absolute http or https address.")]
    [InlineData("invalid_address", "Enter an absolute http or https address.")]
    [InlineData("address_too_long", "The address is longer than 2,000 characters.")]
    [InlineData("blank_filter", "Enter a filter or leave it empty.")]
    [InlineData("filter_too_long", "The filter is longer than 2,000 characters.")]
    public async Task ARejectedEditKeepsTheRowAndReportsOnlySafeMessagesAndLengths(string reason, string message)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var id = await SeedAsync(db);
        var before = Assert.Single(await RowsAsync(db));
        var canary = TelemetryCanary.Create();
        var name = reason switch { "blank_name" => "   ", "name_too_long" => canary.Value + new string('n', 101), _ => "Fictional edit" };
        var kind = reason == "unknown_kind" ? canary.Value : "Rss";
        var url = reason switch
        {
            "blank_address" => "",
            "invalid_address" => "ftp://fictional.example.test/" + canary.Value,
            "address_too_long" => FeedUrl + "?q=" + canary.Value + new string('u', 2001),
            "blank_filter" => FeedUrl + "?q=" + canary.Value,
            _ => FeedUrl,
        };
        var filter = reason switch
        {
            "blank_filter" => "   ",
            "blank_name" or "blank_address" or "filter_too_long" => canary.Value + new string('f', 2001),
            _ => "",
        };
        var logs = new CollectingLoggerProvider();
        await using var otlp = new OtlpTestReceiver();
        await using var google = new FakeGoogle();
        using var output = new CapturedConsole();
        await using (var factory = CreateFactory(db, google, otlp: otlp, logs: logs))
        {
            var browser = await SignInAsync(factory, google);
            using var edit = await browser.GetAsync($"/sources?edit={id}");
            var token = FormToken(await edit.Content.ReadAsStringAsync(), "/sources");

            using var save = await browser.PostFormAsync("/sources", SaveFields(token, name, kind, url, filter, enabled: false, id: id));
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);
            var page = await save.Content.ReadAsStringAsync();
            Assert.Contains(message, page, StringComparison.Ordinal);
            Assert.Contains("Nothing was saved.", page, StringComparison.Ordinal);
            Assert.Contains("aria-invalid=\"true\"", page, StringComparison.Ordinal);
            Assert.Contains($"name=\"Id\" value=\"{id}\"", page, StringComparison.Ordinal);
            Assert.Contains("Save changes", page, StringComparison.Ordinal);
            if (reason != "blank_filter")
            {
                Assert.DoesNotContain(canary.Value, page, StringComparison.Ordinal);
            }

            // The server span ends just after the response is sent: wait for it while the host still runs, since a
            // span that ends after the host is disposed is never exported.
            Assert.True(await otlp.WaitUntilAsync(r => Otlp.Spans(r.Where(x => x.Path == "/v1/traces")).Any(s =>
                s.Kind == Otlp.SpanKindServer && s.Attributes.GetValueOrDefault("http.route") == "sources" && s.Attributes.GetValueOrDefault("http.request.method") == "POST")));
        }

        var after = Assert.Single(await RowsAsync(db));
        Assert.Equal((before.Id, before.DisplayName, before.Kind, before.Url, before.Filter, before.Enabled, before.UpdatedAt),
            (after.Id, after.DisplayName, after.Kind, after.Url, after.Filter, after.Enabled, after.UpdatedAt));
        var rejection = Assert.Single(logs.Entries, e => e.Message.StartsWith("source save rejected:", StringComparison.Ordinal));
        Assert.Equal(
            [("FilterLength", (object?)filter.Length), ("KindLength", kind.Length), ("NameLength", name.Length), ("Reason", reason), ("UrlLength", url.Length)],
            rejection.State.Where(p => p.Key != "{OriginalFormat}").OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => (p.Key, p.Value)));
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains(canary.Value, StringComparison.Ordinal));
        static IEnumerable<Otlp.DetailedLog> Rejections(IEnumerable<OtlpRequest> requests) =>
            Otlp.DetailedLogs(requests.Where(r => r.Path == "/v1/logs")).Where(l => l.Body.StartsWith("source save rejected:", StringComparison.Ordinal));
        Assert.True(await otlp.WaitUntilAsync(r => Rejections(r).Any()));
        Assert.Single(Rejections(otlp.Requests));
        canary.AssertAbsentFrom(otlp);
        canary.AssertAbsentFrom(output);
    }

    [Fact]
    public async Task SignedOutAndNonOwnerVisitorsAreSentToSignInWithoutSourceQueries()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var id = await SeedAsync(db);
        var sql = new CountingCommandInterceptor();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, sql);
        var anonymous = CreateBrowser(factory);
        var stranger = CreateBrowser(factory);
        var signIn = await GoogleSignIn.RunAsync(stranger, google, "stranger@example.test");
        using var callback = signIn.Callback;
        Assert.Equal("/denied", callback.Headers.Location?.OriginalString);

        foreach (var browser in new[] { anonymous, stranger })
        {
            using var get = await browser.GetAsync("/sources");
            using var edit = await browser.GetAsync($"/sources?edit={id}");
            using var save = await browser.PostFormAsync("/sources", SaveFields("", "Fictional unauthorized edit", "Rss", FeedUrl, "", id: id));
            using var remove = await browser.PostFormAsync("/sources?handler=Delete", [new("Id", id.ToString(CultureInfo.InvariantCulture))]);
            foreach (var response in new[] { get, edit, save, remove })
            {
                Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
                Assert.Equal("/signin?ReturnUrl=%2Fsources", response.Headers.Location?.OriginalString);
                var body = await response.Content.ReadAsStringAsync();
                Assert.DoesNotContain("Fictional stored feed", body, StringComparison.Ordinal);
                Assert.DoesNotContain(FeedUrl, body, StringComparison.Ordinal);
                Assert.DoesNotContain("Never fetched", body, StringComparison.Ordinal);
            }
        }

        Assert.Equal(0, sql.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnerSaveAndDeleteWithoutAValidAntiforgeryTokenLeaveSourcesUnchanged(bool sendInvalidToken)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var id = await SeedAsync(db);
        var before = Assert.Single(await RowsAsync(db));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var list = await browser.GetAsync("/sources");
        var token = FormToken(await list.Content.ReadAsStringAsync(), "/sources");
        var invalid = token + "-invalid";
        var saveFields = SaveFields(invalid, "Fictional unauthorized edit", "Rss", FeedUrl, "", enabled: false, id: id);
        List<KeyValuePair<string, string>> deleteFields = [new("Id", id.ToString(CultureInfo.InvariantCulture))];
        if (sendInvalidToken)
        {
            deleteFields.Add(new("__RequestVerificationToken", invalid));
        }
        else
        {
            saveFields.RemoveAt(0);
        }

        using var save = await browser.PostFormAsync("/sources", saveFields);
        using var delete = await browser.PostFormAsync("/sources?handler=Delete", deleteFields);

        Assert.Equal(HttpStatusCode.BadRequest, save.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, delete.StatusCode);
        var after = Assert.Single(await RowsAsync(db));
        Assert.Equal((before.Id, before.DisplayName, before.Enabled, before.UpdatedAt), (after.Id, after.DisplayName, after.Enabled, after.UpdatedAt));
    }

    [Fact]
    public async Task GetAndSaveReturn503BeforeTheSourcesMigrationWithoutQueryingSources()
    {
        var db = await postgres.CreateDatabaseMigratedToAsync("AddCvVersions");
        var sql = new CountingCommandInterceptor();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, sql);
        var browser = await SignInAsync(factory, google);
        using var otherPage = await browser.GetAsync("/digests/latest");
        var token = Token(await otherPage.Content.ReadAsStringAsync());
        var before = sql.Count;

        using var list = await browser.GetAsync("/sources");
        using var save = await browser.PostFormAsync("/sources", SaveFields(token, "Fictional new feed", "Rss", FeedUrl, ""));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, list.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, save.StatusCode);
        Assert.Equal(before, sql.Count);
    }

    private static async Task<long> SeedAsync(string db)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        var source = await new OfferSourceStore(context).AddAsync("Fictional stored feed", "Rss", FeedUrl, null, true, default);
        return source.Id;
    }

    private const string FeedUrl = "https://fictional.example.test/jobs.atom";

    private static List<KeyValuePair<string, string>> SaveFields(string token, string name, string kind, string url, string filter, bool enabled = true, long? id = null)
    {
        List<KeyValuePair<string, string>> fields = [new("__RequestVerificationToken", token), new("Name", name), new("Kind", kind), new("Url", url), new("Filter", filter)];
        if (enabled)
        {
            fields.Add(new("Enabled", "true"));
        }

        if (id is { } sourceId)
        {
            fields.Add(new("Id", sourceId.ToString(CultureInfo.InvariantCulture)));
        }

        return fields;
    }

    private static async Task<IReadOnlyList<OfferSource>> RowsAsync(string db)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        return await new OfferSourceStore(context).ListAsync(default);
    }

    private static string SourceRow(string page, string name) =>
        Assert.Single(SourceRows().Matches(page), m => m.Value.Contains($">{name}</h3>", StringComparison.Ordinal)).Value;

    [GeneratedRegex("<li[^>]*>.*?</li>", RegexOptions.Singleline)]
    private static partial Regex SourceRows();

    private static string FormToken(string page, string action)
    {
        var form = Assert.Single(Forms().Matches(page), m => m.Groups["action"].Value == action);
        return Token(form.Groups["body"].Value);
    }

    private static string Token(string html)
    {
        var field = AntiforgeryField().Match(html);
        Assert.True(field.Success, "No antiforgery field in the response or form.");
        return WebUtility.HtmlDecode(field.Groups["value"].Value);
    }

    [GeneratedRegex("<form[^>]*action=\"(?<action>[^\"]+)\"[^>]*>(?<body>.*?)</form>", RegexOptions.Singleline)]
    private static partial Regex Forms();

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<value>[^\"]+)\"")]
    private static partial Regex AntiforgeryField();

    private static async Task<TestBrowser> SignInAsync(WebApplicationFactory<Program> factory, FakeGoogle google)
    {
        var browser = CreateBrowser(factory);
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        return browser;
    }

    private static TestBrowser CreateBrowser(WebApplicationFactory<Program> factory) =>
        new(factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri("https://localhost"),
        }));

    private static WebApplicationFactory<Program> CreateFactory(
        string db, FakeGoogle google, CountingCommandInterceptor? sql = null, OtlpTestReceiver? otlp = null, CollectingLoggerProvider? logs = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:JobRadar", db);
            var settings = PrivateDataTestSettings.Open();
            settings["ConnectionStrings:JobRadar"] = db;
            settings[TelemetryTestSettings.OtlpEndpoint] = otlp?.BaseUrl ?? string.Empty;
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings)));
            builder.ConfigureLogging(logging =>
            {
                logging.SetMinimumLevel(LogLevel.Information);
                if (logs is not null)
                {
                    logging.AddProvider(logs);
                }
            });
            builder.ConfigureTestServices(services =>
            {
                google.AttachTo(services);
                if (sql is not null)
                {
                    services.ConfigureDbContext<OfferDbContext>(options => options.AddInterceptors(sql));
                }
            });
        });
}
