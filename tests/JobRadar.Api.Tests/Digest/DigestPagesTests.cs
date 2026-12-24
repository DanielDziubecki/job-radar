using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Cv;
using JobRadar.Core.Digest;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Profile;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace JobRadar.Api.Tests.Digest;

/// <summary>
/// The owner's digest pages (/, /digests/latest, /digests, /digests/{id}) through the app's real routes against
/// Postgres: owner sign-in, the snapshot shown as published, pre-snapshot items, the private-data guard, and inert
/// rendering of hostile values.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed partial class DigestPagesTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string SignOutForm = "<form method=\"post\" action=\"/signout\">";
    private const string LockedNotice = "Reason and gaps hidden while private data is locked.";
    private const string LockedBanner = "Reasons and gaps are hidden here.";
    private const string NothingPublished = "No digest has been published yet.";
    private const string EmptyDigest = "No new offers match your profile today.";
    private const string Version = "1111111111111111111111111111111111111111111111111111111111111111";

    // ---- AC9: home redirects, latest, archive and details show the digests in order ----------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheOwnerIsSentFromHomeToTheLatestDigestAndCanOpenTheArchiveAndAnEarlierDigest()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var a = await SeedOfferAsync(db, "older-a");
        var b = await SeedOfferAsync(db, "older-b");
        var c = await SeedOfferAsync(db, "newer-c");
        // 23:30 UTC on 18 December is 00:30 on Saturday 19 December in Europe/Warsaw.
        var older = await SeedDigestAsync(db, new DateTimeOffset(2026, 12, 17, 5, 41, 0, TimeSpan.Zero),
            (a.Id, 90, new DigestItemSnapshot(a.Title, "Acme Synthetic", a.Url,
                [new DigestSalarySnapshot("B2B", 180.125m, 220m, "PLN", SalaryPeriod.Hour), new DigestSalarySnapshot("UoP", 15000m, null, "EUR", SalaryPeriod.Month)],
                "Strong fit for retrieval work.", ["LangGraph", "Python"])),
            (b.Id, 70, new DigestItemSnapshot(b.Title, null, b.Url, [], "Partial fit.", [])));
        var newer = await SeedDigestAsync(db, new DateTimeOffset(2026, 12, 18, 23, 30, 0, TimeSpan.Zero),
            (c.Id, 80, new DigestItemSnapshot(c.Title, "Contoso Synthetic", c.Url, [], "Newest fit.", ["Rust"])));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var home = await browser.GetAsync("/");
        using var latest = await browser.GetAsync("/digests/latest");
        using var archive = await browser.GetAsync("/digests");
        using var details = await browser.GetAsync($"/digests/{older}");
        var latestPage = await latest.Content.ReadAsStringAsync();
        var archivePage = await archive.Content.ReadAsStringAsync();
        var detailsPage = await details.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Redirect, home.StatusCode);
        Assert.Equal("/digests/latest", home.Headers.Location?.OriginalString);
        Assert.Equal("no-store", home.Headers.CacheControl?.ToString());
        foreach (var (response, page) in new[] { (latest, latestPage), (archive, archivePage), (details, detailsPage) })
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            Assert.Contains(SignOutForm, page, StringComparison.Ordinal);
            Assert.False(string.IsNullOrEmpty(AntiforgeryToken(page)));
        }

        Assert.Equal([c.Title], Titles(latestPage));
        Assert.Contains("Saturday, <em>19 December</em>", latestPage, StringComparison.Ordinal);
        Assert.Contains("Times in Europe/Warsaw", latestPage, StringComparison.Ordinal);
        Assert.Equal(
            [($"/digests/{newer}", "Sat, 19 Dec 2026", "1 offer"), ($"/digests/{older}", "Thu, 17 Dec 2026", "2 offers")],
            ArchiveRows(archivePage));
        Assert.Equal(
            [
                new Shown(a.Title, "Acme Synthetic", "B2B 180.125–220 PLN/hour; UoP 15000+ EUR/month", a.Url, a.Url, "Strong fit for retrieval work.", "Missing: LangGraph, Python"),
                new Shown(b.Title, "Company not given", "Salary not given", b.Url, b.Url, "Partial fit.", "Missing: nothing"),
            ],
            Items(detailsPage));
    }

    // ---- #230: the digest pages in Polish ------------------------------------------------------------------------

    /// <summary>English own texts of the digest pages that must not appear once the owner chose Polish.</summary>
    private static readonly string[] EnglishDigestTexts =
    [
        "Latest digest", "Published", "ranked by fit", "Times in", "Your rating", "Good fit", "Not for me", "Not rated yet",
        "Rated ", "to change", "Earlier digests", "All digests", "Prepare application", ">Apply<", ">Why<", ">Gaps<", "Missing:",
        "not given", "not recorded", "current offer data", "This digest", "About this digest", "Rate this offer", ">Date<",
        ">Offers<", "Private data", "Reason and gaps", "Reasons and gaps", "Quiet morning", "No new offers", "Archive",
        "Every morning", "Each digest keeps", " offer", "Download", " version", "A CV must be uploaded", "Upload your CV",
        "What to expect", "None yet", "No digest has been published", "The radar is on", "Generating", "Ready", "Failed",
    ];

    /// <summary>
    /// No English own text inside the page's main content (or in a card), nor in its title. The layout's inline
    /// stylesheet, whose comments are English, is outside main and not checked.
    /// </summary>
    private static void AssertNoEnglishDigestText(string html)
    {
        var start = html.IndexOf("<main", StringComparison.Ordinal);
        var main = start < 0 ? html : html[start..html.IndexOf("</main>", start, StringComparison.Ordinal)];
        var title = Regex.Match(html, "<title>(?<t>[^<]*)</title>").Groups["t"].Value;
        Assert.All(EnglishDigestTexts, english => Assert.DoesNotContain(english, main + "\n" + title, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishTheLatestDigestArchiveAndDetailsShowPolishTextsDatesAndPluralsWithStoredOfferDataUnchanged()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var a = await SeedOfferAsync(db, "older-a");
        var b = await SeedOfferAsync(db, "older-b");
        var c = await SeedOfferAsync(db, "newer-c");
        var older = await SeedDigestAsync(db, new DateTimeOffset(2026, 12, 17, 5, 41, 0, TimeSpan.Zero),
            (a.Id, 90, new DigestItemSnapshot(a.Title, "Acme Synthetic", a.Url,
                [new DigestSalarySnapshot("B2B", 180.125m, 220m, "PLN", SalaryPeriod.Hour), new DigestSalarySnapshot("UoP", 15000m, null, "EUR", SalaryPeriod.Month)],
                "Strong fit for retrieval work.", ["LangGraph", "Python"])),
            (b.Id, 70, new DigestItemSnapshot(b.Title, null, b.Url, [], "Partial fit.", [])));
        // 23:30 UTC on 18 December is 00:30 on Saturday 19 December in Europe/Warsaw.
        var newer = await SeedDigestAsync(db, new DateTimeOffset(2026, 12, 18, 23, 30, 0, TimeSpan.Zero),
            (c.Id, 80, new DigestItemSnapshot(c.Title, "Contoso Synthetic", c.Url, [], "Newest fit.", ["Rust"])));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, language: "pl");
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var latest = await browser.GetAsync("/digests/latest");
        using var archive = await browser.GetAsync("/digests");
        using var details = await browser.GetAsync($"/digests/{older}");
        var latestPage = WebUtility.HtmlDecode(await latest.Content.ReadAsStringAsync());
        var archivePage = WebUtility.HtmlDecode(await archive.Content.ReadAsStringAsync());
        var detailsPage = WebUtility.HtmlDecode(await details.Content.ReadAsStringAsync());

        Assert.All([latest, archive, details], r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Contains("<title>Najnowszy przegląd · Job Radar</title>", latestPage, StringComparison.Ordinal);
        Assert.Contains("Najnowszy przegląd · Opublikowano 00:30</p>", latestPage, StringComparison.Ordinal);
        Assert.Contains("<h1>sobota, <em>19 grudnia</em></h1>", latestPage, StringComparison.Ordinal);
        Assert.Contains("<li><strong>1</strong> oferta, według dopasowania</li>", latestPage, StringComparison.Ordinal);
        Assert.Contains($"<li>Przegląd #{newer}</li>", latestPage, StringComparison.Ordinal);
        Assert.Contains("<li>Godziny w strefie Europe/Warsaw</li>", latestPage, StringComparison.Ordinal);
        Assert.Contains("<dt>Data</dt><dd>19 gru 2026</dd>", latestPage, StringComparison.Ordinal);
        Assert.Contains("<dt>Opublikowano</dt><dd>00:30</dd>", latestPage, StringComparison.Ordinal);
        Assert.Contains("<dt>Oferty</dt><dd>1</dd>", latestPage, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"O tym przeglądzie\"", latestPage, StringComparison.Ordinal);
        Assert.Contains(">Ten przegląd</span>", latestPage, StringComparison.Ordinal);
        Assert.Contains(">Wcześniejsze przeglądy</a>", latestPage, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Oceń tę ofertę\"", latestPage, StringComparison.Ordinal);
        Assert.Contains(">Twoja ocena</span>", latestPage, StringComparison.Ordinal);
        Assert.Contains("👍</span> Pasuje", latestPage, StringComparison.Ordinal);
        Assert.Contains("👎</span> Nie dla mnie", latestPage, StringComparison.Ordinal);
        Assert.Contains("<span class=\"rate-state\">Jeszcze nie oceniono</span>", latestPage, StringComparison.Ordinal);
        Assert.Contains(">Aplikacja</span>", latestPage, StringComparison.Ordinal);
        Assert.Contains("Przygotuj aplikację<span", latestPage, StringComparison.Ordinal);

        Assert.Contains("<title>Wszystkie przeglądy · Job Radar</title>", archivePage, StringComparison.Ordinal);
        Assert.Contains("Archiwum · 2 przeglądy</p>", archivePage, StringComparison.Ordinal);
        Assert.Contains("<h1>Każdy poranek, <em>w archiwum.</em></h1>", archivePage, StringComparison.Ordinal);
        Assert.Contains(">najnowszy</span>", archivePage, StringComparison.Ordinal);
        Assert.Equal(
            [($"/digests/{newer}", "sob., 19 gru 2026", "1 oferta"), ($"/digests/{older}", "czw., 17 gru 2026", "2 oferty")],
            ArchiveRows(archivePage));

        Assert.Contains("<title>Przegląd · Job Radar</title>", detailsPage, StringComparison.Ordinal);
        Assert.Contains(">← Wszystkie przeglądy</a>", detailsPage, StringComparison.Ordinal);
        Assert.Contains($"Przegląd #{older} · 2 oferty</p>", detailsPage, StringComparison.Ordinal);
        Assert.Contains("<h1>czwartek, <em>17 grudnia</em></h1>", detailsPage, StringComparison.Ordinal);
        Assert.Contains("<li>Opublikowano 06:41</li>", detailsPage, StringComparison.Ordinal);
        Assert.Contains(">Najnowszy przegląd</a>", detailsPage, StringComparison.Ordinal);
        Assert.Equal(
            [
                new Shown(a.Title, "Acme Synthetic", "B2B 180.125–220 PLN/godz.; UoP 15000+ EUR/mies.", a.Url, a.Url, "Strong fit for retrieval work.", "Brakuje: LangGraph, Python"),
                new Shown(b.Title, "Nie podano firmy", "Nie podano wynagrodzenia", b.Url, b.Url, "Partial fit.", "Brakuje: niczego"),
            ],
            Items(detailsPage));
        Assert.Contains("<span class=\"company not-given\">Nie podano firmy</span>", detailsPage, StringComparison.Ordinal);
        Assert.Contains("<span class=\"salary not-given\">Nie podano wynagrodzenia</span>", detailsPage, StringComparison.Ordinal);
        Assert.Contains("<span class=\"company\">Acme Synthetic</span>", detailsPage, StringComparison.Ordinal);
        foreach (var page in new[] { latestPage, archivePage, detailsPage })
        {
            AssertNoEnglishDigestText(page);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishTheArchiveRowsAndTheDigestEyebrowUseEveryPolishPluralForm()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        // The archive shows each digest's stored offer count, so rows with that count are enough here.
        var counts = new[] { 22, 12, 5, 2, 1, 0 };
        var ids = new List<long>();
        await using (var connection = new NpgsqlConnection(db))
        {
            await connection.OpenAsync();
            for (var i = 0; i < counts.Length; i++)
            {
                await using var insert = new NpgsqlCommand("INSERT INTO digests (composed_at, profile_version, offer_count) VALUES (@at, @version, @count) RETURNING id;", connection);
                insert.Parameters.AddWithValue("at", new DateTimeOffset(2026, 12, 14 + i, 5, 0, 0, TimeSpan.Zero));
                insert.Parameters.AddWithValue("version", Version);
                insert.Parameters.AddWithValue("count", counts[i]);
                ids.Add(Assert.IsType<long>(await insert.ExecuteScalarAsync()));
            }
        }

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, language: "pl");
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var archive = await browser.GetAsync("/digests");
        using var empty = await browser.GetAsync($"/digests/{ids[^1]}");
        var archivePage = WebUtility.HtmlDecode(await archive.Content.ReadAsStringAsync());
        var emptyPage = WebUtility.HtmlDecode(await empty.Content.ReadAsStringAsync());

        Assert.Equal(
            [
                ($"/digests/{ids[5]}", "sob., 19 gru 2026", "brak ofert"),
                ($"/digests/{ids[4]}", "pt., 18 gru 2026", "1 oferta"),
                ($"/digests/{ids[3]}", "czw., 17 gru 2026", "2 oferty"),
                ($"/digests/{ids[2]}", "śr., 16 gru 2026", "5 ofert"),
                ($"/digests/{ids[1]}", "wt., 15 gru 2026", "12 ofert"),
                ($"/digests/{ids[0]}", "pon., 14 gru 2026", "22 oferty"),
            ],
            ArchiveRows(archivePage));
        Assert.Contains("Archiwum · 6 przeglądów</p>", archivePage, StringComparison.Ordinal);
        Assert.Contains($"Przegląd #{ids[^1]} · brak ofert</p>", emptyPage, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishTheCvHistoryShowsPolishStatusesCountAndDatesWithInvariantMachineValuesAndAVoteStoresTheSameRow()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedOfferAsync(db, "with-history");
        var other = await SeedOfferAsync(db, "without-history");
        var digest = await SeedCvDigestAsync(db, CvDate(17, 5, 0), offer, other);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, language: "pl");
        var ready = await SeedVersionAsync(db, offer.Id, "Ready", CvDate(20, 20, 3), "Fictional result");
        await SeedVersionAsync(db, offer.Id, "Failed", CvDate(19, 7, 47), null);
        await SeedVersionAsync(db, offer.Id, "Generating", CvDate(20, 23, 12), null);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var response = await browser.GetAsync($"/digests/{digest}");
        var page = await response.Content.ReadAsStringAsync();
        var card = WebUtility.HtmlDecode(Card(page, offer.Title));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            [("pon., 21 gru 2026", "00:12", "Generowanie"), ("niedz., 20 gru 2026", "21:03", "Gotowe"), ("sob., 19 gru 2026", "08:47", "Nieudane")],
            CvVersions(card));
        Assert.Equal([("Generowanie", null), ("Gotowe", DownloadPath(offer.Id, ready)), ("Nieudane", null)], CvRowLinks(card));
        Assert.Contains("<span class=\"cv-count\">3 wersje</span>", card, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Wersje CV, od najnowszej\"", card, StringComparison.Ordinal);
        Assert.Contains("Pobierz <span class=\"cv-format\">PDF</span><span class=\"visually-hidden\">, wersja CV z niedz., 20 gru 2026, 21:03</span>", card, StringComparison.Ordinal);
        Assert.Contains("datetime=\"2026-12-21T00:12:00+01:00\"", card, StringComparison.Ordinal);
        Assert.Contains("datetime=\"2026-12-20T21:03:00+01:00\"", card, StringComparison.Ordinal);
        foreach (var status in new[] { "status-generating", "status-ready", "status-failed" })
        {
            Assert.Contains($"class=\"status {status}\"", card, StringComparison.Ordinal);
        }

        AssertNoEnglishDigestText(card);

        using var vote = await RateCvCardAsync(browser, other, page, "down");
        Assert.Equal(HttpStatusCode.SeeOther, vote.StatusCode);
        Assert.Equal($"/digests/{digest}#o2", vote.Headers.Location?.OriginalString);
        using var reload = await browser.GetAsync($"/digests/{digest}");
        var rated = WebUtility.HtmlDecode(Card(await reload.Content.ReadAsStringAsync(), other.Title));
        Assert.Contains("value=\"down\" aria-pressed=\"true\"", rated, StringComparison.Ordinal);
        Assert.Contains("<span class=\"rate-state\">Oceniono <strong>👎</strong> · dotknij 👍, aby zmienić</span>", rated, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishAnUpVotedCardWithoutVersionsOrACurrentCvShowsThePolishUploadNoticeLinkingToCv()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var up = await SeedOfferAsync(db, "up-vote");
        var digest = await SeedCvDigestAsync(db, CvDate(17, 5, 0), up);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, language: "pl");
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        using var initial = await browser.GetAsync($"/digests/{digest}");
        using var upVote = await RateCvCardAsync(browser, up, await initial.Content.ReadAsStringAsync(), "up");
        Assert.Equal(HttpStatusCode.SeeOther, upVote.StatusCode);

        using var response = await browser.GetAsync($"/digests/{digest}");
        var card = WebUtility.HtmlDecode(Card(await response.Content.ReadAsStringAsync(), up.Title));

        Assert.Contains("<strong>Najpierw trzeba przesłać CV.</strong> Dla tego 👍 nic nie zostało dopasowane.", card, StringComparison.Ordinal);
        Assert.Contains("<a href=\"/cv\">Prześlij swoje CV →</a>", card, StringComparison.Ordinal);
        Assert.Contains("<span class=\"rate-state\">Oceniono <strong>👍</strong> · dotknij 👎, aby zmienić</span>", card, StringComparison.Ordinal);
        AssertNoEnglishDigestText(card);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishWithTheGuardClosedTheLockedBannerNoticeAndRailRowArePolishAndReasonAndGapsStayHidden()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var canary = TelemetryCanary.Create();
        var offer = await SeedOfferAsync(db, "locked");
        var digest = await SeedDigestAsync(db, new DateTimeOffset(2026, 12, 18, 23, 30, 0, TimeSpan.Zero),
            (offer.Id, 90, new DigestItemSnapshot(offer.Title, null, offer.Url, [], $"Snapshot reason {canary}", [$"snapshot-gap-{canary}"])));
        var sql = new SqlRecorder();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, sql, railway: FixedEnvironmentVariables.Production(), language: "pl");
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        foreach (var path in new[] { "/digests/latest", $"/digests/{digest}" })
        {
            using var response = await browser.GetAsync(path);
            var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("<strong>Uzasadnienia i braki są tu ukryte.</strong> Pochodzą z Twojego profilu", page, StringComparison.Ordinal);
            Assert.Contains("Uzasadnienie i braki są ukryte, dopóki dane prywatne są zablokowane.", page, StringComparison.Ordinal);
            Assert.Contains("<dt>Dane prywatne</dt><dd>zablokowane</dd>", page, StringComparison.Ordinal);
            Assert.DoesNotContain("class=\"why\"", page, StringComparison.Ordinal);
            Assert.DoesNotContain(canary.Value, page, StringComparison.Ordinal);
            AssertNoEnglishDigestText(page);
        }

        using var details = await browser.GetAsync($"/digests/{digest}");
        Assert.Contains($"Przegląd #{digest} · Dane prywatne zablokowane</p>", WebUtility.HtmlDecode(await details.Content.ReadAsStringAsync()), StringComparison.Ordinal);
        Assert.NotEmpty(sql.Commands);
        Assert.DoesNotContain(sql.Commands, NamesReasonOrGaps);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishTheNothingPublishedAndEmptyDigestStatesArePolish()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, language: "pl");
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var latest = await browser.GetAsync("/digests/latest");
        using var archive = await browser.GetAsync("/digests");
        var latestPage = WebUtility.HtmlDecode(await latest.Content.ReadAsStringAsync());
        var archivePage = WebUtility.HtmlDecode(await archive.Content.ReadAsStringAsync());
        var empty = await SeedDigestAsync(db, new DateTimeOffset(2026, 12, 17, 5, 52, 0, TimeSpan.Zero));
        using var emptyDigest = await browser.GetAsync($"/digests/{empty}");
        var emptyPage = WebUtility.HtmlDecode(await emptyDigest.Content.ReadAsStringAsync());

        Assert.Contains("Najnowszy przegląd · Jeszcze nic</p>", latestPage, StringComparison.Ordinal);
        Assert.Contains("Archiwum · Jeszcze nic</p>", archivePage, StringComparison.Ordinal);
        foreach (var page in new[] { latestPage, archivePage })
        {
            Assert.Contains("<h1>Radar działa. <em>Jeszcze nic nie opublikowano.</em></h1>", page, StringComparison.Ordinal);
            Assert.Contains("<p class=\"lead\">Nie opublikowano jeszcze żadnego przeglądu. Pierwszy pojawi się tutaj po najbliższym dziennym przebiegu, do 07:00.</p>", page, StringComparison.Ordinal);
            Assert.Contains(">Czego się spodziewać</span>", page, StringComparison.Ordinal);
            Assert.Contains("Każdego ranka krótka, uszeregowana lista.", page, StringComparison.Ordinal);
            AssertNoEnglishDigestText(page);
        }

        Assert.Contains($"Przegląd #{empty} · brak ofert</p>", emptyPage, StringComparison.Ordinal);
        Assert.Contains("<h1>czwartek, <em>17 grudnia</em></h1>", emptyPage, StringComparison.Ordinal);
        Assert.Contains(">Spokojny poranek</span>", emptyPage, StringComparison.Ordinal);
        Assert.Contains("Dziś żadna nowa oferta nie pasuje do Twojego profilu.", emptyPage, StringComparison.Ordinal);
        Assert.Contains("Przebieg się zakończył i sprawdził każdą nową ofertę", emptyPage, StringComparison.Ordinal);
        Assert.Contains(">Wcześniejsze przeglądy</a>", emptyPage, StringComparison.Ordinal);
        AssertNoEnglishDigestText(emptyPage);
    }

    // ---- #141 AC1: every digest item links to its offer's application page, in both guard states ---------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Integration")]
    public async Task EachDigestItemLinksToTheApplicationPageOfItsOfferOnLatestAndDetails(bool guardOpen)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        // A spare offer first, so offer ids and digest item ids differ.
        await SeedOfferAsync(db, "spare");
        var a = await SeedOfferAsync(db, "apply-a");
        var b = await SeedOfferAsync(db, "apply-b");
        var digest = await SeedDigestAsync(db, new DateTimeOffset(2026, 12, 18, 5, 0, 0, TimeSpan.Zero),
            (b.Id, 90, new DigestItemSnapshot(b.Title, "B Company", b.Url, [], "Fits.", [])),
            (a.Id, 80, new DigestItemSnapshot(a.Title, "A Company", a.Url, [], "Fits too.", [])));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, railway: guardOpen ? null : FixedEnvironmentVariables.Production());
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var latest = await browser.GetAsync("/digests/latest");
        using var details = await browser.GetAsync($"/digests/{digest}");

        foreach (var response in new[] { latest, details })
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var blocks = OfferBlocks().Matches(await response.Content.ReadAsStringAsync()).Select(m => m.Groups["body"].Value).ToList();
            Assert.Equal(2, blocks.Count);
            Assert.Equal(
                [$"/offers/{b.Id}/application", $"/offers/{a.Id}/application"],
                blocks.Select(block => ApplyLink().Match(block) is { Success: true } link ? link.Groups["href"].Value : null));
            Assert.All(blocks, block => Assert.Contains("Prepare application", block, StringComparison.Ordinal));
        }
    }

    // ---- #245: criteria marks show next to the salary in both guard states; older items show none -------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Integration")]
    public async Task EachItemShowsItsRecordedCriteriaMarksAndAnItemWithoutMarksShowsNone(bool guardOpen)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var uncertain = await SeedOfferAsync(db, "uncertain");
        var unchecked_ = await SeedOfferAsync(db, "not-checked");
        var older = await SeedOfferAsync(db, "older");
        var empty = await SeedOfferAsync(db, "empty");
        var hourly = new DigestSalarySnapshot("B2B", 150m, 150m, "PLN", SalaryPeriod.Hour);
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var digest = new Core.Storage.Digest(new DateTimeOffset(2026, 12, 18, 5, 0, 0, TimeSpan.Zero), Version);
            digest.Add(uncertain.Id, 90, new DigestItemSnapshot(uncertain.Title, "A Company", uncertain.Url, [hourly], "Fits.", []), """["uncertain: B2B"]""");
            digest.Add(unchecked_.Id, 80, new DigestItemSnapshot(unchecked_.Title, "B Company", unchecked_.Url, [], "Fits.", []), """["not checked"]""");
            digest.Add(older.Id, 70, new DigestItemSnapshot(older.Title, "C Company", older.Url, [], "Fits.", []));
            digest.Add(empty.Id, 60, new DigestItemSnapshot(empty.Title, "D Company", empty.Url, [hourly], "Fits.", []), "[]");
            context.Digests.Add(digest);
            await context.SaveChangesAsync();
        }

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, railway: guardOpen ? null : FixedEnvironmentVariables.Production());
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var latest = await browser.GetAsync("/digests/latest");

        Assert.Equal(HttpStatusCode.OK, latest.StatusCode);
        var blocks = OfferBlocks().Matches(await latest.Content.ReadAsStringAsync()).Select(m => m.Groups["body"].Value).ToList();
        Assert.Equal(4, blocks.Count);
        Assert.Equal(["uncertain: B2B"], Marks(blocks[0]));
        Assert.Equal(["not checked"], Marks(blocks[1]));
        Assert.Contains("Salary not given", blocks[1], StringComparison.Ordinal);
        Assert.Empty(Marks(blocks[2]));
        Assert.DoesNotContain("class=\"marks\"", blocks[2], StringComparison.Ordinal);
        Assert.Contains("Salary not given", blocks[2], StringComparison.Ordinal);
        Assert.Empty(Marks(blocks[3]));
        Assert.DoesNotContain("class=\"marks\"", blocks[3], StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishTheCriteriaMarkLabelsArePolishWhileTheCriterionTextStaysAsStored()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var uncertain = await SeedOfferAsync(db, "uncertain");
        var unchecked_ = await SeedOfferAsync(db, "not-checked");
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var digest = new Core.Storage.Digest(new DateTimeOffset(2026, 12, 18, 5, 0, 0, TimeSpan.Zero), Version);
            digest.Add(uncertain.Id, 90, new DigestItemSnapshot(uncertain.Title, "A Company", uncertain.Url, [], "Fits.", []), """["uncertain: B2B"]""");
            digest.Add(unchecked_.Id, 80, new DigestItemSnapshot(unchecked_.Title, "B Company", unchecked_.Url, [], "Fits.", []), """["not checked"]""");
            context.Digests.Add(digest);
            await context.SaveChangesAsync();
        }

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, language: "pl");
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var latest = await browser.GetAsync("/digests/latest");

        var html = await latest.Content.ReadAsStringAsync();
        var blocks = OfferBlocks().Matches(html).Select(m => m.Groups["body"].Value).ToList();
        Assert.Equal(["niepewne: B2B"], Marks(blocks[0]));
        Assert.Equal(["nie sprawdzono"], Marks(blocks[1]));
        Assert.Contains("Kryteria źródła:", WebUtility.HtmlDecode(blocks[0]), StringComparison.Ordinal);
        AssertNoEnglishDigestText(html);
        Assert.DoesNotContain("Source criteria", html, StringComparison.Ordinal);
    }

    /// <summary>The visible text of each criteria mark in an offer block, in order.</summary>
    private static List<string> Marks(string block) =>
        MarkText().Matches(block).Select(m => WebUtility.HtmlDecode(Regex.Replace(m.Groups["text"].Value, "<[^>]+>", string.Empty)).Trim()).ToList();

    [GeneratedRegex("""<span class="mark mark-[a-z]+"[^>]*>\s*<svg.*?</svg>\s*<span>(?<text>.*?)</span>\s*</span>""", RegexOptions.Singleline)]
    private static partial Regex MarkText();

    // ---- The landing page keeps the owner's route to the profile editor ------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheSignedInLandingPageLinksToTheProfileEditorEvenBeforeAnyDigestIsPublished()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var home = await browser.GetAsync("/");
        using var landing = await browser.GetAsync(home.Headers.Location!.OriginalString);
        var landingPage = await landing.Content.ReadAsStringAsync();
        var profileHref = Assert.Single(AllHrefs().Matches(landingPage), m => m.Groups["href"].Value == "/profile").Groups["href"].Value;
        using var profile = await browser.GetAsync(profileHref);

        Assert.Equal(HttpStatusCode.OK, landing.StatusCode);
        Assert.Contains(NothingPublished, landingPage, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, profile.StatusCode);
    }

    // ---- AC10: empty states and 404s ---------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithNoDigestLatestAndArchiveSayNothingWasPublishedAnEmptyDigestSaysSoAndUnknownIdsAre404()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var latest = await browser.GetAsync("/digests/latest");
        using var archive = await browser.GetAsync("/digests");
        var empty = await SeedDigestAsync(db, new DateTimeOffset(2026, 12, 16, 5, 35, 0, TimeSpan.Zero));
        using var emptyDigest = await browser.GetAsync($"/digests/{empty}");
        using var unknown = await browser.GetAsync("/digests/999999");
        using var notANumber = await browser.GetAsync("/digests/abc");

        Assert.Equal(HttpStatusCode.OK, latest.StatusCode);
        Assert.Contains(NothingPublished, await latest.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, archive.StatusCode);
        Assert.Contains(NothingPublished, await archive.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, emptyDigest.StatusCode);
        Assert.Contains(EmptyDigest, await emptyDigest.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, notANumber.StatusCode);
    }

    // ---- AC11: signed-out visitors and non-owners see no digest and cause no digest query ---------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASignedOutVisitorIsSentToSignInAndANonOwnerIsDeniedWithoutAnyDigestQuery()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedOfferAsync(db, "private");
        var canary = TelemetryCanary.Create();
        var id = await SeedDigestAsync(db, DateTimeOffset.UtcNow,
            (offer.Id, 80, new DigestItemSnapshot($"Title {canary}", "Acme", offer.Url, [], $"Reason {canary}", [$"gap {canary}"])));
        var sql = new SqlRecorder();
        await using var google = new FakeGoogle();
        await using var anonymousFactory = CreateFactory(db, google, sql);
        await using var strangerFactory = CreateFactory(db, google, sql, principalEmail: "stranger@example.test");
        var anonymous = new TestBrowser(CreateClient(anonymousFactory));
        var stranger = new TestBrowser(CreateClient(strangerFactory));
        string[] paths = ["/digests/latest", "/digests", $"/digests/{id}"];

        foreach (var path in paths)
        {
            using var signedOut = await anonymous.GetAsync(path);
            using var denied = await stranger.GetAsync(path);

            Assert.Equal(HttpStatusCode.Redirect, signedOut.StatusCode);
            Assert.StartsWith("/signin?ReturnUrl=", signedOut.Headers.Location?.OriginalString, StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
            Assert.Equal("/denied", denied.Headers.Location?.OriginalString);
            Assert.DoesNotContain(canary.Value, await signedOut.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.DoesNotContain(canary.Value, await denied.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        Assert.DoesNotContain(sql.Commands, c => c.Contains("digest", StringComparison.OrdinalIgnoreCase));

        // The real Google callback still refuses a non-owner account.
        var refused = await GoogleSignIn.RunAsync(new TestBrowser(CreateClient(anonymousFactory)), google, "stranger@example.test");
        using var callback = refused.Callback;
        Assert.Equal("/denied", callback.Headers.Location?.OriginalString);
    }

    // ---- AC4: re-extracting and rescoring doesn't change what a digest shows -----------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReExtractingAndRescoringAnOfferAfterPublicationChangesNeitherTheSnapshotNorThePage()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedOfferAsync(db, "original", title: $"Synthetic Engineer 9000 original {Guid.NewGuid():N}",
            company: "Original Company", url: $"https://example.test/offers/original-9000-{Guid.NewGuid():N}",
            salaries: [new SalaryRange("B2B", 100.5m, 120m, "PLN", SalaryPeriod.Hour)]);
        await ScoreAsync(db, offer, "Original reason.", ["OriginalGap"]);
        var digest = await ComposeAsync(db);
        var item = Assert.Single(digest.Items);
        var snapshotBefore = await SnapshotJsonAsync(db, item.DigestItemId);

        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var stored = await context.Offers.Include(o => o.SalaryRanges).SingleAsync(o => o.Id == offer.Id);
            stored.ReplaceExtractedFields(
                "Re-extracted Title", "https://example.test/re-extracted", "New Company", null, ["UoP"],
                [new SalaryRange("UoP", 9000m, 9999m, "EUR", SalaryPeriod.Month)], null, [], [], [], null);
            var score = await context.OfferScores.SingleAsync(s => s.OfferId == offer.Id);
            score.Record(offer.ContentHash, ScoreStatus.Succeeded, 10, "Rescored reason.", ["NewGap"], 1, null, 0.001m, DateTimeOffset.UtcNow);
            await context.SaveChangesAsync();
        }

        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        using var response = await browser.GetAsync($"/digests/{digest.DigestId}");
        var page = await response.Content.ReadAsStringAsync();

        Assert.Equal(snapshotBefore, await SnapshotJsonAsync(db, item.DigestItemId));
        Assert.Equal(
            [new Shown(offer.Title, "Original Company", "B2B 100.5–120 PLN/hour", offer.Url, offer.Url, "Original reason.", "Missing: OriginalGap")],
            Items(page));
        Assert.DoesNotContain("EUR", Assert.Single(Items(page)).Salary, StringComparison.Ordinal);
        var decodedPage = WebUtility.HtmlDecode(page);
        foreach (var changed in new[] { "Re-extracted Title", "re-extracted", "New Company", "UoP 9000–9999 EUR/month", "Rescored reason.", "NewGap" })
        {
            Assert.DoesNotContain(changed, decodedPage, StringComparison.Ordinal);
        }
    }

    // ---- AC12: a real pre-migration item shows current offer data and 'not recorded' in both guard states ---------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(true, "en")]
    [InlineData(false, "en")]
    [InlineData(true, "pl")]
    [InlineData(false, "pl")]
    public async Task APreMigrationItemShowsTheOffersCurrentFieldsLabelledAndNotRecordedReasonAndGapsWithoutReadingScores(bool guardOpen, string language)
    {
        var db = await postgres.CreateDatabaseMigratedToAsync("AddOwnerProfile");
        var canary = TelemetryCanary.Create();
        var offer = await SeedOfferBeforeSearchIndexesAsync(db, "legacy", company: "Legacy Company",
            salaries: [new SalaryRange("B2B", 150m, null, "PLN", SalaryPeriod.Hour), new SalaryRange("UoP", 20000m, 25000m, "PLN", SalaryPeriod.Month)]);
        await ScoreAsync(db, offer, $"Legacy reason {canary}", [$"legacy-gap-{canary}"]);
        long digestId;
        await using (var connection = new NpgsqlConnection(db))
        {
            await connection.OpenAsync();
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO digests (composed_at, profile_version, offer_count) VALUES ('2026-12-10T05:40:00Z', @version, 1) RETURNING id;
                """,
                connection);
            insert.Parameters.AddWithValue("version", Version);
            digestId = Assert.IsType<long>(await insert.ExecuteScalarAsync());
            await using var item = new NpgsqlCommand("INSERT INTO digest_items (digest_id, offer_id, position, score) VALUES (@digest, @offer, 1, 77);", connection);
            item.Parameters.AddWithValue("digest", digestId);
            item.Parameters.AddWithValue("offer", offer.Id);
            await item.ExecuteNonQueryAsync();
        }

        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            await context.GetService<IMigrator>().MigrateAsync();
        }

        var sql = new SqlRecorder();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, sql, railway: guardOpen ? null : FixedEnvironmentVariables.Production(), language: language);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        using var response = await browser.GetAsync($"/digests/{digestId}");
        var page = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        if (language == "pl")
        {
            Assert.Equal(
                [new Shown(offer.Title, "Legacy Company", "B2B 150+ PLN/godz.; UoP 20000–25000 PLN/mies.", offer.Url, offer.Url, "nie zapisano", "nie zapisano")],
                Items(page));
            Assert.Contains(">bieżące dane oferty</span>", WebUtility.HtmlDecode(page), StringComparison.Ordinal);
            Assert.Contains("title=\"Ta pozycja została opublikowana, zanim powstały migawki; pokazuje ofertę w obecnej postaci.\"", WebUtility.HtmlDecode(page), StringComparison.Ordinal);
            AssertNoEnglishDigestText(WebUtility.HtmlDecode(page));
        }
        else
        {
            Assert.Equal(
                [new Shown(offer.Title, "Legacy Company", "B2B 150+ PLN/hour; UoP 20000–25000 PLN/month", offer.Url, offer.Url, "not recorded", "not recorded")],
                Items(page));
            Assert.Contains(">current offer data</span>", page, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(LockedNotice, page, StringComparison.Ordinal);
        Assert.DoesNotContain(canary.Value, page, StringComparison.Ordinal);
        Assert.NotEmpty(sql.Commands);
        Assert.DoesNotContain(sql.Commands, c => c.Contains("offer_scores", StringComparison.Ordinal));
        if (!guardOpen)
        {
            Assert.DoesNotContain(sql.Commands, NamesReasonOrGaps);
        }
    }

    // ---- #67 AC4: with the guard closed, a pre-migration item shows its rating buttons and can be rated ---------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithTheGuardClosedAPreMigrationItemShowsTheRatingButtonsAndAVoteForItIsStoredWithoutNamingReasonOrGaps()
    {
        var db = await postgres.CreateDatabaseMigratedToAsync("AddOwnerProfile");
        var offer = await SeedOfferBeforeSearchIndexesAsync(db, "legacy", company: "Legacy Company",
            salaries: [new SalaryRange("B2B", 150m, null, "PLN", SalaryPeriod.Hour)]);
        long digestId;
        long itemId;
        await using (var connection = new NpgsqlConnection(db))
        {
            await connection.OpenAsync();
            await using var insert = new NpgsqlCommand(
                "INSERT INTO digests (composed_at, profile_version, offer_count) VALUES ('2026-12-10T05:40:00Z', @version, 1) RETURNING id;",
                connection);
            insert.Parameters.AddWithValue("version", Version);
            digestId = Assert.IsType<long>(await insert.ExecuteScalarAsync());
            await using var item = new NpgsqlCommand("INSERT INTO digest_items (digest_id, offer_id, position, score) VALUES (@digest, @offer, 1, 77) RETURNING id;", connection);
            item.Parameters.AddWithValue("digest", digestId);
            item.Parameters.AddWithValue("offer", offer.Id);
            itemId = Assert.IsType<long>(await item.ExecuteScalarAsync());
        }

        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            await context.GetService<IMigrator>().MigrateAsync();
        }

        var sql = new SqlRecorder();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, sql, railway: FixedEnvironmentVariables.Production());
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var response = await browser.GetAsync($"/digests/{digestId}");
        var page = await response.Content.ReadAsStringAsync();
        using var rate = await browser.PostFormAsync(
            $"/digests/items/{itemId}/rating",
            [new("__RequestVerificationToken", AntiforgeryToken(page)), new("vote", "down"), new("returnUrl", $"/digests/{digestId}#o1")]);
        using var reload = await browser.GetAsync($"/digests/{digestId}");
        var reloaded = await reload.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            [new Shown(offer.Title, "Legacy Company", "B2B 150+ PLN/hour", offer.Url, offer.Url, "not recorded", "not recorded")],
            Items(page));
        Assert.Contains(">current offer data</span>", page, StringComparison.Ordinal);
        Assert.Contains($"<form class=\"rate\" method=\"post\" action=\"/digests/items/{itemId}/rating\"", page, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.SeeOther, rate.StatusCode);
        Assert.Equal($"/digests/{digestId}#o1", rate.Headers.Location?.OriginalString);
        await using (var context = PostgresContainerFixture.NewContext(db))
        {
            var stored = Assert.Single(await context.DigestFeedback.AsNoTracking().ToListAsync());
            Assert.Equal((itemId, DigestVote.Down), (stored.DigestItemId, stored.Vote));
        }

        Assert.Matches("value=\"down\" aria-pressed=\"true\"", reloaded);
        Assert.DoesNotContain(sql.Commands, NamesReasonOrGaps);
    }

    // ---- AC13: with the guard closed the pages never select reason or gaps ------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithTheGuardClosedThePagesShowTheSnapshotWithTheLockedNoticeAndNeverSelectReasonOrGaps()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var canary = TelemetryCanary.Create();
        var first = await SeedOfferAsync(db, "first");
        var second = await SeedOfferAsync(db, "second");
        await ScoreAsync(db, first, $"Score reason {canary}", [$"score-gap-{canary}"]);
        var older = await SeedDigestAsync(db, new DateTimeOffset(2026, 12, 16, 5, 0, 0, TimeSpan.Zero),
            (first.Id, 90, new DigestItemSnapshot(first.Title, "First Company", first.Url,
                [new DigestSalarySnapshot("B2B", 210m, 260m, "PLN", SalaryPeriod.Hour)], $"Snapshot reason {canary}", [$"snapshot-gap-{canary}"])));
        var newer = await SeedDigestAsync(db, new DateTimeOffset(2026, 12, 17, 5, 0, 0, TimeSpan.Zero),
            (second.Id, 80, new DigestItemSnapshot(second.Title, null, second.Url, [], $"Newer reason {canary}", [$"newer-gap-{canary}"])));
        var sql = new SqlRecorder();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, sql, railway: FixedEnvironmentVariables.Production());
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var latest = await browser.GetAsync("/digests/latest");
        using var archive = await browser.GetAsync("/digests");
        using var details = await browser.GetAsync($"/digests/{older}");
        var latestPage = await latest.Content.ReadAsStringAsync();
        var archivePage = await archive.Content.ReadAsStringAsync();
        var detailsPage = await details.Content.ReadAsStringAsync();

        Assert.All([latest, archive, details], r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(
            [new Shown(second.Title, "Company not given", "Salary not given", second.Url, second.Url, null, null)],
            Items(latestPage));
        Assert.Equal(
            [new Shown(first.Title, "First Company", "B2B 210–260 PLN/hour", first.Url, first.Url, null, null)],
            Items(detailsPage));
        foreach (var page in new[] { latestPage, detailsPage })
        {
            Assert.Contains(LockedBanner, page, StringComparison.Ordinal);
            Assert.Contains(LockedNotice, page, StringComparison.Ordinal);
            Assert.DoesNotContain("class=\"why\"", page, StringComparison.Ordinal);
        }

        Assert.Equal(
            [($"/digests/{newer}", "Thu, 17 Dec 2026", "1 offer"), ($"/digests/{older}", "Wed, 16 Dec 2026", "1 offer")],
            ArchiveRows(archivePage));
        Assert.Empty(Titles(archivePage));
        Assert.DoesNotContain(first.Title, archivePage, StringComparison.Ordinal);
        Assert.DoesNotContain(second.Title, archivePage, StringComparison.Ordinal);
        foreach (var page in new[] { latestPage, archivePage, detailsPage })
        {
            Assert.DoesNotContain(canary.Value, page, StringComparison.Ordinal);
        }

        Assert.NotEmpty(sql.Commands);
        Assert.DoesNotContain(sql.Commands, NamesReasonOrGaps);
        Assert.DoesNotContain(sql.Commands, c => c.Contains("offer_scores", StringComparison.Ordinal));
    }

    // ---- AC14: hostile values render as inert text, and only http(s) URLs become links -------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MarkupInAnyFieldIsShownAsTextAndOnlyHttpUrlsBecomeLinks()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        const string script = "<script>alert(1)</script>";
        const string breakout = "\"><img src=x onerror=alert(2)>";
        const string bold = "<b>x</b>";
        const string scriptUrl = "javascript:alert(1)";
        const string dataUrl = "data:text/html,<script>alert(3)</script>";
        const string queryUrl = "https://example.test/o?a=1&b=\"x\"";
        const string plainUrl = "http://example.test/p";
        var o1 = await SeedOfferAsync(db, "o1");
        var o2 = await SeedOfferAsync(db, "o2");
        var o3 = await SeedOfferAsync(db, "o3");
        var legacy = await SeedOfferAsync(db, "legacy", title: $"{bold} legacy {script}", company: breakout, url: dataUrl,
            salaries: [new SalaryRange(script, 1m, 2m, "PLN", SalaryPeriod.Hour)]);
        var id = await SeedDigestAsync(db, new DateTimeOffset(2026, 12, 15, 5, 0, 0, TimeSpan.Zero),
            (o1.Id, 90, new DigestItemSnapshot(script, breakout, scriptUrl, [new DigestSalarySnapshot(bold, 1m, null, "PLN", SalaryPeriod.Day)], bold, [script, breakout])),
            (o2.Id, 80, new DigestItemSnapshot(breakout, bold, queryUrl, [], script, [bold])),
            (o3.Id, 70, new DigestItemSnapshot(bold, script, plainUrl, [], breakout, [])));
        await AppendLegacyItemAsync(db, id, legacy.Id, position: 4);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var response = await browser.GetAsync($"/digests/{id}");
        var page = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("<script", page, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img", page, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<b>", page, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            [
                new Shown(script, breakout, $"{bold} 1+ PLN/day", scriptUrl, null, bold, $"Missing: {script}, {breakout}"),
                new Shown(breakout, bold, "Salary not given", queryUrl, queryUrl, script, $"Missing: {bold}"),
                new Shown(bold, script, "Salary not given", plainUrl, plainUrl, breakout, "Missing: nothing"),
                new Shown($"{bold} legacy {script}", breakout, $"{script} 1–2 PLN/hour", dataUrl, null, "not recorded", "not recorded"),
            ],
            Items(page));
        Assert.Equal([queryUrl, plainUrl], OfferLinks().Matches(page).Select(m => WebUtility.HtmlDecode(m.Groups["href"].Value)));
        Assert.DoesNotContain(AllHrefs().Matches(page).Select(m => WebUtility.HtmlDecode(m.Groups["href"].Value).Trim()), href =>
            href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) || href.StartsWith("data:", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LatestAndArchivedCardsShowTheSameNewestFirstHistoryAndAnEmptyCardCanStillBeRated()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedOfferAsync(db, "with-history");
        var other = await SeedOfferAsync(db, "without-history");
        var older = await SeedCvDigestAsync(db, CvDate(16, 5, 0), offer, other);
        await SeedCvDigestAsync(db, CvDate(17, 5, 0), offer, other);
        await SeedCvHistoryAsync(db, offer.Id);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        foreach (var path in new[] { "/digests/latest", $"/digests/{older}" })
        {
            using var response = await browser.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var page = await response.Content.ReadAsStringAsync();
            Assert.Equal(CvHistoryInWarsaw(), CvVersions(Card(page, offer.Title)));
            var empty = Card(page, other.Title);
            Assert.DoesNotContain("class=\"cv\"", empty, StringComparison.Ordinal);
            Assert.Contains("Not rated yet", empty, StringComparison.Ordinal);
        }

        using var latest = await browser.GetAsync("/digests/latest");
        using var vote = await RateCvCardAsync(browser, other, await latest.Content.ReadAsStringAsync(), "down");
        Assert.Equal(HttpStatusCode.SeeOther, vote.StatusCode);
        using var reload = await browser.GetAsync("/digests/latest");
        var rated = Card(await reload.Content.ReadAsStringAsync(), other.Title);
        Assert.Contains("value=\"down\" aria-pressed=\"true\"", rated, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"cv\"", rated, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ADownVoteAndAReplacementCvLeaveTheOfferHistoryUnchanged()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedOfferAsync(db, "with-history");
        await SeedCvDigestAsync(db, CvDate(17, 5, 0), offer);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var originalUpload = await SaveCvAsync(factory, "Fictional original CV.");
        await SeedCvHistoryAsync(db, offer.Id, originalUpload);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var response = await browser.GetAsync("/digests/latest");
        using var vote = await RateCvCardAsync(browser, offer, await response.Content.ReadAsStringAsync(), "down");
        Assert.Equal(HttpStatusCode.SeeOther, vote.StatusCode);
        using var afterVote = await browser.GetAsync("/digests/latest");
        var rated = Card(await afterVote.Content.ReadAsStringAsync(), offer.Title);
        Assert.Contains("value=\"down\" aria-pressed=\"true\"", rated, StringComparison.Ordinal);
        Assert.Equal(CvHistoryInWarsaw(), CvVersions(rated));

        await SaveCvAsync(factory, "Fictional replacement CV.", CvDate(21, 12, 0));
        using var afterReplacement = await browser.GetAsync("/digests/latest");
        Assert.Equal(CvHistoryInWarsaw(), CvVersions(Card(await afterReplacement.Content.ReadAsStringAsync(), offer.Title)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OnlyAnUpVotedCardWithoutVersionsOrACurrentCvLinksToUpload()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var up = await SeedOfferAsync(db, "up-vote");
        var unrated = await SeedOfferAsync(db, "unrated");
        var down = await SeedOfferAsync(db, "down-vote");
        var digest = await SeedCvDigestAsync(db, CvDate(17, 5, 0), up, unrated, down);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        using var initial = await browser.GetAsync($"/digests/{digest}");
        var initialPage = await initial.Content.ReadAsStringAsync();
        using var upVote = await RateCvCardAsync(browser, up, initialPage, "up");
        using var downVote = await RateCvCardAsync(browser, down, initialPage, "down");
        Assert.Equal(HttpStatusCode.SeeOther, upVote.StatusCode);
        Assert.Equal(HttpStatusCode.SeeOther, downVote.StatusCode);

        using var response = await browser.GetAsync($"/digests/{digest}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();
        var upCard = Card(page, up.Title);
        Assert.Contains("A CV must be uploaded first.", upCard, StringComparison.Ordinal);
        Assert.Contains("<a href=\"/cv\">Upload your CV", upCard, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"cv\"", Card(page, unrated.Title), StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"cv\"", Card(page, down.Title), StringComparison.Ordinal);

        await SaveCvAsync(factory, "Fictional first CV.");
        using var afterUpload = await browser.GetAsync($"/digests/{digest}");
        Assert.Equal(HttpStatusCode.OK, afterUpload.StatusCode);
        var cardAfterUpload = Card(await afterUpload.Content.ReadAsStringAsync(), up.Title);
        Assert.Contains("value=\"up\" aria-pressed=\"true\"", cardAfterUpload, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"cv\"", cardAfterUpload, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LockedDigestPagesHideExistingCvHistoryAndNeverQueryPrivateCvTables()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedOfferAsync(db, "with-history");
        var withoutVersions = await SeedOfferAsync(db, "without-history");
        var digest = await SeedCvDigestAsync(db, CvDate(17, 5, 0), offer, withoutVersions);
        var sql = new SqlRecorder();
        await using var google = new FakeGoogle();
        await using (var staging = CreateFactory(db, google))
        {
            // Rate with no CV to seed a 👍 without a new version at the current clock time.
            var owner = new TestBrowser(CreateClient(staging));
            await GoogleSignIn.SignInOwnerAsync(owner, google);
            using var page = await owner.GetAsync("/digests/latest");
            var openPage = await page.Content.ReadAsStringAsync();
            using var vote = await RateCvCardAsync(owner, offer, openPage, "up");
            using var otherVote = await RateCvCardAsync(owner, withoutVersions, openPage, "up");
            Assert.Equal(HttpStatusCode.SeeOther, vote.StatusCode);
            Assert.Equal(HttpStatusCode.SeeOther, otherVote.StatusCode);
            await SaveCvAsync(staging, "Fictional current CV.");
            await SeedCvHistoryAsync(db, offer.Id);
            using var open = await owner.GetAsync("/digests/latest");
            Assert.Equal(CvHistoryInWarsaw(), CvVersions(Card(await open.Content.ReadAsStringAsync(), offer.Title)));
        }

        await using var factory = CreateFactory(db, google, sql, railway: FixedEnvironmentVariables.Production());
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        foreach (var path in new[] { "/digests/latest", $"/digests/{digest}" })
        {
            using var response = await browser.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var page = await response.Content.ReadAsStringAsync();
            Assert.Contains(LockedBanner, page, StringComparison.Ordinal);
            var card = Card(page, offer.Title);
            Assert.Contains(LockedNotice, card, StringComparison.Ordinal);
            Assert.Contains("value=\"up\" aria-pressed=\"true\"", card, StringComparison.Ordinal);
            Assert.DoesNotContain("class=\"cv\"", page, StringComparison.Ordinal);
            foreach (var privateValue in new[] { "Generating", "Ready", "Failed", "A CV must be uploaded first." })
            {
                Assert.DoesNotContain(privateValue, card, StringComparison.Ordinal);
            }

            foreach (var (date, time, _) in CvHistoryInWarsaw())
            {
                Assert.DoesNotContain(date, card, StringComparison.Ordinal);
                Assert.DoesNotContain(time, card, StringComparison.Ordinal);
            }
        }

        Assert.NotEmpty(sql.Commands);
        Assert.DoesNotContain(sql.Commands, c => c.Contains("cv_versions", StringComparison.OrdinalIgnoreCase) || c.Contains("owner_cv", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheDigestReadsOnlyDisplayColumnsForItsOffersInASingleCvQuery()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var first = await SeedOfferAsync(db, "first");
        var second = await SeedOfferAsync(db, "second");
        var third = await SeedOfferAsync(db, "third");
        var offPage = await SeedOfferAsync(db, "off-page");
        await SeedCvDigestAsync(db, CvDate(17, 5, 0), first, second, third);
        foreach (var offer in new[] { first, second, third, offPage })
        {
            await SeedCvHistoryAsync(db, offer.Id);
        }

        var sql = new SqlRecorder();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, sql);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var response = await browser.GetAsync("/digests/latest");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var command = Assert.Single(sql.Commands, c => c.Contains("cv_versions", StringComparison.OrdinalIgnoreCase));
        var projection = command[..command.IndexOf("FROM", StringComparison.OrdinalIgnoreCase)];
        var columns = Regex.Matches(projection, @"\b\w+\.(?<column>\w+)\b").Select(match => match.Groups["column"].Value).Order().ToArray();
        Assert.Equal(["offer_id", "queued_at", "status", "upload_id"], columns);
        Assert.Matches(@"WHERE\s+\w+\.offer_id\s*=\s*ANY\s*\(", command);
        Assert.Equal(new[] { first.Id, second.Id, third.Id }.Order(), Assert.Single(sql.CvOfferIdParameters).Order());
    }

    // ---- #183: Ready rows link to their own PDF download ------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OnlyReadyRowsOnLatestAndArchivedDigestsLinkToTheirOwnPdfAndEachLinkDownloadsThatVersion()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedOfferAsync(db, "two-ready");
        var older = await SeedCvDigestAsync(db, CvDate(16, 5, 0), offer);
        await SeedCvDigestAsync(db, CvDate(17, 5, 0), offer);
        var newer = await SeedVersionAsync(db, offer.Id, "Ready", CvDate(20, 20, 3), "Newer Kappa version");
        var oldest = await SeedVersionAsync(db, offer.Id, "Ready", CvDate(18, 7, 47), "Older Lambda version");
        await SeedVersionAsync(db, offer.Id, "Generating", CvDate(20, 23, 12), null);
        await SeedVersionAsync(db, offer.Id, "Failed", CvDate(19, 7, 0), null);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        foreach (var path in new[] { "/digests/latest", $"/digests/{older}" })
        {
            using var response = await browser.GetAsync(path);
            var card = Card(await response.Content.ReadAsStringAsync(), offer.Title);
            Assert.Equal(
                [("Generating", null), ("Ready", DownloadPath(offer.Id, newer)), ("Failed", null), ("Ready", DownloadPath(offer.Id, oldest))],
                CvRowLinks(card));
            Assert.Contains("<span class=\"visually-hidden\">, CV version of Sun, 20 Dec 2026, 21:03</span>", card, StringComparison.Ordinal);
        }

        using var newerPdf = await browser.GetAsync(DownloadPath(offer.Id, newer));
        using var olderPdf = await browser.GetAsync(DownloadPath(offer.Id, oldest));
        Assert.Equal("Newer Kappa version", PdfText(await newerPdf.Content.ReadAsByteArrayAsync()));
        Assert.Equal("Older Lambda version", PdfText(await olderPdf.Content.ReadAsByteArrayAsync()));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnOlderReadyRowKeepsTheSameLinkAfterACvReplacementAndAThumbsDown()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedOfferAsync(db, "older-link");
        await SeedCvDigestAsync(db, CvDate(17, 5, 0), offer);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var upload = await SaveCvAsync(factory, "Fictional original CV.");
        await SeedVersionAsync(db, offer.Id, "Ready", CvDate(18, 7, 47), "Saved Mu version", upload);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        using var before = await browser.GetAsync("/digests/latest");
        var beforePage = await before.Content.ReadAsStringAsync();
        Assert.Equal([("Ready", DownloadPath(offer.Id, upload))], CvRowLinks(Card(beforePage, offer.Title)));

        await SaveCvAsync(factory, "Fictional replacement CV.", CvDate(21, 12, 0));
        using var vote = await RateCvCardAsync(browser, offer, beforePage, "down");
        Assert.Equal(HttpStatusCode.SeeOther, vote.StatusCode);
        using var after = await browser.GetAsync("/digests/latest");
        var card = Card(await after.Content.ReadAsStringAsync(), offer.Title);
        using var pdf = await browser.GetAsync(DownloadPath(offer.Id, upload));

        Assert.Contains("value=\"down\" aria-pressed=\"true\"", card, StringComparison.Ordinal);
        Assert.Equal([("Ready", DownloadPath(offer.Id, upload))], CvRowLinks(card));
        Assert.Equal("Saved Mu version", PdfText(await pdf.Content.ReadAsByteArrayAsync()));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ALockedDigestShowsNoDownloadLinkEvenForAReadyVersion()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offer = await SeedOfferAsync(db, "locked-ready");
        var digest = await SeedCvDigestAsync(db, CvDate(17, 5, 0), offer);
        await SeedVersionAsync(db, offer.Id, "Ready", CvDate(18, 7, 47), "Hidden Nu version");
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, railway: FixedEnvironmentVariables.Production());
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        foreach (var path in new[] { "/digests/latest", $"/digests/{digest}" })
        {
            using var response = await browser.GetAsync(path);
            var page = await response.Content.ReadAsStringAsync();
            Assert.Contains(LockedBanner, page, StringComparison.Ordinal);
            Assert.DoesNotContain("/cv/offers/", page, StringComparison.Ordinal);
            Assert.DoesNotContain("<a class=\"cv-download\"", page, StringComparison.Ordinal);
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static string DownloadPath(long offerId, Guid upload) => $"/cv/offers/{offerId}/versions/{upload:D}/download";

    [GeneratedRegex("<li>\\s*<time class=\"cv-time\".*?(?<status>Generating|Ready|Failed|Generowanie|Gotowe|Nieudane)</span>\\s*(?:<a class=\"cv-download\" href=\"(?<href>[^\"]+)\">)?", RegexOptions.Singleline)]
    private static partial Regex CvRowLink();

    /// <summary>Each CV history row's status and its download href (null without a link), in page order.</summary>
    private static (string Status, string? Href)[] CvRowLinks(string card) =>
        CvRowLink().Matches(card).Select(row =>
            (row.Groups["status"].Value, row.Groups["href"].Success ? WebUtility.HtmlDecode(row.Groups["href"].Value) : null)).ToArray();

    private static string PdfText(byte[] pdf)
    {
        using var document = UglyToad.PdfPig.PdfDocument.Open(pdf);
        return string.Join(' ', document.GetPages().SelectMany(page => page.GetWords()).Select(word => word.Text));
    }

    private static async Task<Guid> SeedVersionAsync(string db, long offerId, string status, DateTimeOffset queuedAt, string? result, Guid? upload = null)
    {
        var uploadId = upload ?? Guid.NewGuid();
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO cv_versions (offer_id, upload_id, status, queued_at, source_text, result_text, evidence, failure_reason)
            VALUES (@offer, @upload, @status, @queued, @source, @result, @evidence::jsonb, @failure);
            """, connection);
        command.Parameters.AddWithValue("offer", offerId);
        command.Parameters.AddWithValue("upload", uploadId);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("queued", queuedAt);
        command.Parameters.AddWithValue("source", status == "Generating" ? "Fictional source" : DBNull.Value);
        command.Parameters.AddWithValue("result", (object?)result ?? DBNull.Value);
        command.Parameters.AddWithValue("evidence", result is null ? DBNull.Value : "[]");
        command.Parameters.AddWithValue("failure", status == "Failed" ? "fixture" : DBNull.Value);
        await command.ExecuteNonQueryAsync();
        return uploadId;
    }

    /// <summary>One offer as a page shows it: decoded texts, its link's href (null without a link), and why and gaps (null when locked).</summary>
    private sealed record Shown(string Title, string Company, string Salary, string Url, string? Href, string? Reason, string? Gaps);

    private sealed record SeededOffer(long Id, string Title, string Url, string ContentHash);

    private static bool NamesReasonOrGaps(string command) => ReasonOrGaps().IsMatch(command);

    [GeneratedRegex("\\b(reason|gaps)\\b")]
    private static partial Regex ReasonOrGaps();

    [GeneratedRegex("<a class=\"offer-link\" href=\"(?<href>[^\"]*)\">")]
    private static partial Regex OfferLinks();

    [GeneratedRegex("href=\"(?<href>[^\"]*)\"")]
    private static partial Regex AllHrefs();

    [GeneratedRegex("<a class=\"apply-link\" href=\"(?<href>[^\"]*)\">")]
    private static partial Regex ApplyLink();

    [GeneratedRegex("<li class=\"offer\" id=\"o\\d+\">(?<body>.*?)</article>", RegexOptions.Singleline)]
    private static partial Regex OfferBlocks();

    [GeneratedRegex("<h2 id=\"t\\d+\">(?<v>.*?)</h2>", RegexOptions.Singleline)]
    private static partial Regex TitleField();

    [GeneratedRegex("<span class=\"company[^\"]*\">(?<v>.*?)</span>", RegexOptions.Singleline)]
    private static partial Regex CompanyField();

    [GeneratedRegex("<span class=\"salary[^\"]*\">(?<v>.*?)</span>", RegexOptions.Singleline)]
    private static partial Regex SalaryField();

    [GeneratedRegex("<span class=\"offer-url\">(?:<a class=\"offer-link\" href=\"(?<href>[^\"]*)\">(?<v>.*?)</a>|(?<v>[^<]*))</span>", RegexOptions.Singleline)]
    private static partial Regex UrlField();

    [GeneratedRegex("<dt>(?:Why|Dlaczego)</dt>\\s*<dd>(?<v>.*?)</dd>", RegexOptions.Singleline)]
    private static partial Regex WhyField();

    [GeneratedRegex("<dt>(?:Gaps|Braki)</dt>\\s*<dd>(?<v>.*?)</dd>", RegexOptions.Singleline)]
    private static partial Regex GapsField();

    [GeneratedRegex("<li><a href=\"(?<href>/digests/\\d+)\"><span class=\"day\">(?<day>[^<]*)(?:<span[^>]*>(?:latest|najnowszy)</span>)?</span><span class=\"count[^\"]*\">(?<count>[^<]*)</span>")]
    private static partial Regex ArchiveRow();

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<value>[^\"]+)\"")]
    private static partial Regex AntiforgeryField();

    private static string AntiforgeryToken(string page) =>
        AntiforgeryField().Match(page) is { Success: true } match ? WebUtility.HtmlDecode(match.Groups["value"].Value) : string.Empty;

    private static List<string> Titles(string page) => Items(page).Select(i => i.Title).ToList();

    private static List<Shown> Items(string page) =>
        OfferBlocks().Matches(page).Select(block =>
        {
            var body = block.Groups["body"].Value;
            string Field(Regex regex) => WebUtility.HtmlDecode(regex.Match(body) is { Success: true } m ? m.Groups["v"].Value.Trim() : throw new InvalidOperationException($"no {regex} in {body}"));
            string? Optional(Regex regex) => regex.Match(body) is { Success: true } m ? WebUtility.HtmlDecode(m.Groups["v"].Value.Trim()) : null;
            var url = UrlField().Match(body);
            return new Shown(
                Field(TitleField()),
                Field(CompanyField()),
                Field(SalaryField()),
                WebUtility.HtmlDecode(url.Groups["v"].Value),
                url.Groups["href"].Success ? WebUtility.HtmlDecode(url.Groups["href"].Value) : null,
                Optional(WhyField()),
                Optional(GapsField()));
        }).ToList();

    private static List<(string Href, string Day, string Count)> ArchiveRows(string page) =>
        ArchiveRow().Matches(page).Select(m => (m.Groups["href"].Value, m.Groups["day"].Value, m.Groups["count"].Value)).ToList();

    private static string Card(string page, string title) => Assert.Single(
        OfferBlocks().Matches(page).Select(m => m.Groups["body"].Value),
        body => WebUtility.HtmlDecode(TitleField().Match(body).Groups["v"].Value) == title);

    [GeneratedRegex("<time[^>]*>(?<date>[^<]+?) · <span[^>]*>(?<time>[^<]+)</span></time>\\s*<span[^>]*>\\s*<svg[^>]*>.*?</svg>\\s*(?<status>Generating|Ready|Failed|Generowanie|Gotowe|Nieudane)\\s*</span>", RegexOptions.Singleline)]
    private static partial Regex CvVersionRow();

    private static (string Date, string Time, string Status)[] CvVersions(string card) =>
        CvVersionRow().Matches(WebUtility.HtmlDecode(card)).Select(row =>
            (row.Groups["date"].Value, row.Groups["time"].Value, row.Groups["status"].Value)).ToArray();

    private static (string Date, string Time, string Status)[] CvHistoryInWarsaw() =>
        [("Mon, 21 Dec 2026", "00:12", "Generating"), ("Sun, 20 Dec 2026", "21:03", "Ready"), ("Sat, 19 Dec 2026", "08:47", "Failed")];

    private static DateTimeOffset CvDate(int day, int hour, int minute) => new(2026, 12, day, hour, minute, 0, TimeSpan.Zero);

    private static Task<long> SeedCvDigestAsync(string db, DateTimeOffset composedAt, params SeededOffer[] offers) =>
        SeedDigestAsync(db, composedAt, offers.Select(offer => (offer.Id, 80,
            new DigestItemSnapshot(offer.Title, null, offer.Url, [], "Fictional fit.", []))).ToArray());

    [GeneratedRegex("<form[^>]+action=\"(?<action>/digests/items/[^\"]+/rating)\"[^>]*>\\s*<input[^>]+name=\"returnUrl\" value=\"(?<returnUrl>[^\"]+)\"")]
    private static partial Regex RatingForm();

    private static Task<HttpResponseMessage> RateCvCardAsync(TestBrowser browser, SeededOffer offer, string page, string vote)
    {
        var card = Card(page, offer.Title);
        var form = Assert.Single(RatingForm().Matches(card));
        return browser.PostFormAsync(form.Groups["action"].Value,
            [new("__RequestVerificationToken", AntiforgeryToken(card)), new("vote", vote), new("returnUrl", form.Groups["returnUrl"].Value)]);
    }

    private static async Task<Guid> SaveCvAsync(WebApplicationFactory<Program> factory, string text, DateTimeOffset? uploadAt = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<OfferDbContext>();
        await OwnerCvStore.SaveAsync(context, scope.ServiceProvider.GetRequiredService<PrivateDataGuard>(), CvFixtures.Docx(text),
            "fictional-cv.docx", CvContentType.Docx, text, uploadAt ?? CvDate(18, 12, 0), CancellationToken.None);
        return await context.OwnerCvs.Select(cv => cv.UploadId).SingleAsync();
    }

    private static async Task SeedCvHistoryAsync(string db, long offerId, Guid? latestUploadId = null)
    {
        // #176 queues versions but has no public operation to seed completed versions at fixed times.
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO cv_versions (offer_id, upload_id, status, queued_at, source_text, result_text, evidence, failure_reason)
            VALUES (@offer, gen_random_uuid(), 'Ready', @ready, NULL, 'Fictional result', '["Fictional result"]', NULL),
                   (@offer, gen_random_uuid(), 'Failed', @failed, NULL, NULL, NULL, 'fixture'),
                   (@offer, @upload, 'Generating', @generating, 'Fictional source', NULL, NULL, NULL);
            """, connection);
        command.Parameters.AddWithValue("offer", offerId);
        command.Parameters.AddWithValue("upload", latestUploadId ?? Guid.NewGuid());
        command.Parameters.AddWithValue("ready", CvDate(20, 20, 3));
        command.Parameters.AddWithValue("failed", CvDate(19, 7, 47));
        command.Parameters.AddWithValue("generating", CvDate(20, 23, 12));
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<SeededOffer> SeedOfferAsync(
        string db, string label, string? title = null, string? company = "Acme Synthetic", string? url = null, SalaryRange[]? salaries = null)
    {
        var externalId = $"{label}-{Guid.NewGuid():N}";
        var payload = $$"""{ "externalId": "{{externalId}}", "content": "Made-up offer for tests." }""";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        title ??= $"Synthetic Engineer {label} {Guid.NewGuid():N}";
        url ??= $"https://example.test/offers/{externalId}";
        await using var context = PostgresContainerFixture.NewContext(db);
        var raw = new RawOffer("fixture", externalId, DateTimeOffset.UtcNow, payload, hash);
        await new RawOfferStore(context).SaveAsync(raw, CancellationToken.None);
        var offer = new Offer(title, url, raw.Id) { Company = company, SalaryRanges = salaries ?? [], DedupGroupId = Guid.NewGuid() };
        context.Offers.Add(offer);
        context.OfferExtractions.Add(new OfferExtraction(raw.Id, hash, ExtractionStatus.Succeeded, 1, null, 0.001m, DateTimeOffset.UtcNow));
        await context.SaveChangesAsync();
        return new SeededOffer(offer.Id, title, url, hash);
    }

    private static async Task ScoreAsync(string db, SeededOffer offer, string reason, string[] gaps)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        context.OfferScores.Add(new OfferScore(offer.Id, Version, offer.ContentHash, ScoreStatus.Succeeded, 80, reason, gaps, 1, null, 0.001m, DateTimeOffset.UtcNow));
        await context.SaveChangesAsync();
    }

    /// <summary>
    /// Seeds an offer on a schema before AddOfferSearchIndexes, where the EF model's generated search_vector
    /// column does not exist yet: the offer and its salary ranges go in through SQL, the rest as SeedOfferAsync.
    /// </summary>
    private static async Task<SeededOffer> SeedOfferBeforeSearchIndexesAsync(
        string db, string label, string? company, SalaryRange[] salaries)
    {
        var externalId = $"{label}-{Guid.NewGuid():N}";
        var payload = $$"""{ "externalId": "{{externalId}}", "content": "Made-up offer for tests." }""";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        var title = $"Synthetic Engineer {label} {Guid.NewGuid():N}";
        var url = $"https://example.test/offers/{externalId}";
        await using var context = PostgresContainerFixture.NewContext(db);
        var raw = new RawOffer("fixture", externalId, DateTimeOffset.UtcNow, payload, hash);
        await new RawOfferStore(context).SaveAsync(raw, CancellationToken.None);

        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using (var extraction = new NpgsqlCommand(
            "INSERT INTO offer_extractions (raw_offer_id, content_hash, status, attempts, cost_usd, extracted_at) VALUES (@raw, @hash, 'Succeeded', 1, 0.001, now());",
            connection))
        {
            extraction.Parameters.AddWithValue("raw", raw.Id);
            extraction.Parameters.AddWithValue("hash", hash);
            await extraction.ExecuteNonQueryAsync();
        }

        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO offers (raw_offer_id, title, url, company, contract_types, locations, required_skills, nice_to_have_skills, dedup_group_id)
            VALUES (@raw, @title, @url, @company, '{}', '{}', '{}', '{}', @group) RETURNING id;
            """,
            connection);
        insert.Parameters.AddWithValue("raw", raw.Id);
        insert.Parameters.AddWithValue("title", title);
        insert.Parameters.AddWithValue("url", url);
        insert.Parameters.AddWithValue("company", (object?)company ?? DBNull.Value);
        insert.Parameters.AddWithValue("group", Guid.NewGuid());
        var offerId = Assert.IsType<long>(await insert.ExecuteScalarAsync());
        for (var i = 0; i < salaries.Length; i++)
        {
            await using var range = new NpgsqlCommand(
                "INSERT INTO offer_salary_ranges (offer_id, position, contract_type, min, max, currency, period) VALUES (@offer, @position, @contract, @min, @max, @currency, @period);",
                connection);
            range.Parameters.AddWithValue("offer", offerId);
            range.Parameters.AddWithValue("position", i);
            range.Parameters.AddWithValue("contract", salaries[i].ContractType);
            range.Parameters.AddWithValue("min", salaries[i].Min);
            range.Parameters.AddWithValue("max", (object?)salaries[i].Max ?? DBNull.Value);
            range.Parameters.AddWithValue("currency", salaries[i].Currency);
            range.Parameters.AddWithValue("period", salaries[i].Period.ToString());
            await range.ExecuteNonQueryAsync();
        }

        return new SeededOffer(offerId, title, url, hash);
    }

    /// <summary>Records a digest with snapshot items, as the composer stores them; returns its id.</summary>
    private static async Task<long> SeedDigestAsync(string db, DateTimeOffset composedAt, params (long OfferId, int Score, DigestItemSnapshot Snapshot)[] items)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        var digest = new Core.Storage.Digest(composedAt, Version);
        foreach (var (offerId, score, snapshot) in items)
        {
            digest.Add(offerId, score, snapshot);
        }

        context.Digests.Add(digest);
        await context.SaveChangesAsync();
        return digest.Id;
    }

    /// <summary>Adds an item without a snapshot to a digest, as rows recorded before AddDigestItemSnapshots are.</summary>
    private static async Task AppendLegacyItemAsync(string db, long digestId, long offerId, int position)
    {
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO digest_items (digest_id, offer_id, position, score) VALUES (@digest, @offer, @position, 50); UPDATE digests SET offer_count = offer_count + 1 WHERE id = @digest;",
            connection);
        command.Parameters.AddWithValue("digest", digestId);
        command.Parameters.AddWithValue("offer", offerId);
        command.Parameters.AddWithValue("position", position);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string> SnapshotJsonAsync(string db, long digestItemId)
    {
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT jsonb_build_object('title', title, 'company', company, 'url', url, 'salary_ranges', salary_ranges, 'reason', reason, 'gaps', gaps)::text FROM digest_items WHERE id = @id",
            connection);
        command.Parameters.AddWithValue("id", digestItemId);
        return Assert.IsType<string>(await command.ExecuteScalarAsync());
    }

    /// <summary>Composes a digest with the real composer for the seeded scores (profile version <see cref="Version"/>), guard open.</summary>
    private static async Task<ComposedDigest> ComposeAsync(string db)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(PrivateDataTestSettings.Open()).Build();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders());
        services.AddDbContext<OfferDbContext>(options => options.UseNpgsql(db));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new NamedHostEnvironment(Environments.Production));
        services.AddSingleton<IEnvironmentVariableReader>(FixedEnvironmentVariables.Staging());
        services.AddJobRadarDigest(configuration);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var profile = ProfileSnapshot.FromFile(ProfileParser.Parse("## CV summary\nA fictional engineer.\n\n## Must-haves\n- C#\n\n## Deal-breakers\n- skill: COBOL\n\n## Preferences\n- Small teams\n"), Version);
        return await provider.GetRequiredService<IDigestComposer>().ComposeAsync(profile, CancellationToken.None);
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri("https://localhost"),
        });

    /// <summary>
    /// The API as deployed (Production) with substituted staging markers and the flag, so the guard is open unless
    /// <paramref name="railway"/> says otherwise. <paramref name="principalEmail"/> makes every request carry a test-only
    /// authenticated principal with that verified email, set before the app's own pipeline.
    /// </summary>
    private static WebApplicationFactory<Program> CreateFactory(
        string connectionString,
        FakeGoogle google,
        SqlRecorder? sql = null,
        FixedEnvironmentVariables? railway = null,
        string? principalEmail = null,
        string? language = "en")
    {
        // The owner's stored language (as the header switch stores it); null leaves none, which means Polish.
        ChooseLanguage(connectionString, language);
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:JobRadar", connectionString);
            var settings = PrivateDataTestSettings.Open();
            settings["ConnectionStrings:JobRadar"] = connectionString;
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings)));
            builder.ConfigureTestServices(services =>
            {
                google.AttachTo(services);
                services.AddSingleton<IEnvironmentVariableReader>(railway ?? FixedEnvironmentVariables.Staging());
                if (sql is not null)
                {
                    services.ConfigureDbContext<OfferDbContext>(options => options.AddInterceptors(sql));
                }

                if (principalEmail is not null)
                {
                    services.AddSingleton<IStartupFilter>(new TestPrincipal(principalEmail));
                }
            });
        });
    }

    /// <summary>Stores <paramref name="language"/> ('en' or 'pl') as the owner's language, or nothing when null.</summary>
    private static void ChooseLanguage(string connectionString, string? language)
    {
        if (language is null)
        {
            return;
        }

        using var connection = new NpgsqlConnection(connectionString);
        connection.Open();
        using var command = new NpgsqlCommand(
            "INSERT INTO app_settings (id, language, updated_at) VALUES (1, @language, now()) ON CONFLICT (id) DO UPDATE SET language = EXCLUDED.language",
            connection);
        command.Parameters.AddWithValue("language", language);
        command.ExecuteNonQuery();
    }

    /// <summary>Signs every request in as an authenticated, verified <paramref name="email"/> that is not the owner.</summary>
    private sealed class TestPrincipal(string email) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("email", email), new Claim("email_verified", "true")], "Test"));
                return nextMiddleware(context);
            });
            next(app);
        };
    }

    /// <summary>Records the text of every database command an OfferDbContext runs.</summary>
    private sealed class SqlRecorder : DbCommandInterceptor
    {
        private readonly ConcurrentQueue<string> _commands = new();

        public IReadOnlyCollection<string> Commands => _commands.ToArray();

        public ConcurrentQueue<long[]> CvOfferIdParameters { get; } = new();

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            _commands.Enqueue(command.CommandText);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            _commands.Enqueue(command.CommandText);
            if (command.CommandText.Contains("cv_versions", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var parameter in command.Parameters.Cast<DbParameter>())
                {
                    if (parameter.Value is IReadOnlyCollection<long> ids)
                    {
                        CvOfferIdParameters.Enqueue(ids.ToArray());
                    }
                }
            }

            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            _commands.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            _commands.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
