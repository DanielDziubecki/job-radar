using System.Net;
using System.Resources;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Storage;

namespace JobRadar.Api.Tests.Application;

/// <summary>
/// #309: /offers/{id}/application in Polish. Every own text of the page comes from
/// Resources/Pages/Application/Index*.resx and IndexModel*.resx; the claims, the source labels, the chunks and the
/// letter are shown exactly as returned.
/// </summary>
public sealed partial class ApplicationPageTests
{
    private static readonly ResourceManager ViewTexts = new("JobRadar.Api.Resources.Pages.Application.Index", typeof(Program).Assembly);
    private static readonly ResourceManager ModelTexts = new("JobRadar.Api.Resources.Pages.Application.IndexModel", typeof(Program).Assembly);

    // ---- #309 AC2: the form in Polish -------------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishTheFormShowsPolishTextsAndNoEnglishOnes()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "pl");
        var offerId = await SeedOfferAsync(db, "Fictional Senior AI Engineer");
        await SeedMaterialAsync(db);
        using var chat = Answering();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, chat);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var get = await browser.GetAsync($"/offers/{offerId}/application");
        var page = WebUtility.HtmlDecode(await get.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        foreach (var polish in new[]
        {
            $"<title>{Pl("Title")}", $"{Pl("BackToDigest")}</a>", $"</span>{Pl("EyebrowForm")}</p>", $"<p class=\"lead\">{Pl("Lead")}</p>",
            $"<span class=\"tick-text\">{Pl("CoverLetterTick")}</span>", $"<span class=\"tick-hint\">{Pl("CoverLetterHint")}</span>",
            $"type=\"submit\">{Pl("PrepareButton")}</button>", $"{Pl("FootFirst")} · {Pl("FootNothingSent")}",
            $"id=\"usage-title\">{Pl("HowBuilt")}</span>", $"<dt>{Pl("FactSourcesTerm")}</dt><dd>{Pl("FactSources")}</dd>",
            $"<dt>{Pl("FactCheckedTerm")}</dt>", $"<dt>{Pl("FactNothingSentTerm")}</dt>", $"<dt>{Pl("FactPrivacyTerm")}</dt><dd>{Pl("FactPrivacy")}</dd>",
            "Przygotuj aplikację", "Jak to powstaje",
        })
        {
            Assert.Contains(polish, page, StringComparison.Ordinal);
        }

        var main = MainContent(page);
        foreach (var english in new[] { "Prepare application", "Also write a cover letter", "Takes a few seconds", "nothing is sent or stored", "How it's built", "Latest digest" })
        {
            Assert.DoesNotContain(english, main, StringComparison.Ordinal);
        }

        Assert.Empty(chat.Calls);
    }

    // ---- #309 AC3: the answered page in Polish; the claims and sources as returned ----------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishAnAnsweredPageShowsPolishHeadingsAndCountsAndTheClaimsAndSourcesAsReturned()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "pl");
        var offerId = await SeedOfferAsync(db, "Fictional Senior AI Engineer");
        await SeedApprovalAsync(db, allowance: 10);
        await SeedMaterialAsync(db);
        using var chat = Answering(withUngrounded: true);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, chat);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var post = await PrepareAsync(browser, offerId, coverLetter: true);
        var raw = await post.Content.ReadAsStringAsync();
        var page = WebUtility.HtmlDecode(raw);

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        foreach (var polish in new[]
        {
            $"</span>{Pl("EyebrowPrepared")}</p>", $"id=\"helper-title\">{Pl("YourApplication")}</p>",
            "<strong>Usunięto 2 twierdzenia:</strong> brak pasującego źródła",
            "</span>Dopasowanie <span class=\"part-count\">1 twierdzenie</span>",
            "</span>Punkty do rozmowy <span class=\"part-count\">1 punkt</span>",
            "</span>List motywacyjny <span class=\"part-count\">1 zdanie</span>",
            $"type=\"submit\">{Pl("PrepareAgainButton")}</button>", $"{Pl("FootAgain")} · {Pl("FootNothingSent")}",
            $"<p class=\"letter-note\">{Pl("LetterNote")}</p>", $"<span class=\"cites-label\">{Pl("Sources")}</span>",
            $"id=\"usage-title\">{Pl("HowBuilt")}</span>",
        })
        {
            Assert.Contains(polish, page, StringComparison.Ordinal);
        }

        Assert.Equal([(FitText, "CV §2 | Project: Fictional orca project")], ClaimsWithLabels(Section(raw, "fit-title")));
        Assert.Equal([(PointText, "Note: Fictional lynx note")], ClaimsWithLabels(Section(raw, "points-title")));
        Assert.Equal([(LetterText, "CV §2")], ClaimsWithLabels(Section(raw, "letter-title")));
        foreach (var chunkText in new[] { "Fictional: led the zebracluster migration of twelve services.", ProjectBody, NoteBody })
        {
            Assert.Matches(new Regex("<blockquote class=\"chunk\">.*?<p>[^<]*" + Regex.Escape(chunkText) + "</p>", RegexOptions.Singleline), page);
        }

        var main = MainContent(page);
        foreach (var english in new[] { "Fit summary", "Talking points", "Cover letter", "claims removed", "Prepare again", "Your application" })
        {
            Assert.DoesNotContain(english, main, StringComparison.Ordinal);
        }
    }

    // ---- #309 AC4: not enough material in Polish --------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishWithNoMaterialTheNotEnoughMaterialPanelIsPolish()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "pl");
        var offerId = await SeedOfferAsync(db, "Fictional Senior AI Engineer");
        await SeedApprovalAsync(db, allowance: 10);
        using var chat = Answering();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, chat);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var post = await PrepareAsync(browser, offerId, coverLetter: true);
        var page = WebUtility.HtmlDecode(await post.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        foreach (var polish in new[]
        {
            $"</span>{Pl("EyebrowNotEnough")}</p>", $"<span class=\"panel-label\">{Pl("NothingToCite")}</span>",
            $"<h2 id=\"empty-title\">{Pl("NotEnoughMaterialHeadline")}</h2>", $"<p>{Pl("NotEnoughText")}</p>",
            $"<a class=\"btn btn-primary\" href=\"/material\">{Pl("AddMaterial")}</a>", $"<a class=\"btn btn-quiet\" href=\"/cv\">{Pl("CheckCv")}</a>",
            $"id=\"usage-title\">{Pl("WhyEmpty")}</span>", $"<dt>{Pl("FactNoGuessTerm")}</dt><dd>{Pl("FactNoGuess")}</dd>",
            $"<dt>{Pl("FactGoodMaterialTerm")}</dt><dd>{Pl("FactGoodMaterial")}</dd>", "Za mało materiałów do tej oferty.",
        })
        {
            Assert.Contains(polish, page, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("class=\"claim\"", page, StringComparison.Ordinal);
        var main = MainContent(page);
        foreach (var english in new[] { NotEnoughMaterial, "Add material", "Check your CV", "Why it's empty", "Nothing to cite" })
        {
            Assert.DoesNotContain(english, main, StringComparison.Ordinal);
        }

        Assert.Empty(chat.Calls);
    }

    // ---- #309 AC5: the locked page in Polish ------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task InPolishWithTheGuardClosedGetAndPostShowThePolishLockedPageWith503And403AndCallNothing()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "pl");
        var offerId = await SeedOfferAsync(db, "Fictional Senior AI Engineer");
        await SeedMaterialAsync(db);
        using var chat = Answering();
        var embeddings = new FakeEmbeddingGenerator();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, chat, embeddings, railway: FixedEnvironmentVariables.Production());
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await LayoutTokenAsync(browser);

        using var get = await browser.GetAsync($"/offers/{offerId}/application");
        using var post = await browser.PostFormAsync($"/offers/{offerId}/application", [new("__RequestVerificationToken", token), new("CoverLetter", "true")]);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, get.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
        foreach (var page in new[] { WebUtility.HtmlDecode(await get.Content.ReadAsStringAsync()), WebUtility.HtmlDecode(await post.Content.ReadAsStringAsync()) })
        {
            foreach (var polish in new[]
            {
                $"</span>{Pl("EyebrowLocked")}</p>", $"<h1>{Pl("LockedHeadline")}</h1>", $"<p class=\"lead\">{Pl("LockedLead")}</p>",
                $"<span class=\"panel-label\">{Pl("LockedPanelLabel")}</span>", $"<h2 id=\"locked-title\">{Pl("LockedTitle")}</h2>",
                $"<p>{Pl("LockedText")}</p>", $"<div class=\"locked-box\">{Pl("LockedBox")}</div>",
                $"href=\"/digests/latest\">{Pl("BackButton")}</a>", $"id=\"usage-title\">{Pl("WhyLocked")}</span>",
                $"<dt>{Pl("FactWhereTerm")}</dt><dd>{Pl("FactWhere")}</dd>", $"<dt>{Pl("FactProductionTerm")}</dt><dd>{Pl("FactProduction")}</dd>",
                "Asystent zgłoszeń nie jest dostępny w tym środowisku.",
            })
            {
                Assert.Contains(polish, page, StringComparison.Ordinal);
            }

            Assert.DoesNotContain(LockedHeadline, page, StringComparison.Ordinal);
            Assert.DoesNotContain("<form class=\"prepare\"", page, StringComparison.Ordinal);
            Assert.DoesNotContain("class=\"claim\"", page, StringComparison.Ordinal);
            Assert.DoesNotContain(CvMarker, page, StringComparison.Ordinal);
            Assert.DoesNotContain(ProjectMarker, page, StringComparison.Ordinal);
            Assert.DoesNotContain(NoteMarker, page, StringComparison.Ordinal);
        }

        Assert.Empty(chat.Calls);
        Assert.Empty(embeddings.Calls);
    }

    // ---- #309 AC6: company not given and the salary period word in the owner's language -----------------------------

    [Theory]
    [InlineData("pl", "Nie podano firmy", "B2B 180–230 PLN/godz.; UoP 24000+ PLN/mies.")]
    [InlineData("en", "Company not given", "B2B 180–230 PLN/hour; UoP 24000+ PLN/month")]
    [Trait("Category", "Integration")]
    public async Task TheOfferLineShowsTheNotGivenCompanyAndTheSalaryPeriodInTheOwnersLanguage(string language, string company, string salary)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, language);
        var offerId = await SeedOfferAsync(
            db,
            "Fictional Senior AI Engineer",
            company: null,
            salaries: [new SalaryRange("B2B", 180m, 230m, "PLN", SalaryPeriod.Hour), new SalaryRange("UoP", 24000m, null, "PLN", SalaryPeriod.Month)]);
        using var chat = Answering();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, chat);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var get = await browser.GetAsync($"/offers/{offerId}/application");
        var page = WebUtility.HtmlDecode(await get.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.Equal(company, Text(ModelTexts, "CompanyNotGiven", language));
        Assert.Contains($"<span class=\"company company-none\">{company}</span>", page, StringComparison.Ordinal);
        Assert.Contains($"<span class=\"salary\">{salary}</span>", page, StringComparison.Ordinal);
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    /// <summary>The Polish text of the view's resource <paramref name="key"/>.</summary>
    private static string Pl(string key) => Text(ViewTexts, key, "pl");

    private static string Text(ResourceManager resources, string key, string language) =>
        resources.GetString(key, language == "pl" ? ProfileTexts.Polish : ProfileTexts.English)
        ?? throw new InvalidOperationException($"No resource '{key}'.");

    /// <summary>The page's own main content, without the shared layout (whose texts belong to #229).</summary>
    private static string MainContent(string page)
    {
        var start = page.IndexOf("<main", StringComparison.Ordinal);
        var end = page.IndexOf("</main>", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "the page has no <main>");
        return page[start..end];
    }

    /// <summary>The English text of the view's resource <paramref name="key"/>.</summary>
    private static string En(string key) => Text(ViewTexts, key, "en");
}
