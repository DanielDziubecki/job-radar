using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Cv;
using JobRadar.Core.Llm;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JobRadar.Api.Tests.Application;

/// <summary>
/// #141: GET and POST /offers/{id}/application through the app's real routes against Postgres, with the real
/// ApplicationHelper, MaterialIndexer and MaterialRetriever, a fake embedding generator and a scripted chat client
/// that cites the chunk ids it is sent. Covers the form, the answered page with sources, the cover-letter switch,
/// removed claims, the not-enough-material, locked and unknown-offer states, auth and content-free telemetry.
/// All text is fictional.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed partial class ApplicationPageTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string EmbeddingModel = "fake/embed";
    private const string LockedHeadline = "The application helper is not available in this environment.";
    private const string NotEnoughMaterial = "Not enough material for this offer.";
    private const string CvMarker = "zebracluster";
    private const string ProjectMarker = "orcapipeline";
    private const string NoteMarker = "lynxmentor";
    private const string FitText = "You led zebracluster and orcapipeline work end to end.";
    private const string PointText = "Mention your lynxmentor sessions with juniors.";
    private const string LetterText = "I bring hands-on zebracluster experience to your team.";
    private const string NoCitationText = "Removed claim without any citation.";
    private const string UnknownChunkText = "Removed claim citing an unknown zebracluster chunk.";
    private static readonly string[] UnknownChunkIds = ["999999999"];
    private static readonly DateTimeOffset At = new(2026, 12, 20, 8, 0, 0, TimeSpan.Zero);

    /// <summary>The environment the test host binds approvals to (its RAILWAY_ENVIRONMENT_NAME setting).</summary>
    private const string ApprovalEnvironment = "staging";

    // The first CV paragraph is long enough that the marker paragraph becomes the CV's second chunk ('CV §2').
    private static readonly string CvText =
        "Fictional Anna Nowak, senior .NET engineer. " + string.Join(' ', Enumerable.Range(0, 90).Select(i => $"cvword{i:D4}"))
        + "\n\nFictional: led the zebracluster migration of twelve services.";

    private const string ProjectBody = "Fictional project: built the orcapipeline ingestion worker.";
    private const string NoteBody = "Fictional note: runs lynxmentor sessions for two juniors.";

    // ---- AC2: GET shows the offer and the unticked form; nothing is generated --------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheOwnerOpensTheApplicationPageAndSeesTheOfferAndAnUntickedCoverLetterForm()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        var offerId = await SeedOfferAsync(db, "Fictional Senior AI Engineer");
        await SeedMaterialAsync(db);
        using var chat = Answering();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, chat);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var get = await browser.GetAsync($"/offers/{offerId}/application");
        var page = await get.Content.ReadAsStringAsync();
        var form = PrepareForm().Match(page);

        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.Contains("<h1 class=\"offer-title\">Fictional Senior AI Engineer</h1>", page, StringComparison.Ordinal);
        Assert.True(form.Success, "the page has no prepare form");
        Assert.Equal($"/offers/{offerId}/application", form.Groups["action"].Value);
        Assert.False(string.IsNullOrEmpty(FormToken(form.Groups["body"].Value)), "the prepare form carries no antiforgery token");
        Assert.Contains("<input type=\"checkbox\" id=\"cover\" name=\"CoverLetter\" value=\"true\">", form.Value, StringComparison.Ordinal);
        Assert.Contains("<button class=\"btn btn-primary\" type=\"submit\">Prepare application</button>", form.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"helper\"", page, StringComparison.Ordinal);
        foreach (var english in new[] { "</span>Application · Not prepared yet</p>", "<span class=\"tick-text\">Also write a cover letter</span>", "Takes a few seconds · nothing is sent or stored", "← Latest digest</a>" })
        {
            Assert.Contains(english, page, StringComparison.Ordinal);
        }

        Assert.Contains("id=\"usage-title\">How it's built</span>", WebUtility.HtmlDecode(page), StringComparison.Ordinal);
        Assert.Empty(chat.Calls);
    }

    // ---- AC3: a ticked submit shows three sections, each claim with labelled, expandable sources -------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ATickedSubmitShowsFitTalkingPointsAndCoverLetterEachClaimWithItsLabelledSources()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        var offerId = await SeedOfferAsync(db, "Fictional Senior AI Engineer");
        await SeedApprovalAsync(db, allowance: 10);
        await SeedMaterialAsync(db);
        using var chat = Answering();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, chat);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var post = await PrepareAsync(browser, offerId, coverLetter: true);
        var page = await post.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        var fit = Section(page, "fit-title");
        var points = Section(page, "points-title");
        var letter = Section(page, "letter-title");
        Assert.Equal([(FitText, "CV §2 | Project: Fictional orca project")], ClaimsWithLabels(fit));
        Assert.Equal([(PointText, "Note: Fictional lynx note")], ClaimsWithLabels(points));
        Assert.Equal([(LetterText, "CV §2")], ClaimsWithLabels(letter));
        foreach (var (section, chunkText) in new[] { (fit, "Fictional: led the zebracluster migration of twelve services."), (fit, ProjectBody), (points, NoteBody), (letter, "Fictional: led the zebracluster migration of twelve services.") })
        {
            Assert.Matches(new Regex("<details class=\"cite\">.*?<blockquote class=\"chunk\">.*?<p>[^<]*" + Regex.Escape(chunkText) + "</p>.*?</details>", RegexOptions.Singleline), section);
        }

        Assert.Contains("name=\"CoverLetter\" value=\"true\" checked>", page, StringComparison.Ordinal);
        foreach (var english in new[] { "</span>Fit summary <span class=\"part-count\">1 claim</span>", "</span>Talking points <span class=\"part-count\">1 point</span>", "</span>Cover letter <span class=\"part-count\">1 sentence</span>", "type=\"submit\">Prepare again</button>", "</span>Application · Prepared</p>" })
        {
            Assert.Contains(english, page, StringComparison.Ordinal);
        }

        var call = Assert.Single(chat.Calls);
        Assert.True(JsonNode.Parse(UserMessage(call))!["include_cover_letter"]!.GetValue<bool>());
    }

    // ---- AC4: an unticked submit asks for no letter and shows no cover-letter section ------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnUntickedSubmitAsksForNoLetterAndShowsOnlyTheFitSummaryAndTalkingPoints()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        var offerId = await SeedOfferAsync(db, "Fictional Senior AI Engineer");
        await SeedApprovalAsync(db, allowance: 10);
        await SeedMaterialAsync(db);
        using var chat = Answering();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, chat);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var post = await PrepareAsync(browser, offerId, coverLetter: false);
        var page = await post.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        var call = Assert.Single(chat.Calls);
        Assert.False(JsonNode.Parse(UserMessage(call))!["include_cover_letter"]!.GetValue<bool>());
        Assert.Contains(FitText, Section(page, "fit-title"), StringComparison.Ordinal);
        Assert.Contains(PointText, Section(page, "points-title"), StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"letter-title\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain(LetterText, page, StringComparison.Ordinal);
        Assert.DoesNotContain("claims removed", page, StringComparison.Ordinal);
    }

    // ---- AC5: removed claims are never shown, only counted ---------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ClaimsTheValidatorRemovesAreNotShownAndThePageSaysHowManyWereRemoved()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        var offerId = await SeedOfferAsync(db, "Fictional Senior AI Engineer");
        await SeedApprovalAsync(db, allowance: 10);
        await SeedMaterialAsync(db);
        using var chat = Answering(withUngrounded: true);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, chat);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var post = await PrepareAsync(browser, offerId, coverLetter: false);
        var page = await post.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Contains("<strong>2 claims removed:</strong> no matching source", page, StringComparison.Ordinal);
        Assert.DoesNotContain(NoCitationText, page, StringComparison.Ordinal);
        Assert.DoesNotContain(UnknownChunkText, page, StringComparison.Ordinal);
        Assert.Contains(FitText, page, StringComparison.Ordinal);
    }

    // ---- AC6: a closed guard shows the locked page, 503 on GET and 403 on POST, and calls nothing ------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithTheGuardClosedGetAndPostShowTheLockedStateWith503And403AndNoModelIsCalled()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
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
        foreach (var page in new[] { await get.Content.ReadAsStringAsync(), await post.Content.ReadAsStringAsync() })
        {
            Assert.Equal(LockedHeadline, En("LockedHeadline"));
            Assert.Contains(LockedHeadline, page, StringComparison.Ordinal);
            Assert.DoesNotContain("<form class=\"prepare\"", page, StringComparison.Ordinal);
            Assert.DoesNotContain("class=\"claim\"", page, StringComparison.Ordinal);
            Assert.DoesNotContain(CvMarker, page, StringComparison.Ordinal);
            Assert.DoesNotContain(ProjectMarker, page, StringComparison.Ordinal);
            Assert.DoesNotContain(NoteMarker, page, StringComparison.Ordinal);
        }

        Assert.Empty(chat.Calls);
        Assert.Empty(embeddings.Calls);
    }

    // ---- AC7: with no material the page says so and links to /material ----------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithNoMaterialStoredASubmitSaysNotEnoughMaterialAndLinksToTheMaterialPage()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        var offerId = await SeedOfferAsync(db, "Fictional Senior AI Engineer");
        await SeedApprovalAsync(db, allowance: 10);
        using var chat = Answering();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, chat);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var post = await PrepareAsync(browser, offerId, coverLetter: true);
        var page = await post.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Equal(NotEnoughMaterial, En("NotEnoughMaterialHeadline"));
        Assert.Contains(NotEnoughMaterial, page, StringComparison.Ordinal);
        Assert.Contains("<a class=\"btn btn-primary\" href=\"/material\">Add material</a>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"part ", page, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"claim\"", page, StringComparison.Ordinal);
        Assert.Empty(chat.Calls);
    }

    // ---- AC8: an unknown offer answers 404 on GET and POST ---------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnUnknownOfferIdAnswers404OnGetAndPostWithoutCallingTheModel()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        var offerId = await SeedOfferAsync(db, "Fictional Senior AI Engineer");
        await SeedMaterialAsync(db);
        using var chat = Answering();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, chat);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await PrepareTokenAsync(browser, offerId);
        var unknown = offerId + 1000;

        using var get = await browser.GetAsync($"/offers/{unknown}/application");
        using var post = await browser.PostFormAsync($"/offers/{unknown}/application", [new("__RequestVerificationToken", token), new("CoverLetter", "true")]);

        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
        Assert.Empty(chat.Calls);
    }

    // ---- AC9: anonymous and non-owner requests go to sign-in, and nothing is generated -----------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnAnonymousRequestIsSentToSignInAndANonOwnerIsDeniedWithoutCallingTheModel()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        var offerId = await SeedOfferAsync(db, "Fictional Senior AI Engineer");
        await SeedMaterialAsync(db);
        using var chat = Answering();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, chat);
        var anonymous = new TestBrowser(CreateClient(factory));
        var stranger = new TestBrowser(CreateClient(factory));
        var run = await GoogleSignIn.RunAsync(stranger, google, "stranger@example.test");
        using var callback = run.Callback;
        var path = $"/offers/{offerId}/application";

        using var anonymousGet = await anonymous.GetAsync(path);
        using var anonymousPost = await anonymous.PostFormAsync(path, [new("CoverLetter", "true")]);
        using var strangerGet = await stranger.GetAsync(path);
        using var strangerPost = await stranger.PostFormAsync(path, [new("CoverLetter", "true")]);

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/denied", callback.Headers.Location?.OriginalString);
        Assert.False(stranger.Cookies.ContainsKey("JobRadar.Auth"), "the non-owner's sign-in issued the auth cookie");
        foreach (var response in new[] { anonymousGet, anonymousPost, strangerGet, strangerPost })
        {
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal($"/signin?ReturnUrl=%2Foffers%2F{offerId}%2Fapplication", response.Headers.Location?.OriginalString);
        }

        Assert.Empty(chat.Calls);
    }

    // ---- AC10: nothing can be sent from the page, and no claim or chunk text reaches logs or spans -----------------

    [Theory]
    [InlineData("en")]
    [InlineData("pl")]
    [Trait("Category", "Integration")]
    public async Task AnAnsweredPageHasNoSendActionAndItsLogsAndSpansCarryNoClaimOrChunkText(string language)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, language);
        var chunkCanary = TelemetryCanary.Create();
        var claimCanary = TelemetryCanary.Create();
        var offerId = await SeedOfferAsync(db, "Fictional Senior AI Engineer");
        await SeedApprovalAsync(db, allowance: 10);
        await SeedMaterialAsync(db, projectBody: $"{ProjectBody} {chunkCanary.Value}");
        using var chat = Answering(extraFitText: claimCanary.Value);
        var logs = new CollectingLoggerProvider();
        var spans = new InMemorySpans();
        await using var google = new FakeGoogle();
        string page;
        await using (var factory = CreateFactory(db, google, chat, logs: logs, spans: spans))
        {
            var browser = new TestBrowser(CreateClient(factory));
            await GoogleSignIn.SignInOwnerAsync(browser, google);
            using var post = await PrepareAsync(browser, offerId, coverLetter: true);
            page = await post.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, post.StatusCode);
            await spans.WaitForAsync(s => s.Activity.Kind == ActivityKind.Server
                && s.Activity.GetTagItem("http.request.method") as string == "POST");
        }

        // The page really showed both canaries, so their absence below is meaningful.
        Assert.Contains(chunkCanary.Value, page, StringComparison.Ordinal);
        Assert.Contains(claimCanary.Value, page, StringComparison.Ordinal);
        var forms = FormTag().Matches(page).Select(m => m.Value).ToList();
        Assert.Equal(3, forms.Count);
        Assert.Contains(forms, f => f.Contains("class=\"prepare\"", StringComparison.Ordinal) && f.Contains($"action=\"/offers/{offerId}/application\"", StringComparison.Ordinal));
        Assert.Contains(forms, f => f.Contains("action=\"/signout\"", StringComparison.Ordinal));
        Assert.Contains(forms, f => f.Contains("action=\"/language\"", StringComparison.Ordinal));
        Assert.DoesNotContain("mailto:", page, StringComparison.OrdinalIgnoreCase);

        Assert.Contains(logs.Entries, e => e.Message.StartsWith("application prepared: status Answered", StringComparison.Ordinal));
        Assert.Contains(spans.Spans, s => s.Activity.DisplayName == JobRadar.Core.Grounding.ApplicationHelper.SpanName);
        foreach (var canary in new[] { chunkCanary, claimCanary })
        {
            Assert.DoesNotContain(logs.Entries, e => e.AllText().Any(t => t.Contains(canary.Value, StringComparison.Ordinal)));
            Assert.DoesNotContain(spans.Spans, s => SpanText(s.Activity).Any(t => t.Contains(canary.Value, StringComparison.Ordinal)));
        }
    }

    // ---- #297 AC6–AC12: the monthly submit allowance ----------------------------------------------------------------

    private const string AllowanceHeadlineEn = "The monthly allowance is used up or not approved.";
    private const string AllowanceHeadlinePl = "Miesięczny limit jest wyczerpany albo niezatwierdzony.";

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UnderTheAllowanceAPostMakesOneModelCallAndCountsOneSubmitAtTheCurrentTime()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offerId = await SeedOfferAsync(db, "Fictional Senior AI Engineer");
        await SeedMaterialAsync(db);
        await SeedApprovalAsync(db, allowance: 2);
        await SeedSubmitAsync(db, DateTimeOffset.UtcNow.AddDays(-3));
        using var chat = Answering();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, chat);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var before = DateTimeOffset.UtcNow;

        using var post = await PrepareAsync(browser, offerId, coverLetter: false);
        var page = await post.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Single(chat.Calls);
        Assert.Contains(FitText, Section(page, "fit-title"), StringComparison.Ordinal);
        var submits = await SubmitTimesAsync(db);
        Assert.Equal(2, submits.Count);
        Assert.InRange(submits[^1], before.AddSeconds(-1), DateTimeOffset.UtcNow.AddSeconds(1));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SourceFilterUsesDoNotCountTowardTheHelperAllowance()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offerId = await SeedOfferAsync(db, "Fictional Senior AI Engineer");
        await SeedMaterialAsync(db);
        await SeedApprovalAsync(db, allowance: 1);
        await SourceFilterAllowanceSeeds.SeedUsesAsync(db, UsageKinds.SourceFilter, 5);
        using var chat = Answering();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, chat);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var post = await PrepareAsync(browser, offerId, coverLetter: false);

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Single(chat.Calls);
        Assert.Equal(1, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.ApplicationHelper));
        Assert.Equal(5, await SourceFilterAllowanceSeeds.UsesAsync(db, UsageKinds.SourceFilter));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASubmitWhoseModelCallThrowsIsStillCounted()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offerId = await SeedOfferAsync(db, "Fictional Senior AI Engineer");
        await SeedMaterialAsync(db);
        await SeedApprovalAsync(db, allowance: 5);
        using var chat = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Throw(new HttpRequestException("fictional outage")));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, chat);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        var token = await PrepareTokenAsync(browser, offerId);

        // The test server passes the unhandled exception of the call through to the caller.
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            browser.PostFormAsync($"/offers/{offerId}/application", [new("__RequestVerificationToken", token)]));

        Assert.Single(chat.Calls);
        Assert.Single(await SubmitTimesAsync(db));
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("en", AllowanceHeadlineEn, "Back to the digest")]
    [InlineData("pl", AllowanceHeadlinePl, "Wróć do zestawienia")]
    public async Task OnceTheThirtyOneDayCountReachesTheAllowanceAPostCallsNoModelAndSaysSoInTheCurrentLanguage(
        string language, string headline, string back)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offerId = await SeedOfferAsync(db, "Fictional Senior AI Engineer");
        await SeedMaterialAsync(db);
        await SeedLanguageAsync(db, language);
        await SeedApprovalAsync(db, allowance: 2);
        await SeedSubmitAsync(db, DateTimeOffset.UtcNow.AddDays(-32));
        await SeedSubmitAsync(db, DateTimeOffset.UtcNow.AddDays(-30));
        await SeedSubmitAsync(db, DateTimeOffset.UtcNow.AddHours(-1));
        using var chat = Answering();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, chat);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var post = await PrepareAsync(browser, offerId, coverLetter: false);
        var page = await post.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Contains($"<h2 id=\"allowance-title\">{headline}</h2>", page, StringComparison.Ordinal);
        Assert.Contains(back, page, StringComparison.Ordinal);
        Assert.Contains("<h1 class=\"offer-title\">Fictional Senior AI Engineer</h1>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<form class=\"prepare\"", page, StringComparison.Ordinal);
        Assert.Empty(chat.Calls);
        Assert.Equal(3, (await SubmitTimesAsync(db)).Count);
    }

    // ---- #300 AC8: only application_helper uses count against the helper allowance --------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MarketQuestionUsesDoNotCountAgainstTheHelperAllowanceAndASubmitAddsOneApplicationHelperUse()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offerId = await SeedOfferAsync(db, "Fictional Senior AI Engineer");
        await SeedMaterialAsync(db);
        await SeedLanguageAsync(db, "en");
        await SeedApprovalAsync(db, allowance: 2);
        await SeedSubmitAsync(db, DateTimeOffset.UtcNow.AddHours(-2), UsageKinds.MarketQuestion);
        await SeedSubmitAsync(db, DateTimeOffset.UtcNow.AddHours(-1), UsageKinds.MarketQuestion);
        await SeedSubmitAsync(db, DateTimeOffset.UtcNow.AddHours(-1));
        using var chat = Answering();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, chat);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var post = await PrepareAsync(browser, offerId, coverLetter: false);
        var page = await post.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.DoesNotContain(AllowanceHeadlineEn, page, StringComparison.Ordinal);
        Assert.Contains(FitText, Section(page, "fit-title"), StringComparison.Ordinal);
        Assert.Single(chat.Calls);
        await using var context = PostgresContainerFixture.NewContext(db);
        var kinds = await context.ApplicationHelperSubmits.AsNoTracking().OrderBy(s => s.Id).Select(s => s.Kind).ToListAsync();
        Assert.Equal([UsageKinds.MarketQuestion, UsageKinds.MarketQuestion, UsageKinds.ApplicationHelper, UsageKinds.ApplicationHelper], kinds);
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("none")]
    [InlineData("expired")]
    [InlineData("other-environment")]
    [InlineData("null-allowance")]
    public async Task WithoutAValidApprovalThatHasAHelperAllowanceAPostCallsNoModelAndCountsNothing(string approval)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offerId = await SeedOfferAsync(db, "Fictional Senior AI Engineer");
        await SeedMaterialAsync(db);
        await SeedLanguageAsync(db, "en");
        switch (approval)
        {
            case "expired":
                await SeedApprovalAsync(db, allowance: 10, createdAt: DateTimeOffset.UtcNow.AddDays(-31));
                break;
            case "other-environment":
                await SeedApprovalAsync(db, allowance: 10, environment: "production");
                break;
            case "null-allowance":
                await SeedApprovalAsync(db, allowance: null);
                break;
        }

        using var chat = Answering();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, chat);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var post = await PrepareAsync(browser, offerId, coverLetter: false);
        var page = await post.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Contains(AllowanceHeadlineEn, page, StringComparison.Ordinal);
        Assert.Empty(chat.Calls);
        Assert.Empty(await SubmitTimesAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheNewestOfSeveralValidApprovalsSetsTheAllowance()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offerId = await SeedOfferAsync(db, "Fictional Senior AI Engineer");
        await SeedMaterialAsync(db);
        await SeedLanguageAsync(db, "en");
        await SeedApprovalAsync(db, allowance: 10, createdAt: DateTimeOffset.UtcNow.AddDays(-2));
        await SeedApprovalAsync(db, allowance: 1, createdAt: DateTimeOffset.UtcNow.AddDays(-1));
        using var chat = Answering();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, chat);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var first = await PrepareAsync(browser, offerId, coverLetter: false);
        using var second = await PrepareAsync(browser, offerId, coverLetter: false);

        Assert.DoesNotContain(AllowanceHeadlineEn, await first.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Contains(AllowanceHeadlineEn, await second.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Single(chat.Calls);
        Assert.Single(await SubmitTimesAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ALockedGuardOrAnUnknownOfferCountsNoSubmitAndCallsNoModel()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offerId = await SeedOfferAsync(db, "Fictional Senior AI Engineer");
        await SeedMaterialAsync(db);
        await SeedApprovalAsync(db, allowance: 10);
        using var chat = Answering();
        await using var google = new FakeGoogle();
        await using (var factory = CreateFactory(db, google, chat))
        {
            var browser = new TestBrowser(CreateClient(factory));
            await GoogleSignIn.SignInOwnerAsync(browser, google);
            var token = await PrepareTokenAsync(browser, offerId);
            using var unknown = await browser.PostFormAsync($"/offers/{offerId + 1000}/application", [new("__RequestVerificationToken", token)]);
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }

        await using (var locked = CreateFactory(db, google, chat, railway: FixedEnvironmentVariables.Production()))
        {
            var browser = new TestBrowser(CreateClient(locked));
            await GoogleSignIn.SignInOwnerAsync(browser, google);
            var token = await LayoutTokenAsync(browser);
            using var post = await browser.PostFormAsync($"/offers/{offerId}/application", [new("__RequestVerificationToken", token)]);
            Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
        }

        Assert.Empty(chat.Calls);
        Assert.Empty(await SubmitTimesAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithTheSchemaNotReadyAPostAnswers503AndCountsNoSubmit()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var offerId = await SeedOfferAsync(db, "Fictional Senior AI Engineer");
        await SeedApprovalAsync(db, allowance: 10);
        // A pending migration before the host's first readiness check: the history no longer lists the newest one.
        await ExecuteSqlAsync(db, "DELETE FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = (SELECT max(\"MigrationId\") FROM \"__EFMigrationsHistory\");");
        using var chat = Answering();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, chat);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await LayoutTokenAsync(browser);

        using var post = await browser.PostFormAsync($"/offers/{offerId}/application", [new("__RequestVerificationToken", token)]);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, post.StatusCode);
        Assert.Empty(chat.Calls);
        Assert.Empty(await SubmitTimesAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARefusedPostLogsOnlyItsReasonAndNoMaterialOrClaimText()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var canary = TelemetryCanary.Create();
        var offerId = await SeedOfferAsync(db, "Fictional Senior AI Engineer");
        await SeedMaterialAsync(db, projectBody: $"{ProjectBody} {canary.Value}");
        using var chat = Answering(extraFitText: canary.Value);
        var logs = new CollectingLoggerProvider();
        var spans = new InMemorySpans();
        await using var google = new FakeGoogle();
        await using (var factory = CreateFactory(db, google, chat, logs: logs, spans: spans))
        {
            var browser = new TestBrowser(CreateClient(factory));
            await GoogleSignIn.SignInOwnerAsync(browser, google);
            using var post = await PrepareAsync(browser, offerId, coverLetter: true);
            Assert.Equal(HttpStatusCode.OK, post.StatusCode);
            await spans.WaitForAsync(s => s.Activity.Kind == ActivityKind.Server
                && s.Activity.GetTagItem("http.request.method") as string == "POST");
        }

        Assert.Contains(logs.Entries, e => e.Message == "application helper refused: no_approval");
        Assert.Empty(chat.Calls);
        Assert.Empty(await SubmitTimesAsync(db));
        Assert.Equal(["id", "submitted_at", "kind"], await SubmitColumnsAsync(db));
        Assert.DoesNotContain(logs.Entries, e => e.AllText().Any(t => t.Contains(canary.Value, StringComparison.Ordinal)));
        Assert.DoesNotContain(spans.Spans, s => SpanText(s.Activity).Any(t => t.Contains(canary.Value, StringComparison.Ordinal)));
    }

    /// <summary>A cost approval for <paramref name="environment"/> (the test host's by default) with the given helper allowance.</summary>
    private static async Task SeedApprovalAsync(string db, long? allowance, DateTimeOffset? createdAt = null, string environment = ApprovalEnvironment)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        context.CostApprovals.Add(new CostApproval(environment, new string('a', 64), 1m, false, "[]", createdAt ?? DateTimeOffset.UtcNow.AddMinutes(-5))
        {
            ApplicationHelperSubmitsPerMonth = allowance,
        });
        await context.SaveChangesAsync();
    }

    private static async Task SeedSubmitAsync(string db, DateTimeOffset submittedAt, string kind = UsageKinds.ApplicationHelper)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        context.ApplicationHelperSubmits.Add(new ApplicationHelperSubmit(submittedAt, kind));
        await context.SaveChangesAsync();
    }

    private static Task SeedLanguageAsync(string db, string language) =>
        ExecuteSqlAsync(db, $"INSERT INTO app_settings (id, language, updated_at) VALUES (1, '{language}', now());");

    private static async Task<List<DateTimeOffset>> SubmitTimesAsync(string db)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        return await context.ApplicationHelperSubmits.AsNoTracking().OrderBy(s => s.Id).Select(s => s.SubmittedAt).ToListAsync();
    }

    private static async Task<List<string>> SubmitColumnsAsync(string db)
    {
        await using var connection = new Npgsql.NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(
            "SELECT column_name FROM information_schema.columns WHERE table_name = 'application_helper_submits' ORDER BY ordinal_position", connection);
        var columns = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(0));
        }

        return columns;
    }

    private static async Task ExecuteSqlAsync(string db, string sql)
    {
        await using var connection = new Npgsql.NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var batch = new Npgsql.NpgsqlBatch(connection) { BatchCommands = { new Npgsql.NpgsqlBatchCommand(sql) } };
        await batch.ExecuteNonQueryAsync();
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static IEnumerable<string> SpanText(Activity activity)
    {
        yield return activity.DisplayName;
        yield return activity.StatusDescription ?? string.Empty;
        foreach (var tag in activity.TagObjects)
        {
            yield return Convert.ToString(tag.Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        }

        foreach (var activityEvent in activity.Events)
        {
            yield return activityEvent.Name;
            foreach (var tag in activityEvent.Tags)
            {
                yield return Convert.ToString(tag.Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
            }
        }
    }

    /// <summary>
    /// A scripted helper model: it finds the chunk ids it was sent by their markers and answers grounded fit,
    /// talking-point and cover-letter claims citing them, optionally plus two claims the validator removes.
    /// </summary>
    private static ScriptedChatClient Answering(bool withUngrounded = false, string? extraFitText = null) =>
        new ScriptedChatClient().Respond(user =>
        {
            var chunks = JsonNode.Parse(user)!["chunks"]!.AsArray()
                .Select(c => (Id: (string)c!["id"]!, Text: (string)c["text"]!))
                .ToList();
            string Id(string marker) => chunks.First(c => c.Text.Contains(marker, StringComparison.Ordinal)).Id;
            var fit = extraFitText is null ? FitText : $"{FitText[..^1]} {extraFitText}.";
            var claims = new List<object>
            {
                new { text = fit, section = "fit", citations = new[] { Id(CvMarker), Id(ProjectMarker) } },
                new { text = PointText, section = "talking_point", citations = new[] { Id(NoteMarker) } },
                new { text = LetterText, section = "cover_letter", citations = new[] { Id(CvMarker) } },
            };
            if (withUngrounded)
            {
                claims.Add(new { text = NoCitationText, section = "talking_point", citations = Array.Empty<string>() });
                claims.Add(new { text = UnknownChunkText, section = "fit", citations = UnknownChunkIds });
            }

            return ScriptedAnswer.Reply(JsonSerializer.Serialize(new { claims }));
        });

    private static string UserMessage(FakeChatCall call) =>
        string.Join('\n', call.Messages.Where(m => m.Role == ChatRole.User).Select(m => m.Text));

    private static async Task<long> SeedOfferAsync(string db, string title, string? company = "Fictional Northwind", IReadOnlyList<SalaryRange>? salaries = null)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        var payload = new JsonObject { ["content"] = $"Fictional offer description for {title}." }.ToJsonString();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        var raw = new RawOffer("fixture", $"ext-{Guid.NewGuid():N}", At, payload, hash);
        context.RawOffers.Add(raw);
        await context.SaveChangesAsync();
        var offer = new Offer(title, $"https://jobs.example.test/offers/{Guid.NewGuid():N}", raw.Id)
        {
            Company = company,
            RequiredSkills = ["LangGraph"],
            SalaryRanges = [.. salaries ?? []],
        };
        context.Offers.Add(offer);
        await context.SaveChangesAsync();
        return offer.Id;
    }

    private static async Task SeedMaterialAsync(string db, string? projectBody = null)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        context.OwnerCvs.Add(OwnerCv.Create(CvFixtures.Docx(CvText), "fictional-cv.docx", CvContentType.Docx, CvText, At));
        context.OwnerMaterials.Add(OwnerMaterial.Create(OwnerMaterialKind.Project, "Fictional orca project", projectBody ?? ProjectBody, At));
        context.OwnerMaterials.Add(OwnerMaterial.Create(OwnerMaterialKind.Note, "Fictional lynx note", NoteBody, At));
        await context.SaveChangesAsync();
    }

    private static async Task<HttpResponseMessage> PrepareAsync(TestBrowser browser, long offerId, bool coverLetter)
    {
        var token = await PrepareTokenAsync(browser, offerId);
        var fields = new List<KeyValuePair<string, string>> { new("__RequestVerificationToken", token) };
        if (coverLetter)
        {
            fields.Add(new("CoverLetter", "true"));
        }

        return await browser.PostFormAsync($"/offers/{offerId}/application", fields);
    }

    private static async Task<string> PrepareTokenAsync(TestBrowser browser, long offerId)
    {
        using var response = await browser.GetAsync($"/offers/{offerId}/application");
        var form = PrepareForm().Match(await response.Content.ReadAsStringAsync());
        Assert.True(form.Success, "the application page has no prepare form");
        var token = FormToken(form.Groups["body"].Value);
        Assert.False(string.IsNullOrEmpty(token), "the prepare form carries no antiforgery token");
        return token;
    }

    /// <summary>The layout's sign-out token, for posts from a page that shows no prepare form.</summary>
    private static async Task<string> LayoutTokenAsync(TestBrowser browser)
    {
        using var response = await browser.GetAsync("/digests/latest");
        var token = FormToken(await response.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrEmpty(token), "/digests/latest carries no antiforgery token");
        return token;
    }

    private static string FormToken(string html) =>
        AntiforgeryField().Match(html) is { Success: true } match ? WebUtility.HtmlDecode(match.Groups["value"].Value) : string.Empty;

    private static string Section(string page, string titleId)
    {
        var match = new Regex($"<section class=\"part [^\"]*\" aria-labelledby=\"{titleId}\">(?<body>.*?)</ol>", RegexOptions.Singleline).Match(page);
        Assert.True(match.Success, $"the page has no section {titleId}");
        return match.Groups["body"].Value;
    }

    /// <summary>Each claim's text and its source labels in order, joined by " | ".</summary>
    private static List<(string Text, string Labels)> ClaimsWithLabels(string section) =>
        ClaimItem().Matches(section)
            .Select(m => (
                WebUtility.HtmlDecode(m.Groups["text"].Value),
                string.Join(" | ", SourceLabel().Matches(m.Groups["cites"].Value).Select(l => WebUtility.HtmlDecode(l.Groups["label"].Value)))))
            .ToList();

    [GeneratedRegex("<form class=\"prepare\" method=\"post\" action=\"(?<action>[^\"]*)\">(?<body>.*?)</form>", RegexOptions.Singleline)]
    private static partial Regex PrepareForm();

    [GeneratedRegex("<form[^>]*>")]
    private static partial Regex FormTag();

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<value>[^\"]+)\"")]
    private static partial Regex AntiforgeryField();

    [GeneratedRegex("<li class=\"claim\">.*?<p class=\"claim-text\">(?<text>.*?)</p>\\s*<div class=\"cites\">(?<cites>.*?)</div>\\s*(?:</div>\\s*)?</li>", RegexOptions.Singleline)]
    private static partial Regex ClaimItem();

    [GeneratedRegex("<summary>.*?<span>(?<label>[^<]*)</span>", RegexOptions.Singleline)]
    private static partial Regex SourceLabel();

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri("https://localhost"),
        });

    /// <summary>
    /// The API as deployed (Production) with substituted staging markers and the private-data flag (or the given
    /// Railway markers), the fake embedding generator, the scripted helper chat client, and optionally captured logs
    /// and spans.
    /// </summary>
    private static WebApplicationFactory<Program> CreateFactory(
        string connectionString,
        FakeGoogle google,
        ScriptedChatClient chat,
        FakeEmbeddingGenerator? embeddings = null,
        FixedEnvironmentVariables? railway = null,
        CollectingLoggerProvider? logs = null,
        InMemorySpans? spans = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:JobRadar", connectionString);
            var settings = PrivateDataTestSettings.Open();
            settings["ConnectionStrings:JobRadar"] = connectionString;
            settings[TelemetryTestSettings.LlmEmbeddingModel] = EmbeddingModel;
            settings[CostApprovals.RailwayEnvironmentSetting] = ApprovalEnvironment;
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
                services.AddSingleton<IEnvironmentVariableReader>(railway ?? FixedEnvironmentVariables.Staging());
                services.AddKeyedSingleton<IChatClient>(LlmSteps.ApplicationHelper, chat);
                services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings ?? new FakeEmbeddingGenerator());
                spans?.AttachTo(services);
            });
        });
}
