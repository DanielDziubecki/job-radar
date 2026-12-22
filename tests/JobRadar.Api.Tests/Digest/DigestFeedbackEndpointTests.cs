using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Digest;
using JobRadar.Core.PrivateData;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace JobRadar.Api.Tests.Digest;

/// <summary>
/// The API's <c>GET /digest/feedback</c> endpoint against a real migrated Postgres database: owner only (401 signed out,
/// no redirect) and read-only (a valid link answers a confirmation page and writes nothing until the owner confirms).
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed partial class DigestFeedbackEndpointTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string HostileTitle = "Dev <Ops> & \"AI\"";
    private const string HostingDiagnostics = "Microsoft.AspNetCore.Hosting.Diagnostics";

    // Synthetic signing material, built at run time from parts; never a real one.
    private static readonly string Signer = string.Concat(Enumerable.Repeat("synthetic-feedback-signing-", 2)) + Guid.NewGuid().ToString("N");
    private static readonly string OtherSigner = string.Concat(Enumerable.Repeat("synthetic-other-signing-", 2)) + Guid.NewGuid().ToString("N");

    // Microsecond-aligned UTC instants, as Postgres stores them.
    private static readonly DateTimeOffset T1 = new(2026, 12, 17, 6, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset T2 = T1.AddMinutes(7).AddTicks(1234 * TimeSpan.TicksPerMicrosecond);

    // ---- AC2: signed out, a feedback link answers 401 with no redirect and writes nothing ---------------------

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASignedOutFeedbackRequestIs401WithNoLocationAndLeavesDigestFeedbackUnchanged(bool validToken)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        await SeedVoteAsync(db, item, "Down", T1);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        var token = validToken ? DigestLinkToken.Create(Signer, item, DigestVote.Up) : "not-a-valid-token";

        using var response = await browser.GetAsync(FeedbackPath(token));
        using var health = await browser.GetAsync("/health");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.True(response.Headers.CacheControl?.NoStore, "Cache-Control: no-store is missing");
        Assert.Empty(google.Requests);
        Assert.Equal([Row(item, "Down", T1)], await FeedbackRowsAsync(db));
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal("application/json", health.Content.Headers.ContentType?.MediaType);
    }

    // ---- #67 AC8: signed in, a valid link answers a confirmation page and writes nothing ------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASignedInValidThumbsUpLinkAnswersAConfirmationPageAndInsertsNoRatingForAnUnratedItem()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = DigestLinkToken.Create(Signer, item, DigestVote.Up);

        using var response = await browser.GetAsync(FeedbackPath(token));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.True(response.Headers.CacheControl?.NoStore, "Cache-Control: no-store is missing");
        Assert.Contains("Your <em>👍</em> is not recorded yet.", WebUtility.HtmlDecode(body), StringComparison.Ordinal);
        var form = ConfirmForm(body);
        Assert.Equal($"/digests/items/{item}/rating", form.Action);
        Assert.Equal("up", form.Vote);
        Assert.False(string.IsNullOrEmpty(form.Antiforgery));
        Assert.DoesNotContain(token, body, StringComparison.Ordinal);
        Assert.Empty(await FeedbackRowsAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASignedInValidThumbsDownLinkAnswersAConfirmationPageForThumbsDown()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var response = await browser.GetAsync(FeedbackPath(DigestLinkToken.Create(Signer, item, DigestVote.Down)));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Your <em>👎</em> is not recorded yet.", WebUtility.HtmlDecode(body), StringComparison.Ordinal);
        var form = ConfirmForm(body);
        Assert.Equal($"/digests/items/{item}/rating", form.Action);
        Assert.Equal("down", form.Vote);
        Assert.Empty(await FeedbackRowsAsync(db));
    }

    // ---- #230 AC8: in Polish every rating-link page shows only Polish own texts -------------------------------

    /// <summary>English own texts of the rating-link pages that must not appear once the owner chose Polish.</summary>
    private static readonly string[] EnglishFeedbackTexts =
    [
        "Rating link", "is not recorded yet", "This link came from a digest", "Rating to record", "Good fit", "Not for me",
        "Digest item #", "Record ", "Not now", "Why a confirmation", "Mail scanners", "Your tap", "Why the change",
        "A link should only ever show", "Back to home", "not valid", "not available right now", "Rating links ·",
    ];

    [Theory]
    [InlineData("up", "👍", "Pasuje")]
    [InlineData("down", "👎", "Nie dla mnie")]
    [Trait("Category", "Integration")]
    public async Task InPolishAValidRatingLinkAnswersAPolishConfirmationPageAndStoresNothing(string vote, string glyph, string choice)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, language: "pl");
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = DigestLinkToken.Create(Signer, item, vote == "up" ? DigestVote.Up : DigestVote.Down);

        using var response = await browser.GetAsync(FeedbackPath(token));
        var body = await response.Content.ReadAsStringAsync();
        var page = WebUtility.HtmlDecode(body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("<title>Linki do oceny · Job Radar</title>", page, StringComparison.Ordinal);
        Assert.Contains("Link do oceny · Czeka na Ciebie", page, StringComparison.Ordinal);
        Assert.Contains($"Twoje <em>{glyph}</em> nie jest jeszcze zapisane.", page, StringComparison.Ordinal);
        Assert.Contains($"tak jakbyś dotknął {glyph} w aplikacji.", page, StringComparison.Ordinal);
        Assert.Contains(">Ocena do zapisania</span>", page, StringComparison.Ordinal);
        Assert.Contains($"<h2 id=\"confirm-title\">{choice}</h2>", page, StringComparison.Ordinal);
        Assert.Contains($"Pozycja przeglądu #{item} · możesz ją później zmienić w przeglądzie", page, StringComparison.Ordinal);
        Assert.Contains($">Zapisz ocenę {glyph}</button>", page, StringComparison.Ordinal);
        Assert.Contains(">Nie teraz</a>", page, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Dlaczego potwierdzenie\"", page, StringComparison.Ordinal);
        Assert.Contains("sam link nigdy niczego nie zapisuje.", page, StringComparison.Ordinal);
        Assert.All(EnglishFeedbackTexts, english => Assert.DoesNotContain(english, page, StringComparison.Ordinal));
        var form = ConfirmForm(body);
        Assert.Equal($"/digests/items/{item}/rating", form.Action);
        Assert.Equal(vote, form.Vote);
        Assert.DoesNotContain(token, body, StringComparison.Ordinal);
        Assert.Empty(await FeedbackRowsAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishATamperedLinkIs400WithAPolishPageAndStoresNothing()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, language: "pl");
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var sent = Tamper(DigestLinkToken.Create(Signer, item, DigestVote.Up), item, "flipped")!;

        using var response = await browser.GetAsync(FeedbackPath(sent));
        var body = await response.Content.ReadAsStringAsync();
        var page = WebUtility.HtmlDecode(body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Link do oceny · Nieprawidłowy", page, StringComparison.Ordinal);
        Assert.Contains("<h1>Ten link do oceny jest nieprawidłowy.</h1>", page, StringComparison.Ordinal);
        Assert.Contains("Link został po drodze zmieniony albo ucięty.", page, StringComparison.Ordinal);
        AssertPolishWhyTheChange(page);
        Assert.All(EnglishFeedbackTexts, english => Assert.DoesNotContain(english, page, StringComparison.Ordinal));
        Assert.DoesNotContain(sent, body, StringComparison.Ordinal);
        Assert.Empty(await FeedbackRowsAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishABlankSigningKeyIs503WithAPolishPageAndStoresNothing()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, signer: string.Empty, language: "pl");
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var response = await browser.GetAsync(FeedbackPath(DigestLinkToken.Create(Signer, item, DigestVote.Up)));
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("Link do oceny · Niedostępny", page, StringComparison.Ordinal);
        Assert.Contains("<h1>Linki do oceny są teraz niedostępne.</h1>", page, StringComparison.Ordinal);
        Assert.Contains("To środowisko nie umie jeszcze sprawdzać linków do oceny.", page, StringComparison.Ordinal);
        AssertPolishWhyTheChange(page);
        Assert.All(EnglishFeedbackTexts, english => Assert.DoesNotContain(english, page, StringComparison.Ordinal));
        Assert.Empty(await FeedbackRowsAsync(db));
    }

    // ---- #230 AC10: in Polish, confirming a link stores the same row and answers the same 303 --------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishConfirmingTheLinksFormStoresTheRowAndRedirectsToTheItemsDigest()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        var digest = await DigestOfItemAsync(db, item);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, language: "pl");
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        using var page = await browser.GetAsync(FeedbackPath(DigestLinkToken.Create(Signer, item, DigestVote.Down)));
        var form = ConfirmForm(await page.Content.ReadAsStringAsync());

        using var confirm = await browser.PostFormAsync(form.Action, form.Fields);

        Assert.Equal(HttpStatusCode.SeeOther, confirm.StatusCode);
        Assert.Equal($"/digests/{digest}#o1", confirm.Headers.Location?.OriginalString);
        Assert.Equal([$"{item} Down"], await FeedbackVotesAsync(db));
    }

    private static void AssertPolishWhyTheChange(string page)
    {
        Assert.Contains(">Dlaczego ta zmiana</span>", page, StringComparison.Ordinal);
        Assert.Contains("Link ma tylko pokazywać, nigdy zapisywać.", page, StringComparison.Ordinal);
        Assert.Contains(">Wróć na stronę główną</a>", page, StringComparison.Ordinal);
    }

    // ---- #67 AC9: confirming stores the same row as an in-app click -------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ConfirmingTheLinksFormStoresTheSameRowAsAnInAppThumbsUpClickAndRedirectsToTheItemsDigest()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        var digest = await DigestOfItemAsync(db, item);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        using var page = await browser.GetAsync(FeedbackPath(DigestLinkToken.Create(Signer, item, DigestVote.Up)));
        var body = await page.Content.ReadAsStringAsync();
        var form = ConfirmForm(body);

        using var confirm = await browser.PostFormAsync(form.Action, form.Fields);
        var afterLink = await FeedbackVotesAsync(db);
        await ClearFeedbackAsync(db);
        using var latest = await browser.GetAsync("/digests/latest");
        var latestPage = await latest.Content.ReadAsStringAsync();
        using var click = await browser.PostFormAsync(
            $"/digests/items/{item}/rating", [new("__RequestVerificationToken", AntiforgeryToken(latestPage)), new("vote", "up")]);

        Assert.Equal(HttpStatusCode.SeeOther, confirm.StatusCode);
        Assert.Equal($"/digests/{digest}#o1", confirm.Headers.Location?.OriginalString);
        Assert.Equal([$"{item} Up"], afterLink);
        Assert.Equal(HttpStatusCode.SeeOther, click.StatusCode);
        Assert.Equal(afterLink, await FeedbackVotesAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASignedInValidThumbsUpLinkForAnItemRatedThumbsDownKeepsTheVoteAndItsTime()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        await SeedVoteAsync(db, item, "Down", T2);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var response = await browser.GetAsync(FeedbackPath(DigestLinkToken.Create(Signer, item, DigestVote.Up)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.True(response.Headers.CacheControl?.NoStore, "Cache-Control: no-store is missing");
        Assert.Equal([Row(item, "Down", T2)], await FeedbackRowsAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASignedInValidLinkForAnItemThatDoesNotExistStillAnswers200AndConfirmingItIs404()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var existing = await SeedItemAsync(db, HostileTitle);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var response = await browser.GetAsync(FeedbackPath(DigestLinkToken.Create(Signer, existing + 1000, DigestVote.Up)));
        var body = await response.Content.ReadAsStringAsync();
        var form = ConfirmForm(body);
        using var confirm = await browser.PostFormAsync(form.Action, form.Fields);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, confirm.StatusCode);
        Assert.Empty(await FeedbackRowsAsync(db));
    }

    // ---- AC9: tampered or missing tokens are rejected and store nothing -----------------------------------

    public static TheoryData<string> Tamperings => ["flipped", "truncated", "padded", "foreign-key", "missing"];

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(Tamperings))]
    public async Task ASignedInTamperedOrMissingTokenIsRejectedWith400AndChangesNoRating(string tampering)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var rated = await SeedItemAsync(db, HostileTitle);
        var unrated = await SeedItemAsync(db, "Synthetic Engineer");
        await SeedVoteAsync(db, rated, "Up", T1);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        foreach (var item in new[] { rated, unrated })
        {
            var valid = DigestLinkToken.Create(Signer, item, DigestVote.Down);
            var sent = Tamper(valid, item, tampering);

            using var response = await browser.GetAsync(sent is null ? "/digest/feedback" : FeedbackPath(sent));
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.StartsWith("text/html", response.Content.Headers.ContentType?.ToString(), StringComparison.Ordinal);
            Assert.True(response.Headers.CacheControl?.NoStore, "Cache-Control: no-store is missing");
            Assert.DoesNotContain(valid, body, StringComparison.Ordinal);
            if (sent is not null)
            {
                Assert.DoesNotContain(sent, body, StringComparison.Ordinal);
            }
        }

        Assert.Equal([Row(rated, "Up", T1)], await FeedbackRowsAsync(db));
    }

    // ---- AC9: a blank key gives 503, a short key stops startup -----------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithABlankSigningKeyTheApiStartsServesHealthAndAnswersASignedInFeedbackLinkWith503StoringNothing()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, signer: string.Empty);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var health = await browser.GetAsync("/health");
        using var response = await browser.GetAsync(FeedbackPath(DigestLinkToken.Create(Signer, item, DigestVote.Up)));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.True(response.Headers.CacheControl?.NoStore, "Cache-Control: no-store is missing");
        Assert.Contains("Rating links are not available right now.", body, StringComparison.Ordinal);
        Assert.Empty(await FeedbackRowsAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ANonBlankSigningKeyShorterThan32BytesStopsTheApiAtStartupNamingTheSettingButNotTheValue()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var shortKey = Signer[..31];
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, signer: shortKey);

        var error = Assert.Throws<OptionsValidationException>(() => factory.CreateClient());

        Assert.Contains("Digest:LinkSigningKey", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(shortKey, error.Message, StringComparison.Ordinal);
    }

    // ---- #67: the private-data guard no longer applies to rating links ----------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OnOneHostAValidLinkAnswersTheConfirmationPageWhetherTheGuardIsOpenOrClosedAndWritesNothing()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        await SeedVoteAsync(db, item, "Up", T1);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var configuration = factory.Services.GetRequiredService<IConfiguration>();
        var down = DigestLinkToken.Create(Signer, item, DigestVote.Down);

        using (var open = await browser.GetAsync(FeedbackPath(down)))
        {
            Assert.Equal(HttpStatusCode.OK, open.StatusCode);
            Assert.Contains("Your <em>👎</em> is not recorded yet.", WebUtility.HtmlDecode(await open.Content.ReadAsStringAsync()), StringComparison.Ordinal);
        }

        configuration[PrivateDataGuard.EnabledSetting] = "false";
        using (var closed = await browser.GetAsync(FeedbackPath(down)))
        {
            var body = await closed.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, closed.StatusCode);
            Assert.Equal("text/html; charset=utf-8", closed.Content.Headers.ContentType?.ToString());
            Assert.True(closed.Headers.CacheControl?.NoStore, "Cache-Control: no-store is missing");
            Assert.Contains("Your <em>👎</em> is not recorded yet.", WebUtility.HtmlDecode(body), StringComparison.Ordinal);
            var form = ConfirmForm(body);
            Assert.Equal($"/digests/items/{item}/rating", form.Action);
            Assert.Equal("down", form.Vote);
            Assert.DoesNotContain(down, body, StringComparison.Ordinal);
        }

        configuration[PrivateDataGuard.EnabledSetting] = "true";
        using (var reopened = await browser.GetAsync(FeedbackPath(down)))
        {
            Assert.Equal(HttpStatusCode.OK, reopened.StatusCode);
        }

        Assert.Equal([Row(item, "Up", T1)], await FeedbackRowsAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WhileTheGuardIsClosedATamperedLinkGets400AndAValidOneTheConfirmationPage()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var item = await SeedItemAsync(db, HostileTitle);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, railway: FixedEnvironmentVariables.Production());
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var tampered = Tamper(DigestLinkToken.Create(Signer, item, DigestVote.Down), item, "flipped") ?? string.Empty;

        using var response = await browser.GetAsync(FeedbackPath(tampered));
        using var valid = await browser.GetAsync(FeedbackPath(DigestLinkToken.Create(Signer, item, DigestVote.Up)));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("This rating link is not valid.", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        var form = ConfirmForm(await valid.Content.ReadAsStringAsync());
        Assert.Equal($"/digests/items/{item}/rating", form.Action);
        Assert.Equal("up", form.Vote);
        Assert.Empty(await FeedbackRowsAsync(db));
    }

    // ---- no token or key in logs or spans ------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LogsScopesAndSpansOfSignedInValidAndTamperedLinksAndTheirConfirmationCarryNoTokenKeyTitleOrReason()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var canary = TelemetryCanary.Create();
        var reason = $"Synthetic reason {canary}";
        var item = await SeedItemAsync(db, HostileTitle, snapshotReason: reason);
        var logs = new CollectingLoggerProvider();
        var spans = new InMemorySpans();
        await using var google = new FakeGoogle();
        // Provider-specific Trace rules win over provider-agnostic filters; the request URL must stay out anyway.
        await using var factory = CreateFactory(db, google, logs: logs, spans: spans, providerTrace: true);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var up = DigestLinkToken.Create(Signer, item, DigestVote.Up);
        var down = DigestLinkToken.Create(Signer, item, DigestVote.Down);
        var tampered = Tamper(DigestLinkToken.Create(Signer, item, DigestVote.Down), item, "flipped") ?? string.Empty;

        foreach (var (token, status) in new[] { (up, HttpStatusCode.OK), (down, HttpStatusCode.OK), (tampered, HttpStatusCode.BadRequest) })
        {
            using var response = await browser.GetAsync(FeedbackPath(token));
            Assert.Equal(status, response.StatusCode);
        }

        using (var page = await browser.GetAsync(FeedbackPath(up)))
        {
            var body = await page.Content.ReadAsStringAsync();
            var form = ConfirmForm(body);
            using var confirm = await browser.PostFormAsync(form.Action, form.Fields);
            Assert.Equal(HttpStatusCode.SeeOther, confirm.StatusCode);
        }

        await spans.WaitForAsync(_ => FeedbackServerSpans(spans).Count >= 4);
        await spans.WaitForAsync(s => s.Activity.Kind == ActivityKind.Server && s.Tag("url.path") == $"/digests/items/{item}/rating");

        Assert.Equal(4, FeedbackServerSpans(spans).Count);
        var rated = Assert.Single(logs.Entries, e => e.Category.EndsWith("RatingEndpoint", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, rated.Level);
        Assert.Equal(
            [$"DigestItemId={item}", "Vote=Up"],
            rated.State.Where(p => p.Key != "{OriginalFormat}").Select(p => $"{p.Key}={p.Value}").Order(StringComparer.Ordinal));
        Assert.Contains(logs.Entries, entry => entry.Scopes?.Any(scope => scope.Contains("/digest/feedback", StringComparison.Ordinal)) == true);
        string[] forbidden = [up, down, tampered, Signer, HostileTitle, canary.Value];
        foreach (var text in logs.Entries.SelectMany(e => e.AllText()))
        {
            Assert.All(forbidden, value => Assert.DoesNotContain(value, text, StringComparison.Ordinal));
        }

        foreach (var span in spans.Spans)
        {
            var texts = span.Activity.TagObjects.Select(t => $"{t.Key}={t.Value}")
                .Append(span.Activity.DisplayName)
                .Concat(span.Activity.Events.SelectMany(e => e.Tags.Select(t => $"{e.Name} {t.Key}={t.Value}")));
            foreach (var text in texts)
            {
                Assert.All(forbidden, value => Assert.DoesNotContain(value, text, StringComparison.Ordinal));
            }
        }
    }

    // ---- helpers ----------------------------------------------------------------------------------------

    private static List<CapturedSpan> FeedbackServerSpans(InMemorySpans spans) =>
        spans.Spans.Where(s => s.Activity.Kind == ActivityKind.Server && s.Tag("url.path") == "/digest/feedback").ToList();

    private static string FeedbackPath(string token) => $"/digest/feedback?token={token}";

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<value>[^\"]+)\"")]
    private static partial Regex AntiforgeryField();

    [GeneratedRegex("<form class=\"confirm-form\" method=\"post\" action=\"(?<action>[^\"]+)\">(?<inner>.*?)</form>", RegexOptions.Singleline)]
    private static partial Regex ConfirmFormPattern();

    [GeneratedRegex("<input type=\"hidden\" name=\"vote\" value=\"(?<vote>[^\"]+)\">")]
    private static partial Regex VoteField();

    [GeneratedRegex("<button[^>]*type=\"submit\"[^>]*>")]
    private static partial Regex SubmitButton();

    private static string AntiforgeryToken(string page) =>
        AntiforgeryField().Matches(page).Select(m => WebUtility.HtmlDecode(m.Groups["value"].Value)).LastOrDefault() ?? string.Empty;

    private sealed record ConfirmationForm(string Action, string Vote, string Antiforgery)
    {
        /// <summary>The fields a browser submits with this form: its own vote and antiforgery token, nothing else.</summary>
        public KeyValuePair<string, string>[] Fields => [new("__RequestVerificationToken", Antiforgery), new("vote", Vote)];
    }

    /// <summary>
    /// The page's one confirmation form, read only from inside that form: its action, its single vote field, its single
    /// antiforgery field (never the sign-out form's) and exactly one submit button. Fails if any of them is missing.
    /// </summary>
    private static ConfirmationForm ConfirmForm(string page)
    {
        var match = Assert.Single(ConfirmFormPattern().Matches(page));
        var inner = match.Groups["inner"].Value;
        var vote = Assert.Single(VoteField().Matches(inner)).Groups["vote"].Value;
        var antiforgery = WebUtility.HtmlDecode(Assert.Single(AntiforgeryField().Matches(inner)).Groups["value"].Value);
        Assert.Single(SubmitButton().Matches(inner));
        return new ConfirmationForm(WebUtility.HtmlDecode(match.Groups["action"].Value), vote, antiforgery);
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri("https://localhost"),
        });

    /// <summary>The token as sent after <paramref name="tampering"/>; null when no token parameter is sent.</summary>
    private static string? Tamper(string token, long item, string tampering) => tampering switch
    {
        "flipped" => token[..10] + (token[10] == 'A' ? 'B' : 'A') + token[11..],
        "truncated" => token[..^1],
        "padded" => token + "=",
        "foreign-key" => DigestLinkToken.Create(OtherSigner, item, DigestVote.Down),
        "missing" => null,
        _ => throw new ArgumentOutOfRangeException(nameof(tampering)),
    };

    private static string Row(long item, string vote, DateTimeOffset at) =>
        $"{item} {vote} {at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.ffffff", CultureInfo.InvariantCulture)}";

    private static WebApplicationFactory<Program> CreateFactory(
        string connectionString,
        FakeGoogle google,
        string? signer = null,
        CollectingLoggerProvider? logs = null,
        InMemorySpans? spans = null,
        bool providerTrace = false,
        FixedEnvironmentVariables? railway = null,
        string? language = "en")
    {
        // The owner's stored language (as the header switch stores it); null leaves none, which means Polish.
        ChooseLanguage(connectionString, language);
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            // A deployed (non-Development) API whose substituted process environment marks Railway staging, with the
            // flag on: the private-data guard is open unless a test closes it.
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:JobRadar", connectionString);
            var settings = PrivateDataTestSettings.Open();
            settings["ConnectionStrings:JobRadar"] = connectionString;
            settings["Digest:LinkSigningKey"] = signer ?? Signer;
            settings["Digest:FeedbackBaseUrl"] = string.Empty;
            if (providerTrace)
            {
                var provider = typeof(CollectingLoggerProvider).FullName;
                settings[$"Logging:{provider}:LogLevel:Default"] = "Trace";
                settings[$"Logging:{provider}:LogLevel:{HostingDiagnostics}"] = "Trace";
                settings[$"Logging:LogLevel:{HostingDiagnostics}"] = "Trace";
            }

            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings)));
            builder.ConfigureLogging(logging =>
            {
                logging.AddProvider(logs ?? new CollectingLoggerProvider()).SetMinimumLevel(LogLevel.Trace);
                if (providerTrace)
                {
                    logging.AddFilter<CollectingLoggerProvider>(HostingDiagnostics, LogLevel.Trace);
                    logging.AddFilter<CollectingLoggerProvider>(null, LogLevel.Trace);
                }
            });
            builder.ConfigureTestServices(services =>
            {
                google.AttachTo(services);
                services.AddSingleton<IEnvironmentVariableReader>(railway ?? FixedEnvironmentVariables.Staging());
                spans?.AttachTo(services);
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

    /// <summary>
    /// Seeds a raw offer, its offer titled <paramref name="title"/>, a digest and one item; returns the item id. With
    /// <paramref name="snapshotReason"/> the item gets a full snapshot (that title and reason), otherwise none.
    /// </summary>
    private static async Task<long> SeedItemAsync(string connectionString, string title, long? id = null, string? snapshotReason = null)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        var externalId = $"x-{Guid.NewGuid():N}";
        await using var command = new NpgsqlCommand(
            """
            WITH raw AS (
                INSERT INTO raw_offers (source, external_id, fetched_at, payload, content_hash)
                VALUES ('fixture', @external, now(), 'Made-up offer for tests.', repeat('a', 64)) RETURNING id),
            offer AS (
                INSERT INTO offers (raw_offer_id, title, url, contract_types, locations, required_skills, nice_to_have_skills)
                SELECT id, @title, 'https://example.test/' || @external, '{B2B}', '{}', '{C#}', '{}' FROM raw RETURNING id),
            digest AS (
                INSERT INTO digests (composed_at, profile_version, offer_count) VALUES (now(), repeat('c', 64), 1) RETURNING id)
            INSERT INTO digest_items (id, digest_id, offer_id, position, score, title, company, url, salary_ranges, reason, gaps)
            SELECT coalesce(@id, nextval(pg_get_serial_sequence('digest_items', 'id'))), digest.id, offer.id, 1, 80,
                   CASE WHEN @reason IS NULL THEN NULL ELSE @title END,
                   CASE WHEN @reason IS NULL THEN NULL ELSE 'Acme Synthetic' END,
                   CASE WHEN @reason IS NULL THEN NULL ELSE 'https://example.test/' || @external END,
                   CASE WHEN @reason IS NULL THEN NULL ELSE '[]'::jsonb END,
                   @reason,
                   CASE WHEN @reason IS NULL THEN NULL ELSE '{}'::text[] END
              FROM digest, offer RETURNING id;
            """,
            connection);
        command.Parameters.AddWithValue("external", externalId);
        command.Parameters.AddWithValue("title", title);
        command.Parameters.Add(new NpgsqlParameter("reason", NpgsqlTypes.NpgsqlDbType.Text) { Value = snapshotReason is { } r ? r : DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("id", NpgsqlTypes.NpgsqlDbType.Bigint) { Value = id is { } value ? value : DBNull.Value });
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task SeedVoteAsync(string connectionString, long item, string vote, DateTimeOffset at)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO digest_feedback (digest_item_id, vote, recorded_at) VALUES (@item, @vote, @at)", connection);
        command.Parameters.AddWithValue("item", item);
        command.Parameters.AddWithValue("vote", vote);
        command.Parameters.AddWithValue("at", at);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> DigestOfItemAsync(string connectionString, long item)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT digest_id FROM digest_items WHERE id = @item", connection);
        command.Parameters.AddWithValue("item", item);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task<List<string>> FeedbackVotesAsync(string connectionString) =>
        (await FeedbackRowsAsync(connectionString)).Select(row => string.Join(' ', row.Split(' ')[..2])).ToList();

    private static async Task ClearFeedbackAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("DELETE FROM digest_feedback", connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<string>> FeedbackRowsAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT digest_item_id || ' ' || vote || ' ' || to_char(recorded_at AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US')
              FROM digest_feedback ORDER BY digest_item_id
            """,
            connection);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }
}
