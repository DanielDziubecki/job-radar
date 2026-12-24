using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobRadar.Api.Tests.Filters;

/// <summary>#292: the owner's /filters page lists, renames and removes saved filters.</summary>
[Collection(HostTestsGroup.Name)]
[Trait("Category", "Integration")]
public sealed partial class FiltersPageTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string RemoteSentence = "tylko zdalnie, B2B od 100 zł/h";
    private const string UnusedSentence = "Warszawa hybrydowo, umowa o pracę";

    private const string RemoteCriteria = """
        {"criteria":[{"id":"c1","kind":"WorkMode","description":"Remote only"},{"id":"c2","kind":"Contract","description":"B2B contract"}]}
        """;

    private const string UnusedCriteria = """{"criteria":[{"id":"c1","kind":"Location","description":"Warsaw, hybrid"}]}""";

    [Fact]
    public async Task TheOwnerSeesEachFilterWithItsSentenceCriteriaAndTheSourcesThatUseIt()
    {
        var db = await EnglishDatabaseAsync();
        var remote = await SeedFilterAsync(db, "Fictional remote B2B", RemoteSentence, RemoteCriteria);
        var unused = await SeedFilterAsync(db, "Fictional unused", UnusedSentence, UnusedCriteria);
        await SeedSourceAsync(db, "Fictional JJIT", remote);
        await SeedSourceAsync(db, "Fictional NFJ", remote);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);

        using var response = await browser.GetAsync("/filters");
        var page = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var entries = FilterEntries().Matches(page).Select(m => WebUtility.HtmlDecode(m.Value)).ToList();
        Assert.Equal(2, entries.Count);
        var used = Assert.Single(entries, e => e.Contains(">Fictional remote B2B</h3>", StringComparison.Ordinal));
        foreach (var text in new[] { RemoteSentence, "Remote only", "B2B contract", "<li>Fictional JJIT</li>", "<li>Fictional NFJ</li>", "2 sources" })
        {
            Assert.Contains(text, used, StringComparison.Ordinal);
        }

        var lonely = Assert.Single(entries, e => e.Contains(">Fictional unused</h3>", StringComparison.Ordinal));
        Assert.Contains(UnusedSentence, lonely, StringComparison.Ordinal);
        Assert.Contains("Warsaw, hybrid", lonely, StringComparison.Ordinal);
        Assert.Contains("No source uses this filter.", lonely, StringComparison.Ordinal);
        Assert.DoesNotContain("Fictional JJIT", lonely, StringComparison.Ordinal);
        foreach (var (entry, id) in new[] { (used, remote), (lonely, unused) })
        {
            Assert.Contains($"href=\"/filters?rename={id}#rename\"", entry, StringComparison.Ordinal);
            var form = Assert.Single(Forms().Matches(entry), m => m.Groups["action"].Value == "/filters?handler=Delete");
            Assert.Contains($"name=\"Id\" value=\"{id}\"", form.Groups["body"].Value, StringComparison.Ordinal);
            Assert.NotEmpty(Token(form.Groups["body"].Value));
        }
    }

    [Fact]
    public async Task WithNoSavedFiltersThePageSaysFiltersAreMadeOnSourcesAndLinksThere()
    {
        var db = await EnglishDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);

        using var response = await browser.GetAsync("/filters");
        var main = MainContent(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("No saved filters yet.", main, StringComparison.Ordinal);
        Assert.Contains("A filter is made on Sources", main, StringComparison.Ordinal);
        Assert.Contains("<a class=\"btn btn-primary\" href=\"/sources\">", main, StringComparison.Ordinal);
        Assert.Empty(FilterEntries().Matches(main));
    }

    [Theory]
    [InlineData("en", "Filters", "Sources")]
    [InlineData("pl", "Filtry", "Źródła")]
    public async Task TheTopNavLinksToFiltersRightAfterSourcesMarkedAsTheCurrentPage(string language, string label, string sources)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, language);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);

        using var filters = await browser.GetAsync("/filters");
        using var other = await browser.GetAsync("/sources");
        var filtersPage = WebUtility.HtmlDecode(await filters.Content.ReadAsStringAsync());
        var otherPage = WebUtility.HtmlDecode(await other.Content.ReadAsStringAsync());

        Assert.Contains(
            $"<a href=\"/sources\">{sources}</a>\n          <a href=\"/filters\" aria-current=\"page\">{label}</a>\n          <a href=\"/ask\"",
            filtersPage.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains($"<a href=\"/filters\">{label}</a>", otherPage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARenameChangesOnlyTheFilterNameAndLeavesEverySourceThatUsesItExactlyAsItWas()
    {
        var db = await EnglishDatabaseAsync();
        var id = await SeedFilterAsync(db, "Fictional remote B2B", RemoteSentence, RemoteCriteria);
        var jjit = await SeedSourceAsync(db, "Fictional JJIT", id);
        var nfj = await SeedSourceAsync(db, "Fictional NFJ", id);
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var store = new OfferSourceStore(context);
            var sources = await store.ListAsync(default);
            var runAt = new DateTimeOffset(2026, 12, 20, 6, 0, 0, TimeSpan.Zero);
            await store.RecordFetchResultAsync(sources.Single(s => s.Id == jjit).ArchiveKey, new(runAt, OfferSourceFetchStatus.Succeeded, 12, null), default);
            await store.RecordFetchResultAsync(sources.Single(s => s.Id == nfj).ArchiveKey, new(runAt, OfferSourceFetchStatus.Failed, 0, "board_unreadable"), default);
            Assert.True(await store.RequestRunAsync(jjit, default));
        }

        var before = await SourceRowsAsync(db);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        using var form = await browser.GetAsync($"/filters?rename={id}");
        var formPage = await form.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, form.StatusCode);
        var rename = Assert.Single(Forms().Matches(formPage), m => m.Groups["action"].Value == "/filters?handler=Rename").Groups["body"].Value;
        Assert.Contains("value=\"Fictional remote B2B\"", rename, StringComparison.Ordinal);
        Assert.Contains($"maxlength=\"{SourceFilter.MaxNameLength}\"", rename, StringComparison.Ordinal);

        using var renamed = await browser.PostFormAsync("/filters?handler=Rename", RenameFields(Token(rename), id, "Fictional remote contracts"));
        var page = WebUtility.HtmlDecode(await renamed.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Contains("Name saved.", page, StringComparison.Ordinal);
        Assert.Contains(">Fictional remote contracts</h3>", page, StringComparison.Ordinal);
        var stored = Assert.Single(await FiltersAsync(db));
        Assert.Equal(("Fictional remote contracts", RemoteSentence), (stored.Filter.Name, stored.Filter.Sentence));
        Assert.Equal(SourceCriteria.FromJson(RemoteCriteria), SourceCriteria.FromJson(stored.Filter.Criteria));
        Assert.Equal([jjit, nfj], stored.Sources.Select(s => s.Id));
        var after = await SourceRowsAsync(db);
        Assert.Equal(Snapshot(before), Snapshot(after));
    }

    [Theory]
    [InlineData("   ", "Give the filter a name.")]
    [InlineData("overlong", "A name is at most 100 characters.")]
    public async Task ABlankOrOverlongNameIsRefusedNextToTheFieldAndTheStoredNameStays(string input, string message)
    {
        var db = await EnglishDatabaseAsync();
        var id = await SeedFilterAsync(db, "Fictional remote B2B", RemoteSentence, RemoteCriteria);
        var name = input == "overlong" ? "Fictional overlong " + new string('x', SourceFilter.MaxNameLength) : input;
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        var token = await RenameTokenAsync(browser, id);

        using var refused = await browser.PostFormAsync("/filters?handler=Rename", RenameFields(token, id, name));
        var page = WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Contains("Nothing was saved.", page, StringComparison.Ordinal);
        var rename = Assert.Single(Forms().Matches(page), m => m.Groups["action"].Value == "/filters?handler=Rename").Groups["body"].Value;
        Assert.Contains($"<p class=\"field-error\" id=\"name-error\">{message}</p>", rename, StringComparison.Ordinal);
        Assert.Contains("aria-invalid=\"true\"", rename, StringComparison.Ordinal);
        Assert.DoesNotContain("Fictional overlong", page, StringComparison.Ordinal);
        Assert.Equal("Fictional remote B2B", Assert.Single(await FiltersAsync(db)).Filter.Name);
    }

    [Fact]
    public async Task RemovingAFilterThatSourcesUseIsRefusedNamingThoseSourcesAndKeepsEveryRow()
    {
        var db = await EnglishDatabaseAsync();
        var id = await SeedFilterAsync(db, "Fictional remote B2B", RemoteSentence, RemoteCriteria);
        await SeedSourceAsync(db, "Fictional JJIT", id);
        await SeedSourceAsync(db, "Fictional NFJ", id);
        var before = await SourceRowsAsync(db);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        var token = await DeleteTokenAsync(browser);

        using var refused = await browser.PostFormAsync("/filters?handler=Delete", IdFields(token, id));
        var page = WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        var notice = Regex.Match(page, "<div class=\"notice notice-stop\" role=\"alert\">.*?</ul>", RegexOptions.Singleline).Value;
        Assert.Contains("Fictional remote B2B wasn't removed.", notice, StringComparison.Ordinal);
        Assert.Contains("<li>Fictional JJIT</li>", notice, StringComparison.Ordinal);
        Assert.Contains("<li>Fictional NFJ</li>", notice, StringComparison.Ordinal);
        var stored = Assert.Single(await FiltersAsync(db));
        Assert.Equal(("Fictional remote B2B", 2), (stored.Filter.Name, stored.Sources.Count));
        Assert.Equal(Snapshot(before), Snapshot(await SourceRowsAsync(db)));
    }

    [Fact]
    public async Task RemovingAnUnusedFilterDeletesOnlyItAndShowsARemovedNotice()
    {
        var db = await EnglishDatabaseAsync();
        var used = await SeedFilterAsync(db, "Fictional remote B2B", RemoteSentence, RemoteCriteria);
        var unused = await SeedFilterAsync(db, "Fictional unused", UnusedSentence, UnusedCriteria);
        await SeedSourceAsync(db, "Fictional JJIT", used);
        var before = await SourceRowsAsync(db);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        var token = await DeleteTokenAsync(browser);

        using var removed = await browser.PostFormAsync("/filters?handler=Delete", IdFields(token, unused));
        var page = WebUtility.HtmlDecode(await removed.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        Assert.Contains("Filter removed.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Fictional unused", page, StringComparison.Ordinal);
        var stored = Assert.Single(await FiltersAsync(db));
        Assert.Equal((used, "Fictional remote B2B"), (stored.Filter.Id, stored.Filter.Name));
        Assert.Equal(Snapshot(before), Snapshot(await SourceRowsAsync(db)));
    }

    [Fact]
    public async Task AnIdThatMatchesNoSavedFilterAnswersNotFoundOnEveryHandlerAndChangesNothing()
    {
        var db = await EnglishDatabaseAsync();
        var kept = await SeedFilterAsync(db, "Fictional remote B2B", RemoteSentence, RemoteCriteria);
        var gone = await SeedFilterAsync(db, "Fictional unused", UnusedSentence, UnusedCriteria);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        var token = await DeleteTokenAsync(browser);
        using var removed = await browser.PostFormAsync("/filters?handler=Delete", IdFields(token, gone));
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);

        using var staleForm = await browser.GetAsync($"/filters?rename={gone}");
        using var staleRename = await browser.PostFormAsync("/filters?handler=Rename", RenameFields(token, gone, "Fictional revived"));
        using var staleInvalidRename = await browser.PostFormAsync("/filters?handler=Rename", RenameFields(token, gone, ""));
        using var staleDelete = await browser.PostFormAsync("/filters?handler=Delete", IdFields(token, gone));

        foreach (var response in new[] { staleForm, staleRename, staleInvalidRename, staleDelete })
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        var stored = Assert.Single(await FiltersAsync(db));
        Assert.Equal((kept, "Fictional remote B2B"), (stored.Filter.Id, stored.Filter.Name));
    }

    [Fact]
    public async Task EveryHandlerLogsOnlyIdsLengthsCountsAndCodesNeverTheNameOrSentence()
    {
        var db = await EnglishDatabaseAsync();
        var canary = TelemetryCanary.Create();
        var used = await SeedFilterAsync(db, "Fictional " + canary.Value, "remote " + canary.Value, RemoteCriteria);
        var unused = await SeedFilterAsync(db, "Fictional unused " + canary.Value, "hybrid " + canary.Value, UnusedCriteria);
        await SeedSourceAsync(db, "Fictional JJIT", used);
        var newName = "Fictional renamed " + canary.Value;
        var overlong = canary.Value + new string('x', SourceFilter.MaxNameLength);
        var logs = new CollectingLoggerProvider();
        await using var otlp = new OtlpTestReceiver();
        await using var google = new FakeGoogle();
        using var output = new CapturedConsole();
        await using (var factory = CreateFactory(db, google, otlp: otlp, logs: logs))
        {
            var browser = await SignInAsync(factory, google);
            var token = await RenameTokenAsync(browser, used);
            using var accepted = await browser.PostFormAsync("/filters?handler=Rename", RenameFields(token, used, newName));
            using var rejected = await browser.PostFormAsync("/filters?handler=Rename", RenameFields(token, used, overlong));
            using var refused = await browser.PostFormAsync("/filters?handler=Delete", IdFields(token, used));
            using var removed = await browser.PostFormAsync("/filters?handler=Delete", IdFields(token, unused));
            foreach (var response in new[] { accepted, rejected, refused, removed })
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
        }

        Assert.Equal(["Id", "NameLength"], Keys(Assert.Single(logs.Entries, e => e.Message.StartsWith("filter renamed:", StringComparison.Ordinal))));
        var rejection = Assert.Single(logs.Entries, e => e.Message.StartsWith("filter rename rejected:", StringComparison.Ordinal));
        Assert.Equal(["Id", "NameLength", "Reason"], Keys(rejection));
        Assert.Contains(rejection.State, p => p.Key == "Reason" && (string?)p.Value == "name_too_long");
        var refusal = Assert.Single(logs.Entries, e => e.Message.StartsWith("filter remove refused:", StringComparison.Ordinal));
        Assert.Equal(["Id", "SourceCount"], Keys(refusal));
        Assert.Contains(refusal.State, p => p.Key == "SourceCount" && p.Value is 1);
        Assert.Equal(["Id"], Keys(Assert.Single(logs.Entries, e => e.Message.StartsWith("filter removed:", StringComparison.Ordinal))));
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains(canary.Value, StringComparison.Ordinal)
            || e.State.Any(p => p.Value?.ToString()?.Contains(canary.Value, StringComparison.Ordinal) == true));
        Assert.True(await otlp.WaitUntilAsync(r => Otlp.DetailedLogs(r.Where(x => x.Path == "/v1/logs")).Any(l => l.Body.StartsWith("filter removed:", StringComparison.Ordinal))));
        canary.AssertAbsentFrom(otlp);
        canary.AssertAbsentFrom(output);
    }

    [Fact]
    public async Task SignedOutAndNonOwnerVisitorsAreSentToSignInWithoutFilterQueries()
    {
        var db = await EnglishDatabaseAsync();
        var id = await SeedFilterAsync(db, "Fictional remote B2B", RemoteSentence, RemoteCriteria);
        await SeedSourceAsync(db, "Fictional JJIT", id);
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
            using var get = await browser.GetAsync("/filters");
            using var form = await browser.GetAsync($"/filters?rename={id}");
            using var rename = await browser.PostFormAsync("/filters?handler=Rename", RenameFields("", id, "Fictional unauthorized"));
            using var remove = await browser.PostFormAsync("/filters?handler=Delete", IdFields("", id));
            foreach (var response in new[] { get, form, rename, remove })
            {
                Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
                Assert.Equal("/signin?ReturnUrl=%2Ffilters", response.Headers.Location?.OriginalString);
                var body = await response.Content.ReadAsStringAsync();
                Assert.DoesNotContain("Fictional remote B2B", body, StringComparison.Ordinal);
                Assert.DoesNotContain("Fictional JJIT", body, StringComparison.Ordinal);
            }
        }

        Assert.Equal(0, sql.Count);
        Assert.Equal("Fictional remote B2B", Assert.Single(await FiltersAsync(db)).Filter.Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnerPostsWithoutAValidAntiforgeryTokenLeaveFiltersAndSourcesUnchanged(bool sendInvalidToken)
    {
        var db = await EnglishDatabaseAsync();
        var id = await SeedFilterAsync(db, "Fictional unused", UnusedSentence, UnusedCriteria);
        var used = await SeedFilterAsync(db, "Fictional remote B2B", RemoteSentence, RemoteCriteria);
        await SeedSourceAsync(db, "Fictional JJIT", used);
        var before = await SourceRowsAsync(db);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);
        var token = await DeleteTokenAsync(browser) + "-invalid";
        var renameFields = RenameFields(token, id, "Fictional unauthorized");
        var deleteFields = IdFields(token, id);
        if (!sendInvalidToken)
        {
            renameFields.RemoveAt(0);
            deleteFields.RemoveAt(0);
        }

        using var rename = await browser.PostFormAsync("/filters?handler=Rename", renameFields);
        using var delete = await browser.PostFormAsync("/filters?handler=Delete", deleteFields);

        Assert.Equal(HttpStatusCode.BadRequest, rename.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, delete.StatusCode);
        Assert.Equal(["Fictional unused", "Fictional remote B2B"], (await FiltersAsync(db)).Select(f => f.Filter.Name));
        Assert.Equal(Snapshot(before), Snapshot(await SourceRowsAsync(db)));
    }

    [Fact]
    public async Task EveryHandlerReturns503BeforeTheSavedFiltersMigrationWithoutQueryingFilters()
    {
        var db = await postgres.CreateDatabaseMigratedToAsync("AddAppSettings");
        var sql = new CountingCommandInterceptor();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, sql);
        var browser = await SignInAsync(factory, google);
        using var otherPage = await browser.GetAsync("/digests/latest");
        var token = Token(await otherPage.Content.ReadAsStringAsync());
        var before = sql.Count;

        using var list = await browser.GetAsync("/filters");
        using var form = await browser.GetAsync("/filters?rename=1");
        using var rename = await browser.PostFormAsync("/filters?handler=Rename", RenameFields(token, 1, "Fictional name"));
        using var delete = await browser.PostFormAsync("/filters?handler=Delete", IdFields(token, 1));

        foreach (var response in new[] { list, form, rename, delete })
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }

        Assert.Equal(before, sql.Count);
    }

    [Fact]
    public async Task ThePageIsInPolishByDefaultAndInEnglishAfterSwitchingTheLanguage()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedFilterAsync(db, "Fictional unused", UnusedSentence, UnusedCriteria);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = await SignInAsync(factory, google);

        using var polish = await browser.GetAsync("/filters");
        var polishPage = WebUtility.HtmlDecode(await polish.Content.ReadAsStringAsync());
        Assert.Contains("Jedno zdanie, <em>wiele źródeł.</em>", polishPage, StringComparison.Ordinal);
        Assert.Contains("Żadne źródło nie używa tego filtra.", polishPage, StringComparison.Ordinal);
        Assert.Contains(">Zmień nazwę</a>", polishPage, StringComparison.Ordinal);
        Assert.DoesNotContain("No source uses this filter.", polishPage, StringComparison.Ordinal);

        using var switched = await browser.PostFormAsync("/language",
            [new("__RequestVerificationToken", Token(polishPage)), new("language", "en"), new("returnUrl", "/filters")]);
        Assert.Equal(HttpStatusCode.SeeOther, switched.StatusCode);
        using var english = await browser.GetAsync("/filters");
        var englishPage = WebUtility.HtmlDecode(await english.Content.ReadAsStringAsync());

        Assert.Contains("One sentence, <em>many sources.</em>", englishPage, StringComparison.Ordinal);
        Assert.Contains("No source uses this filter.", englishPage, StringComparison.Ordinal);
        Assert.Contains(">Rename</a>", englishPage, StringComparison.Ordinal);
        Assert.DoesNotContain("Żadne źródło nie używa tego filtra.", englishPage, StringComparison.Ordinal);
    }

    /// <summary>A migrated database whose stored language is English, so /filters shows its English texts.</summary>
    private async Task<string> EnglishDatabaseAsync()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SourceFilterAllowanceSeeds.SeedApprovalAsync(db, SourceFilterAllowanceSeeds.Ample);
        return db;
    }

    private static async Task<long> SeedFilterAsync(string db, string name, string sentence, string criteria)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        return (await new SourceFilterStore(context).AddAsync(name, sentence, criteria, default)).Id;
    }

    /// <summary>A synthetic read plan for a seeded Board source.</summary>
    private const string SeedBoardPlan = """{"method":"JsonApi","boardHost":"board.example.test","listingUrlTemplate":"https://board.example.test/api?page={page}","paging":{"start":1,"step":1,"maxPages":1},"items":{"itemsPath":"$.data","idPath":"$.id","urlPath":"$.url"},"searchOptions":[]}""";

    /// <summary>
    /// A source with its own filter and criteria copy, pointed at the saved filter <paramref name="filterId"/>. A Board
    /// source gets <paramref name="readPlan"/> (a synthetic one when null).
    /// </summary>
    private static async Task<long> SeedSourceAsync(string db, string name, long filterId, string kind = OfferSource.JustJoinItKind, string? readPlan = null)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        var url = kind switch
        {
            OfferSource.NoFluffJobsKind => "https://nofluffjobs.example.test/api/posting",
            OfferSource.JustJoinItKind => "https://justjoin.example.test/api/offers/search",
            OfferSource.BoardKind => "https://board.example.test/",
            _ => "https://feed.example.test/rss",
        };
        var plan = kind == OfferSource.BoardKind ? readPlan ?? SeedBoardPlan : null;
        var source = await new OfferSourceStore(context).AddAsync(name, kind, url, RemoteSentence, RemoteCriteria, plan, true, default);
        await context.Database.ExecuteSqlInterpolatedAsync($"UPDATE offer_sources SET filter_id = {filterId} WHERE id = {source.Id}");
        return source.Id;
    }

    private static async Task<IReadOnlyList<SourceFilterListing>> FiltersAsync(string db)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        return await new SourceFilterStore(context).ListAsync(default);
    }

    private static async Task<IReadOnlyList<OfferSource>> SourceRowsAsync(string db)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        return await new OfferSourceStore(context).ListAsync(default);
    }

    private static List<string> Snapshot(IEnumerable<OfferSource> sources) =>
        [.. sources.Select(s => string.Join('|',
            s.Id, s.DisplayName, s.ArchiveKey, s.Filter, s.Criteria, s.FilterId, s.LastRunAt?.ToString("O", CultureInfo.InvariantCulture), s.LastStatus,
            s.OffersRead, s.FailureReason, s.RunRequestedAt?.ToString("O", CultureInfo.InvariantCulture), s.UpdatedAt.ToString("O", CultureInfo.InvariantCulture)))];

    private static List<string> Keys(CapturedLogEntry entry) =>
        [.. entry.State.Where(p => p.Key != "{OriginalFormat}").Select(p => p.Key).Order(StringComparer.Ordinal)];

    private static List<KeyValuePair<string, string>> RenameFields(string token, long id, string name) =>
        [new("__RequestVerificationToken", token), new("Id", id.ToString(CultureInfo.InvariantCulture)), new("Name", name)];

    private static List<KeyValuePair<string, string>> IdFields(string token, long id) =>
        [new("__RequestVerificationToken", token), new("Id", id.ToString(CultureInfo.InvariantCulture))];

    private static async Task<string> RenameTokenAsync(TestBrowser browser, long id)
    {
        using var response = await browser.GetAsync($"/filters?rename={id}");
        var form = Assert.Single(Forms().Matches(await response.Content.ReadAsStringAsync()), m => m.Groups["action"].Value == "/filters?handler=Rename");
        return Token(form.Groups["body"].Value);
    }

    private static async Task<string> DeleteTokenAsync(TestBrowser browser)
    {
        using var response = await browser.GetAsync("/filters");
        var form = Forms().Matches(await response.Content.ReadAsStringAsync()).First(m => m.Groups["action"].Value == "/filters?handler=Delete");
        return Token(form.Groups["body"].Value);
    }

    private static string MainContent(string page)
    {
        var start = page.IndexOf("<main", StringComparison.Ordinal);
        var end = page.IndexOf("</main>", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "the page has no <main>");
        return page[start..end];
    }

    private static string Token(string html)
    {
        var field = AntiforgeryField().Match(html);
        Assert.True(field.Success, "No antiforgery field in the response or form.");
        return WebUtility.HtmlDecode(field.Groups["value"].Value);
    }

    [GeneratedRegex("<li class=\"filter[ \"].*?</li>\\s*(?=<li class=\"filter[ \"]|</ul>\\s*</section>)", RegexOptions.Singleline)]
    private static partial Regex FilterEntries();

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
        string db, FakeGoogle google, CountingCommandInterceptor? sql = null, OtlpTestReceiver? otlp = null, CollectingLoggerProvider? logs = null,
        ScriptedChatClient? model = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:JobRadar", db);
            var settings = PrivateDataTestSettings.Open();
            settings["ConnectionStrings:JobRadar"] = db;
            settings[TelemetryTestSettings.OtlpEndpoint] = otlp?.BaseUrl ?? string.Empty;
            settings[CostApprovals.RailwayEnvironmentSetting] = SourceFilterAllowanceSeeds.Environment;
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

                if (model is not null)
                {
                    services.AddKeyedSingleton<IChatClient>(LlmSteps.SourceFilter, model);
                }
            });
        });
}
