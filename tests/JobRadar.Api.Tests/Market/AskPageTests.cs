using System.Net;
using System.Resources;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Llm;
using JobRadar.Core.Market;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;

namespace JobRadar.Api.Tests.Market;

/// <summary>
/// GET and POST /ask through the app's real routes against Postgres: owner sign-in, the antiforgery-protected
/// question form, the fake service's not-enough-data answer, answered rendering, refusals and content-free telemetry.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed partial class AskPageTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>
{
    private const string EmbeddingModel = "fake/embed";

    /// <summary>The environment the test host binds approvals to (its RAILWAY_ENVIRONMENT_NAME setting).</summary>
    private const string ApprovalEnvironment = "staging";
    private static readonly DateTimeOffset FetchedAt = new(2026, 12, 10, 6, 0, 0, TimeSpan.Zero);

    // ---- #130 AC1: the default registration is the real workflow, even with no LLM configured ---------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheDefaultRegistrationResolvesTheRealWorkflowWhichFailsOnlyWhenCalledWithoutAnLlmKey()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SeedQuestionApprovalAsync(db, allowance: 100);
        using var environment = AmbientLlmEnvironment.WithoutKey();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);

        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IMarketQuestionService>();

        Assert.IsType<MarketQuestionService>(service);
        await Assert.ThrowsAsync<LlmNotConfiguredException>(
            () => service.AskAsync("Which companies hire .NET engineers for AI work on B2B in Warsaw?", CancellationToken.None));
    }

    // ---- AC1: the owner's GET shows the form with its own token and the current Ask link --------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheOwnerOpensAskAndSeesTheQuestionFormWithItsOwnTokenAndTheCurrentAskLink()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SeedQuestionApprovalAsync(db, allowance: 100);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var get = await browser.GetAsync("/ask");
        var page = await get.Content.ReadAsStringAsync();
        var form = AskForm().Match(page);

        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.True(form.Success, "the page has no ask form");
        Assert.Contains("method=\"post\"", form.Value, StringComparison.Ordinal);
        Assert.Contains("action=\"/ask\"", form.Value, StringComparison.Ordinal);
        Assert.Contains("<textarea class=\"field\" id=\"question\" name=\"Question\"", form.Value, StringComparison.Ordinal);
        Assert.Contains("<button class=\"btn btn-primary\" type=\"submit\">Ask</button>", form.Value, StringComparison.Ordinal);
        Assert.False(string.IsNullOrEmpty(AskFormToken(page)), "the ask form carries no antiforgery token of its own");
        Assert.Contains("<a href=\"/ask\" aria-current=\"page\">Ask</a>", WebUtility.HtmlDecode(page), StringComparison.Ordinal);
        Assert.Contains("Up to <strong>1,000</strong> characters", page, StringComparison.Ordinal);
    }

    // ---- AC2: a valid POST shows the fake's not-enough-data answer and the question again -------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheOwnerPostsAQuestionAndSeesTheNotEnoughDataAnswerWithTheQuestionAgain()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SeedQuestionApprovalAsync(db, allowance: 100);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, service: new NotEnoughDataMarketQuestionService());
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        const string question = "Which companies hire .NET engineers for AI work on B2B above 200 PLN per hour in Warsaw?";

        using var get = await browser.GetAsync("/ask");
        var token = AskFormToken(await get.Content.ReadAsStringAsync());
        using var post = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", token), new("Question", question)]);
        var page = await post.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Contains("<h2 id=\"nodata-title\">Not enough data</h2>", page, StringComparison.Ordinal);
        Assert.Contains("so no answer is given rather than a guess.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<a class=\"source-title\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<table", page, StringComparison.Ordinal);
        Assert.Equal(question, WebUtility.HtmlDecode(TextareaContent(page)));
    }

    // ---- AC4: anonymous and non-owner requests are refused before the service is ever called ----------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnonymousAndNonOwnerRequestsAreSentToSignInWithoutCallingTheQuestionService()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SeedQuestionApprovalAsync(db, allowance: 100);
        var counting = new CountingMarketQuestionService();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, service: counting);
        var anonymous = new TestBrowser(CreateClient(factory));
        var stranger = new TestBrowser(CreateClient(factory));
        var run = await GoogleSignIn.RunAsync(stranger, google, "stranger@example.test");
        using var callback = run.Callback;

        using var anonymousGet = await anonymous.GetAsync("/ask");
        using var anonymousPost = await anonymous.PostFormAsync("/ask", [new("Question", "Fictional question.")]);
        using var strangerGet = await stranger.GetAsync("/ask");
        using var strangerPost = await stranger.PostFormAsync("/ask", [new("Question", "Fictional question.")]);
        using var upperGet = await anonymous.GetAsync("/Ask");

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/denied", callback.Headers.Location?.OriginalString);
        Assert.False(stranger.Cookies.ContainsKey("JobRadar.Auth"), "the non-owner's sign-in issued the auth cookie");
        foreach (var response in new[] { anonymousGet, anonymousPost, strangerGet, strangerPost })
        {
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal("/signin?ReturnUrl=%2Fask", response.Headers.Location?.OriginalString);
            Assert.DoesNotContain("Not enough data", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        // The redirect keeps the requested path's casing, as /profile does.
        Assert.Equal(HttpStatusCode.Redirect, upperGet.StatusCode);
        Assert.Equal("/signin?ReturnUrl=%2FAsk", upperGet.Headers.Location?.OriginalString);
        Assert.Equal(0, counting.Calls);
    }

    // ---- AC2: the 1,000-character boundary is accepted -------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AQuestionOfExactly1000CharactersIsAskedAndAnswered()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SeedQuestionApprovalAsync(db, allowance: 100);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, service: new NotEnoughDataMarketQuestionService());
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var question = new string('q', 1000);

        using var post = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", await AskFormTokenAsync(browser)), new("Question", question)]);
        var page = await post.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Contains("<h2 id=\"nodata-title\">Not enough data</h2>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("The question is longer than 1,000 characters.", page, StringComparison.Ordinal);
    }

    // ---- AC3: an answered question shows text, https links, the plain javascript citation and the SQL table -------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnAnsweredQuestionShowsItsTextHttpsCitationLinksThePlainJavascriptCitationAndTheSqlTable()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SeedQuestionApprovalAsync(db, allowance: 100);
        var stub = new CountingMarketQuestionService
        {
            Answer = new MarketAnswer(
                MarketAnswerStatus.Answered,
                "Three companies posted matching offers in the last 30 days; Northwind Analytics pays the most.",
                [
                    new MarketCitation("https://jobs.example.test/offers/northwind-dotnet-ai", "Senior .NET Engineer, AI Platform · Northwind Analytics"),
                    new MarketCitation("https://jobs.example.test/offers/contoso-llm-dotnet", "LLM Backend Developer (.NET) · Contoso Labs"),
                    new MarketCitation("javascript:alert(1)", "Lead Engineer, Applied AI · Fabrikam Systems"),
                ],
                [
                    new MarketSqlResult(
                        "B2B rates per hour, .NET + AI, Warsaw, last 30 days",
                        ["Company", "Offers", "Min PLN/h", "Max PLN/h"],
                        [["Northwind Analytics", "2", "210", "260"], ["Contoso Labs", "1", "200", "240"]]),
                ]),
        };
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, service: stub);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var post = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", await AskFormTokenAsync(browser)), new("Question", "Which companies hire .NET engineers for AI work?")]);
        var page = await post.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Contains("Three companies posted matching offers in the last 30 days; Northwind Analytics pays the most.", page, StringComparison.Ordinal);
        Assert.Contains("<a class=\"source-title\" href=\"https://jobs.example.test/offers/northwind-dotnet-ai\">Senior .NET Engineer, AI Platform &#xB7; Northwind Analytics</a>", page, StringComparison.Ordinal);
        Assert.Contains("<a class=\"source-title\" href=\"https://jobs.example.test/offers/contoso-llm-dotnet\">LLM Backend Developer (.NET) &#xB7; Contoso Labs</a>", page, StringComparison.Ordinal);
        Assert.Contains("Lead Engineer, Applied AI &#xB7; Fabrikam Systems", page, StringComparison.Ordinal);
        Assert.False(JavascriptHref().IsMatch(page), "a href on the page carries a javascript: URL");

        // Exactly the two https citations are anchors; the javascript: citation is plain text outside any anchor.
        var sources = SourcesList().Match(page);
        Assert.True(sources.Success, "the answer has no sources list");
        Assert.Equal(2, AnchorTag().Count(sources.Value));
        Assert.Contains("<span class=\"source-title\">Lead Engineer, Applied AI &#xB7; Fabrikam Systems</span>", sources.Value, StringComparison.Ordinal);
        Assert.Contains("<span class=\"source-url\">javascript:alert(1)</span>", sources.Value, StringComparison.Ordinal);

        // The one table carries every supplied header and cell, in order, and nothing else.
        var table = Assert.Single(ResultTable().Matches(page));
        Assert.Contains("<caption id=\"result-1\">B2B rates per hour, .NET &#x2B; AI, Warsaw, last 30 days</caption>", table.Value, StringComparison.Ordinal);
        Assert.Equal(
            ["Company", "Offers", "Min PLN/h", "Max PLN/h"],
            HeaderCell().Matches(table.Value).Select(m => WebUtility.HtmlDecode(m.Groups["text"].Value)));
        Assert.Equal(
            ["Northwind Analytics", "2", "210", "260", "Contoso Labs", "1", "200", "240"],
            BodyCell().Matches(table.Value).Select(m => WebUtility.HtmlDecode(m.Groups["text"].Value)));
        Assert.DoesNotContain("id=\"nodata-title\"", page, StringComparison.Ordinal);
        Assert.Equal(1, stub.Calls);
    }

    // ---- AC5: blank and over-long questions are refused with their own message, before the service ----------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task BlankAndOverlongQuestionsAreRefusedWithTheirOwnMessageAndNeverCallTheService()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SeedQuestionApprovalAsync(db, allowance: 100);
        var counting = new CountingMarketQuestionService();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, service: counting);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AskFormTokenAsync(browser);

        using var blank = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", token), new("Question", " \r\n\t ")]);
        using var tooLong = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", token), new("Question", new string('q', 1001))]);
        var blankPage = await blank.Content.ReadAsStringAsync();
        var tooLongPage = await tooLong.Content.ReadAsStringAsync();
        var blankForm = AskForm().Match(blankPage).Groups["body"].Value;
        var tooLongForm = AskForm().Match(tooLongPage).Groups["body"].Value;

        Assert.Equal(HttpStatusCode.OK, blank.StatusCode);
        Assert.Contains("Nothing was asked.", blankPage, StringComparison.Ordinal);
        Assert.Contains("<p class=\"field-error\" id=\"question-error\">", blankForm, StringComparison.Ordinal);
        Assert.Contains("<span>Write a question first.</span>", blankForm, StringComparison.Ordinal);
        Assert.DoesNotContain("The question is longer than 1,000 characters.", blankForm, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"answer\"", blankPage, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, tooLong.StatusCode);
        Assert.Contains("Nothing was asked.", tooLongPage, StringComparison.Ordinal);
        Assert.Contains("<p class=\"field-error\" id=\"question-error\">", tooLongForm, StringComparison.Ordinal);
        Assert.Contains("<span>The question is longer than 1,000 characters.</span>", tooLongForm, StringComparison.Ordinal);
        Assert.DoesNotContain("Write a question first.", tooLongForm, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"answer\"", tooLongPage, StringComparison.Ordinal);
        Assert.Equal(0, counting.Calls);
        Assert.Empty(await UsesAsync(db));
    }

    // ---- AC5: a question sent only in the query string is not a form question ------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AQuestionSentOnlyInTheQueryStringIsRefusedAsBlankAndNeverCallsTheService()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SeedQuestionApprovalAsync(db, allowance: 100);
        var counting = new CountingMarketQuestionService();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, service: counting);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var post = await browser.PostFormAsync(
            "/ask?Question=" + Uri.EscapeDataString("Which companies hire .NET engineers for AI work?"),
            [new("__RequestVerificationToken", await AskFormTokenAsync(browser))]);
        var page = await post.Content.ReadAsStringAsync();
        var form = AskForm().Match(page).Groups["body"].Value;

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Contains("<span>Write a question first.</span>", form, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"answer\"", page, StringComparison.Ordinal);
        Assert.Equal(0, counting.Calls);
    }

    // ---- AC6: the question canary never reaches spans, exported logs or the console -------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACanaryQuestionValidAndOverlongNeverReachesSpansExportedLogsOrTheConsole()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SeedQuestionApprovalAsync(db, allowance: 100);
        var canary = TelemetryCanary.Create();
        await using var otlp = new OtlpTestReceiver();
        await using var google = new FakeGoogle();
        HttpResponseMessage valid;
        HttpResponseMessage overlong;
        using var output = new CapturedConsole();
        await using (var factory = CreateFactory(db, google, service: new NotEnoughDataMarketQuestionService(), otlp: otlp))
        {
            var browser = new TestBrowser(CreateClient(factory));
            await GoogleSignIn.SignInOwnerAsync(browser, google);
            var token = await AskFormTokenAsync(browser);
            var validQuestion = canary.Value + " which companies hire .NET engineers for AI work on B2B in Warsaw?";
            var overlongQuestion = canary.Value + new string('x', 1001 - canary.Value.Length);

            valid = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", token), new("Question", validQuestion)]);
            overlong = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", token), new("Question", overlongQuestion)]);

            Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
            Assert.Contains("<h2 id=\"nodata-title\">Not enough data</h2>", await valid.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.OK, overlong.StatusCode);
            Assert.Contains("The question is longer than 1,000 characters.", await overlong.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            Assert.True(
                await otlp.WaitUntilAsync(r => AskLogs(r).Any(l => l.Attributes.ContainsKey("Status") && l.Attributes["Status"].Text == "NotEnoughData")
                    && AskLogs(r).Any(l => l.Attributes.ContainsKey("Reason") && l.Attributes["Reason"].Text == "too_long")),
                "the market question log records for both posts never reached OTLP");
            Assert.True(
                await otlp.WaitUntilAsync(r => AskServerSpans(r).Count() >= 2),
                "the two POST /ask server spans were not exported");
            factory.Services.GetRequiredService<TracerProvider>().ForceFlush();
            factory.Services.GetRequiredService<LoggerProvider>().ForceFlush();
        }

        var rejectedLog = Assert.Single(AskLogs(otlp.Requests), l => l.Attributes.ContainsKey("Reason") && l.Attributes["Reason"].Text == "too_long");
        Assert.Equal("1001", rejectedLog.Attributes["Length"].Text);
        canary.AssertAbsentFrom(otlp);
        canary.AssertAbsentFrom(output);
    }

    // ---- #130 AC2: the real workflow answers with clickable offer URLs ---------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheOwnerAsksTheRealWorkflowAndSeesTheAnswerWithALinkToEachCitedOffer()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SeedQuestionApprovalAsync(db, allowance: 100);
        var first = await SeedOfferAsync(db, "Senior .NET Engineer, AI Platform");
        var second = await SeedOfferAsync(db, "LLM Backend Developer (.NET)");
        var steps = MarketSteps.Lookup(Claims(
            ("Northwind hires a senior .NET engineer for its AI platform.", [first.Url]),
            ("Contoso hires an LLM backend developer.", [second.Url])));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, steps: steps);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var post = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", await AskFormTokenAsync(browser)), new("Question", "Which companies hire .NET engineers for AI work?")]);
        var page = await post.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Contains("Ask · Answered", WebUtility.HtmlDecode(page), StringComparison.Ordinal);
        Assert.Contains("Northwind hires a senior .NET engineer for its AI platform. Contoso hires an LLM backend developer.", page, StringComparison.Ordinal);
        var sources = SourcesList().Match(page);
        Assert.True(sources.Success, "the answer has no sources list");
        Assert.Equal(2, AnchorTag().Count(sources.Value));
        Assert.Contains($"<a class=\"source-title\" href=\"{first.Url}\">Senior .NET Engineer, AI Platform</a>", sources.Value, StringComparison.Ordinal);
        Assert.Contains($"<a class=\"source-title\" href=\"{second.Url}\">LLM Backend Developer (.NET)</a>", sources.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("Not enough data</h2>", page, StringComparison.Ordinal);
    }

    // ---- #130 AC3: an aggregate renders the SQL table, an empty archive says not enough data ----------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnAggregateQuestionShowsTheSqlCountAsATableUnderComputedFromTheArchive()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SeedQuestionApprovalAsync(db, allowance: 100);
        for (var i = 0; i < 3; i++)
        {
            await SeedOfferAsync(db, $"Synthetic .NET offer {i}");
        }

        var steps = MarketSteps.Aggregate("count_offers", Claims(("The archive holds 3 matching offers.", ["sql:1"])));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, steps: steps);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var post = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", await AskFormTokenAsync(browser)), new("Question", "How many .NET offers are there?")]);
        var page = await post.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Contains("The archive holds 3 matching offers.", page, StringComparison.Ordinal);
        Assert.Contains("<h2>Computed from the archive</h2>", page, StringComparison.Ordinal);
        var table = Assert.Single(ResultTable().Matches(page));
        Assert.Equal(["Offers"], HeaderCell().Matches(table.Value).Select(m => WebUtility.HtmlDecode(m.Groups["text"].Value)));
        Assert.Equal(["3"], BodyCell().Matches(table.Value).Select(m => WebUtility.HtmlDecode(m.Groups["text"].Value)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AQuestionTheArchiveCannotBackShowsNotEnoughDataWithNoLinksAndNoTable()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SeedQuestionApprovalAsync(db, allowance: 100);
        var steps = MarketSteps.Lookup(Claims(("Never shown.", ["https://jobs.example.test/never"])));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, steps: steps);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var post = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", await AskFormTokenAsync(browser)), new("Question", "Which companies hire Rust engineers in Gdańsk?")]);
        var page = await post.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Contains("<h2 id=\"nodata-title\">Not enough data</h2>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<a class=\"source-title\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<table", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Never shown.", page, StringComparison.Ordinal);
    }

    // ---- #130 AC4, AC5: an LLM or timeout failure is a friendly notice with the type name only ---------------------

    public static TheoryData<string> Failures => new() { nameof(LlmRequestFailedException), nameof(TimeoutException) };

    [Theory]
    [MemberData(nameof(Failures))]
    [Trait("Category", "Integration")]
    public async Task AFailingModelCallShowsAFriendlyNoticeWithOnlyTheExceptionTypeAndLeaksNoContent(string failure)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SeedQuestionApprovalAsync(db, allowance: 100);
        var canary = TelemetryCanary.Create();
        var messageCanary = TelemetryCanary.Create();
        Exception exception = failure == nameof(TimeoutException)
            ? new TimeoutException($"Synthetic timeout {messageCanary.Value}")
            : new LlmRequestFailedException(null, messageCanary.Value);
        var steps = MarketSteps.Lookup(Claims(("Never shown.", []))) with
        {
            Classify = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Throw(exception)),
        };
        var question = $"Which companies hire .NET engineers {canary.Value} for AI work?";
        await using var otlp = new OtlpTestReceiver();
        await using var google = new FakeGoogle();
        string page;
        HttpStatusCode status;
        using var output = new CapturedConsole();
        await using (var factory = CreateFactory(db, google, steps: steps, otlp: otlp))
        {
            var browser = new TestBrowser(CreateClient(factory));
            await GoogleSignIn.SignInOwnerAsync(browser, google);
            using var post = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", await AskFormTokenAsync(browser)), new("Question", question)]);
            status = post.StatusCode;
            page = await post.Content.ReadAsStringAsync();

            Assert.True(
                await otlp.WaitUntilAsync(r => AskLogs(r).Any(l => l.Attributes.ContainsKey("ExceptionType"))
                    && AskSpans(r).Any()),
                "the failure log record or the ask span never reached OTLP");
            factory.Services.GetRequiredService<TracerProvider>().ForceFlush();
            factory.Services.GetRequiredService<LoggerProvider>().ForceFlush();
        }

        // AC4: 200, one alert notice with the fixed text and the type name; no answer, no message, no question in it.
        Assert.Equal(HttpStatusCode.OK, status);
        var notice = FailureNotice().Match(page);
        Assert.True(notice.Success, "the page has no failure notice");
        Assert.Contains("The answer service failed.", notice.Value, StringComparison.Ordinal);
        Assert.Contains($"<dd><code>{failure}</code></dd>", notice.Value, StringComparison.Ordinal);
        Assert.DoesNotContain(canary.Value, notice.Value, StringComparison.Ordinal);
        Assert.DoesNotContain(messageCanary.Value, page, StringComparison.Ordinal);
        Assert.DoesNotContain(exception.Message, page, StringComparison.Ordinal);
        Assert.DoesNotContain(" at JobRadar.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"answer\"", page, StringComparison.Ordinal);
        Assert.Contains("Ask · Not answered", WebUtility.HtmlDecode(page), StringComparison.Ordinal);
        Assert.Contains("<button class=\"btn btn-primary\" type=\"submit\">Ask again</button>", page, StringComparison.Ordinal);
        Assert.Equal(question, WebUtility.HtmlDecode(TextareaContent(page)));

        // AC5: one content-free failure log with the type and the length; the ask span names the error type.
        var failed = Assert.Single(AskLogs(otlp.Requests), l => l.Attributes.ContainsKey("ExceptionType"));
        Assert.Equal(failure, failed.Attributes["ExceptionType"].Text);
        Assert.Equal(question.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), failed.Attributes["Length"].Text);
        var ask = Assert.Single(AskSpans(otlp.Requests));
        Assert.Equal(failure, ask.Attributes["error.type"].Text);
        canary.AssertAbsentFrom(otlp);
        canary.AssertAbsentFrom(output);
        messageCanary.AssertAbsentFrom(otlp);
        messageCanary.AssertAbsentFrom(output);
    }

    // ---- #130 AC6, AC7: the ask span and each step span carry tokens and cost, and no content ----------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnAnsweredRunExportsSummedUsageOnTheAskSpanAndEachStepsUsageOnItsSpanWithNoContent()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SeedQuestionApprovalAsync(db, allowance: 100);
        var questionCanary = TelemetryCanary.Create();
        var offerCanary = TelemetryCanary.Create();
        var answerCanary = TelemetryCanary.Create();
        var offer = await SeedOfferAsync(db, $"Senior .NET Engineer {offerCanary.Value}");
        var steps = new MarketSteps(
            Always("""{"kind":"lookup"}""", cost: 0.001, input: 100, output: 10),
            Always("{}", cost: 0.002, input: 200, output: 20),
            new ScriptedChatClient().Respond(user => ScriptedAnswer.Reply(EchoIds(user), 0.004, 400, 40)),
            Always(Claims(($"Northwind hires {answerCanary.Value}.", [offer.Url])), cost: 0.008, input: 800, output: 80));
        await using var otlp = new OtlpTestReceiver();
        await using var google = new FakeGoogle();
        string page;
        using var output = new CapturedConsole();
        await using (var factory = CreateFactory(db, google, steps: steps, otlp: otlp))
        {
            var browser = new TestBrowser(CreateClient(factory));
            await GoogleSignIn.SignInOwnerAsync(browser, google);
            using var post = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", await AskFormTokenAsync(browser)), new("Question", $"Which companies hire .NET engineers {questionCanary.Value}?")]);
            page = await post.Content.ReadAsStringAsync();

            Assert.True(await otlp.WaitUntilAsync(r => AskSpans(r).Any() && StepSpans(r).Count() >= 5), "the ask and step spans never reached OTLP");
            factory.Services.GetRequiredService<TracerProvider>().ForceFlush();
            factory.Services.GetRequiredService<LoggerProvider>().ForceFlush();
        }

        Assert.Contains(answerCanary.Value, page, StringComparison.Ordinal);

        // AC6: the ask span sums the four model calls; each model step's span carries its own usage.
        var ask = Assert.Single(AskSpans(otlp.Requests));
        Assert.Equal("Answered", ask.Attributes["jobradar.market.status"].Text);
        Assert.Equal("1500", ask.Attributes["gen_ai.usage.input_tokens"].Text);
        Assert.Equal("150", ask.Attributes["gen_ai.usage.output_tokens"].Text);
        Assert.Equal(0.015, double.Parse(ask.Attributes["gen_ai.usage.cost"].Text, System.Globalization.CultureInfo.InvariantCulture), 9);
        var byStep = StepSpans(otlp.Requests).ToDictionary(s => s.Attributes["jobradar.market.step"].Text);
        Assert.Equal(["evidence", "market-answer", "market-classify", "market-filters", "market-rerank"], byStep.Keys.Order(StringComparer.Ordinal));
        foreach (var (step, input, outputTokens, cost) in new[]
        {
            ("market-classify", "100", "10", 0.001), ("market-filters", "200", "20", 0.002),
            ("market-rerank", "400", "40", 0.004), ("market-answer", "800", "80", 0.008),
        })
        {
            Assert.Equal(input, byStep[step].Attributes["gen_ai.usage.input_tokens"].Text);
            Assert.Equal(outputTokens, byStep[step].Attributes["gen_ai.usage.output_tokens"].Text);
            Assert.Equal(cost, double.Parse(byStep[step].Attributes["gen_ai.usage.cost"].Text, System.Globalization.CultureInfo.InvariantCulture), 9);
        }

        // AC7: no question, offer or answer text in any span, exported log or console line.
        foreach (var canary in new[] { questionCanary, offerCanary, answerCanary })
        {
            canary.AssertAbsentFrom(otlp);
            canary.AssertAbsentFrom(output);
        }
    }

    // ---- #130 AC8: the owner's own abort is not a failure ----------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARequestAbortedByTheClientIsNeitherShownAsAFailureNorLoggedAsOne()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await SeedQuestionApprovalAsync(db, allowance: 10);
        using var aborted = new CancellationTokenSource();
        var logs = new CollectingLoggerProvider();
        using var loggers = LoggerFactory.Create(logging => logging.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var localizers = new ResourceManagerStringLocalizerFactory(Options.Create(new LocalizationOptions { ResourcesPath = "Resources" }), loggers);
        await using var context = PostgresContainerFixture.NewContext(db);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new(CostApprovals.RailwayEnvironmentSetting, ApprovalEnvironment)])
            .Build();
        var model = new JobRadar.Api.Pages.AskModel(
            new CancelledMarketQuestionService(aborted),
            context,
            configuration,
            new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Production" },
            TimeProvider.System,
            localizers,
            loggers.CreateLogger<JobRadar.Api.Pages.AskModel>())
        {
            Question = "Which companies hire .NET engineers for AI work?",
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => model.OnPostAsync(aborted.Token));

        Assert.Null(model.FailureType);
        Assert.NotEqual(JobRadar.Api.Pages.AskPageState.Failed, model.State);
        Assert.DoesNotContain(logs.Entries, e => e.Message.StartsWith("market question failed", StringComparison.Ordinal));
    }

    // ---- #235: /ask in Polish ------------------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheOwnerInPolishOpensAskAndSeesPolishTexts()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "pl");
        await SeedQuestionApprovalAsync(db, allowance: 100);
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var get = await browser.GetAsync("/ask");
        var page = WebUtility.HtmlDecode(await get.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.StartsWith(Pl("Title"), TitleText().Match(page).Groups["text"].Value, StringComparison.Ordinal);
        foreach (var expected in new[]
        {
            "Zapytaj · Archiwum ofert</p>",
            "<h1>Zadaj rynkowi <em>pytanie.</em></h1>",
            "<p class=\"lead\">" + Pl("Lead") + "</p>",
            ">Twoje pytanie</label>",
            "<span>" + Pl("QuestionHint") + "</span>",
            "placeholder=\"" + Pl("Placeholder") + "\"",
            "id=\"question-limit\">Do <strong>1\u00a0000</strong> znaków</span>",
            "<button class=\"btn btn-primary\" type=\"submit\">Zapytaj</button>",
            "id=\"usage-title\">Jak powstają odpowiedzi</span>",
            Pl("FactSourcesText"), Pl("FactNumbersText"), Pl("FactNoGuessText"), Pl("FactPrivacyText"),
        })
        {
            Assert.Contains(expected, page, StringComparison.Ordinal);
        }

        foreach (var english in new[] { "Ask the market", "Your question", "Up to", "How answers work", "Name what matters", "For example:", "The offer archive", "Every claim links" })
        {
            Assert.DoesNotContain(english, page, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnAnsweredQuestionInPolishShowsPolishHeadingsAndTheAnswerCitationsAndTableAsReturned()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "pl");
        await SeedQuestionApprovalAsync(db, allowance: 100);
        var stub = new CountingMarketQuestionService
        {
            Answer = new MarketAnswer(
                MarketAnswerStatus.Answered,
                "Three companies posted matching offers in the last 30 days; Northwind Analytics pays the most.",
                [
                    new MarketCitation("https://jobs.example.test/offers/northwind-dotnet-ai", "Senior .NET Engineer, AI Platform · Northwind Analytics"),
                    new MarketCitation("https://jobs.example.test/offers/contoso-llm-dotnet", "Programista backend LLM (.NET) · Contoso Labs"),
                    new MarketCitation("javascript:alert(1)", "Lead Engineer, Applied AI · Fabrikam Systems"),
                ],
                [
                    new MarketSqlResult(
                        "B2B rates per hour, .NET + AI, Warsaw, last 30 days",
                        ["Company", "Offers", "Min PLN/h", "Max PLN/h"],
                        [["Northwind Analytics", "2", "210", "260"], ["Contoso Labs", "1", "200", "240"]]),
                ]),
        };
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, service: stub);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        const string question = "Które firmy zatrudniają inżynierów .NET do pracy z AI?";

        using var post = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", await AskFormTokenAsync(browser)), new("Question", question)]);
        var raw = await post.Content.ReadAsStringAsync();
        var page = WebUtility.HtmlDecode(raw);

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        foreach (var expected in new[]
        {
            "Zapytaj · Odpowiedziano</p>",
            "<p class=\"answer-head\" id=\"answer-title\">Odpowiedź</p>",
            "<h2 id=\"sources-title\">Źródła</h2>",
            "<h2>Wyliczone z archiwum</h2>",
            "<button class=\"btn btn-primary\" type=\"submit\">Zapytaj ponownie</button>",
            "<span class=\"unlinked-tag\">bez linku</span>",
            $"id=\"question-limit\"><strong>{question.Length.ToString("N0", ProfileTexts.Polish)}</strong> z 1\u00a0000 znaków</span>",
            Pl("FactSourcesAnsweredText"),
        })
        {
            Assert.Contains(expected, page, StringComparison.Ordinal);
        }

        // The model's answer, the citations and the SQL cells are shown exactly as returned, with today's encoding.
        Assert.Contains("<p class=\"answer-text\">Three companies posted matching offers in the last 30 days; Northwind Analytics pays the most.</p>", raw, StringComparison.Ordinal);
        Assert.Contains("<a class=\"source-title\" href=\"https://jobs.example.test/offers/northwind-dotnet-ai\">Senior .NET Engineer, AI Platform &#xB7; Northwind Analytics</a>", raw, StringComparison.Ordinal);
        Assert.Contains("<span class=\"source-url\">jobs.example.test/offers/northwind-dotnet-ai</span>", raw, StringComparison.Ordinal);
        Assert.Contains("<a class=\"source-title\" href=\"https://jobs.example.test/offers/contoso-llm-dotnet\">Programista backend LLM (.NET) &#xB7; Contoso Labs</a>", raw, StringComparison.Ordinal);
        Assert.Contains("<span class=\"source-title\">Lead Engineer, Applied AI &#xB7; Fabrikam Systems</span>", raw, StringComparison.Ordinal);
        Assert.Contains("<span class=\"source-url\">javascript:alert(1)</span>", raw, StringComparison.Ordinal);
        Assert.False(JavascriptHref().IsMatch(raw), "a href on the page carries a javascript: URL");
        var table = Assert.Single(ResultTable().Matches(raw));
        Assert.Contains("<caption id=\"result-1\">B2B rates per hour, .NET &#x2B; AI, Warsaw, last 30 days</caption>", table.Value, StringComparison.Ordinal);
        Assert.Equal(
            ["Company", "Offers", "Min PLN/h", "Max PLN/h"],
            HeaderCell().Matches(table.Value).Select(m => WebUtility.HtmlDecode(m.Groups["text"].Value)));
        Assert.Equal(
            ["Northwind Analytics", "2", "210", "260", "Contoso Labs", "1", "200", "240"],
            BodyCell().Matches(table.Value).Select(m => WebUtility.HtmlDecode(m.Groups["text"].Value)));
        foreach (var english in new[] { "Ask · Answered", ">Answer</p>", ">Sources</h2>", "Computed from the archive", "Ask again", "no link", "of 1,000 characters" })
        {
            Assert.DoesNotContain(english, page, StringComparison.Ordinal);
        }
    }

    public static TheoryData<bool> NotEnoughDataServices => new() { true, false };

    [Theory]
    [MemberData(nameof(NotEnoughDataServices))]
    [Trait("Category", "Integration")]
    public async Task ANotEnoughDataAnswerInPolishShowsThePolishResourceTextAndNeverTheServicesText(bool walkingSkeleton)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "pl");
        await SeedQuestionApprovalAsync(db, allowance: 100);
        IMarketQuestionService service = walkingSkeleton ? new NotEnoughDataMarketQuestionService() : new CountingMarketQuestionService();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, service: service);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var post = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", await AskFormTokenAsync(browser)), new("Question", "Jaka jest mediana stawek Rust w Gdańsku?")]);
        var page = WebUtility.HtmlDecode(await post.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Contains("Zapytaj · Za mało danych</p>", page, StringComparison.Ordinal);
        Assert.Contains("<h2 id=\"nodata-title\">Za mało danych</h2>", page, StringComparison.Ordinal);
        Assert.Contains("<p>" + Pl("NoDataText") + "</p>", page, StringComparison.Ordinal);
        Assert.DoesNotContain(NotEnoughDataMarketQuestionService.NotEnoughDataText, page, StringComparison.Ordinal);
        Assert.DoesNotContain("Fictional answer text.", page, StringComparison.Ordinal);
        Assert.DoesNotContain(">Not enough data<", page, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task BlankAndOverlongQuestionsInPolishAreRefusedWithPolishMessagesAndAPolishCount()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "pl");
        await SeedQuestionApprovalAsync(db, allowance: 100);
        var counting = new CountingMarketQuestionService();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, service: counting);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AskFormTokenAsync(browser);

        using var blank = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", token), new("Question", " \r\n\t ")]);
        using var tooLong = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", token), new("Question", new string('q', 1001))]);
        using var muchTooLong = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", token), new("Question", new string('q', 1234))]);
        var blankPage = WebUtility.HtmlDecode(await blank.Content.ReadAsStringAsync());
        var tooLongPage = WebUtility.HtmlDecode(await tooLong.Content.ReadAsStringAsync());
        var muchTooLongPage = WebUtility.HtmlDecode(await muchTooLong.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, blank.StatusCode);
        Assert.Equal(HttpStatusCode.OK, tooLong.StatusCode);
        Assert.Equal(HttpStatusCode.OK, muchTooLong.StatusCode);
        Assert.Contains("<span>Najpierw wpisz pytanie.</span>", blankPage, StringComparison.Ordinal);
        Assert.Contains("<p><strong>Nic nie zostało wysłane.</strong> Wpisz pytanie poniżej i zapytaj ponownie.</p>", blankPage, StringComparison.Ordinal);
        Assert.Contains("<span>Pytanie ma więcej niż 1\u00a0000 znaków.</span>", tooLongPage, StringComparison.Ordinal);
        Assert.Contains("<p><strong>Nic nie zostało wysłane.</strong> Skróć pytanie poniżej i zapytaj ponownie.</p>", tooLongPage, StringComparison.Ordinal);
        foreach (var page in new[] { blankPage, tooLongPage })
        {
            Assert.Contains("Zapytaj · Nie zadano</p>", page, StringComparison.Ordinal);
            Assert.Contains("id=\"usage-title\">Czego wymaga pytanie</span>", page, StringComparison.Ordinal);
            Assert.Contains("„Pytanie ma więcej niż 1\u00a0000 znaków.” Podziel je na dwa.", page, StringComparison.Ordinal);
            foreach (var english in new[] { "Write a question first.", "The question is longer than 1,000 characters.", "Nothing was asked.", "What a question needs", "Ask · Not asked" })
            {
                Assert.DoesNotContain(english, page, StringComparison.Ordinal);
            }
        }

        var count = 1234.ToString("N0", ProfileTexts.Polish);
        Assert.NotEqual("1,234", count);
        Assert.Contains($"<span class=\"count count-over\" id=\"question-limit\"><strong>{count}</strong> z 1\u00a0000 znaków</span>", muchTooLongPage, StringComparison.Ordinal);
        Assert.DoesNotContain("1,234", muchTooLongPage, StringComparison.Ordinal);
        Assert.Equal(0, counting.Calls);
    }

    [Theory]
    [MemberData(nameof(Failures))]
    [Trait("Category", "Integration")]
    public async Task AFailingModelCallInPolishShowsThePolishNoticeWithTheExceptionTypeUnchanged(string failure)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "pl");
        await SeedQuestionApprovalAsync(db, allowance: 100);
        var messageCanary = TelemetryCanary.Create();
        Exception exception = failure == nameof(TimeoutException)
            ? new TimeoutException($"Synthetic timeout {messageCanary.Value}")
            : new LlmRequestFailedException(null, messageCanary.Value);
        var steps = MarketSteps.Lookup(Claims(("Never shown.", []))) with
        {
            Classify = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Throw(exception)),
        };
        const string question = "Jak zmieniała się liczba ofert z LangGraph w tym roku?";
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, steps: steps);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var post = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", await AskFormTokenAsync(browser)), new("Question", question)]);
        var page = WebUtility.HtmlDecode(await post.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        var notice = FailureNotice().Match(page);
        Assert.True(notice.Success, "the page has no failure notice");
        Assert.Contains("<p class=\"failure-title\"><strong>Usługa odpowiedzi zawiodła.</strong> Tym razem bez odpowiedzi.</p>", notice.Value, StringComparison.Ordinal);
        Assert.Contains("<p class=\"failure-text\">" + Pl("FailureText") + "</p>", notice.Value, StringComparison.Ordinal);
        Assert.Contains("<dt>Typ błędu</dt>", notice.Value, StringComparison.Ordinal);
        Assert.Contains($"<dd><code>{failure}</code></dd>", notice.Value, StringComparison.Ordinal);
        Assert.DoesNotContain(question, notice.Value, StringComparison.Ordinal);
        Assert.DoesNotContain(messageCanary.Value, page, StringComparison.Ordinal);
        Assert.Contains("Zapytaj · Bez odpowiedzi</p>", page, StringComparison.Ordinal);
        Assert.Contains("<button class=\"btn btn-primary\" type=\"submit\">Zapytaj ponownie</button>", page, StringComparison.Ordinal);
        foreach (var english in new[] { "The answer service failed.", "Error type", "Ask · Not answered", "Ask again" })
        {
            Assert.DoesNotContain(english, page, StringComparison.Ordinal);
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static readonly ResourceManager AskResources = new("JobRadar.Api.Resources.Pages.Ask", typeof(Program).Assembly);

    /// <summary>The Polish text of the /ask resource <paramref name="key"/>.</summary>
    private static string Pl(string key) =>
        AskResources.GetString(key, ProfileTexts.Polish) ?? throw new InvalidOperationException($"No resource '{key}'.");

    [GeneratedRegex("<title>(?<text>[^<]*)</title>")]
    private static partial Regex TitleText();


    private static IEnumerable<Otlp.DetailedLog> AskLogs(IEnumerable<OtlpRequest> requests) =>
        Otlp.DetailedLogs(requests.Where(r => r.Path == "/v1/logs"))
            .Where(l => l.Body.StartsWith("market question", StringComparison.Ordinal));

    private static IEnumerable<Otlp.DetailedSpan> AskServerSpans(IEnumerable<OtlpRequest> requests) =>
        Otlp.DetailedSpans(requests.Where(r => r.Path == "/v1/traces"))
            .Where(s => s.Attributes.TryGetValue("url.path", out var path) && path.Text == "/ask"
                && s.Attributes.TryGetValue("http.request.method", out var method) && method.Text == "POST");

    private static IEnumerable<Otlp.DetailedSpan> AskSpans(IEnumerable<OtlpRequest> requests) =>
        Otlp.DetailedSpans(requests.Where(r => r.Path == "/v1/traces")).Where(s => s.Name == MarketQuestionService.SpanName);

    private static IEnumerable<Otlp.DetailedSpan> StepSpans(IEnumerable<OtlpRequest> requests) =>
        Otlp.DetailedSpans(requests.Where(r => r.Path == "/v1/traces")).Where(s => s.Name == MarketQuestionService.StepSpanName);

    private static string Claims(params (string Text, string[] Citations)[] claims) =>
        JsonSerializer.Serialize(new { claims = claims.Select(c => new { text = c.Text, citations = c.Citations }) });

    private static ScriptedChatClient Always(string reply, double cost = 0, long input = 0, long output = 0) =>
        new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(reply, cost, input, output));

    /// <summary>A rerank answer that keeps the retriever's order.</summary>
    private static string EchoIds(string user) =>
        JsonSerializer.Serialize(new { ids = JsonNode.Parse(user)!["offers"]!.AsArray().Select(o => (long)o!["id"]!) });

    /// <summary>One scripted fake chat client per market step, replacing the keyed OpenRouter clients.</summary>
    private sealed record MarketSteps(ScriptedChatClient Classify, ScriptedChatClient Filters, ScriptedChatClient Rerank, ScriptedChatClient Answer)
    {
        /// <summary>The fake embedding generator the host's retriever uses.</summary>
        public ScriptedEmbeddingGenerator Embeddings { get; init; } = new(OfferEmbedding.SearchDimensions);

        /// <summary>Every chat call any market step received.</summary>
        public int ChatCalls => Classify.Calls.Count + Filters.Calls.Count + Rerank.Calls.Count + Answer.Calls.Count;

        public static MarketSteps Lookup(string answer) => new(
            Always("""{"kind":"lookup"}"""),
            Always("{}"),
            new ScriptedChatClient().Respond(user => ScriptedAnswer.Reply(EchoIds(user))),
            Always(answer));

        public static MarketSteps Aggregate(string tool, string answer) => new(
            Always(JsonSerializer.Serialize(new { kind = "aggregate", tool })),
            Always("{}"),
            Always("""{"ids":[]}"""),
            Always(answer));
    }

    private sealed record SeededOffer(long Id, string Url);

    /// <summary>A cost approval for <paramref name="environment"/> (the test host's by default) with the given /ask question allowance.</summary>
    private static async Task SeedQuestionApprovalAsync(string db, long? allowance, DateTimeOffset? createdAt = null, string environment = ApprovalEnvironment)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        context.CostApprovals.Add(new CostApproval(environment, new string('a', 64), 1m, false, "[]", createdAt ?? DateTimeOffset.UtcNow.AddMinutes(-5))
        {
            MarketQuestionsPerMonth = allowance,
            ApplicationHelperSubmitsPerMonth = 50,
        });
        await context.SaveChangesAsync();
    }

    private static async Task SeedUseAsync(string db, DateTimeOffset submittedAt, string kind)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        context.ApplicationHelperSubmits.Add(new ApplicationHelperSubmit(submittedAt, kind));
        await context.SaveChangesAsync();
    }

    private static async Task<List<(string Kind, DateTimeOffset At)>> UsesAsync(string db)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        var rows = await context.ApplicationHelperSubmits.AsNoTracking().OrderBy(s => s.Id).Select(s => new { s.Kind, s.SubmittedAt }).ToListAsync();
        return rows.Select(r => (r.Kind, r.SubmittedAt)).ToList();
    }

    /// <summary>Seeds a raw offer with a Succeeded extraction, its normalized offer and an embedding of the configured model.</summary>
    private static async Task<SeededOffer> SeedOfferAsync(string db, string title)
    {
        await using var context = PostgresContainerFixture.NewContext(db);
        var payload = new JsonObject { ["content"] = $"Made-up offer for tests {title}." }.ToJsonString();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        var raw = new RawOffer("fixture", $"ext-{Guid.NewGuid():N}", FetchedAt, payload, hash);
        context.RawOffers.Add(raw);
        await context.SaveChangesAsync();
        var url = $"https://jobs.example.test/offers/{Guid.NewGuid():N}";
        var offer = new Offer(title, url, raw.Id);
        context.Offers.Add(offer);
        context.OfferExtractions.Add(new OfferExtraction(raw.Id, hash, ExtractionStatus.Succeeded, 1, null, null, FetchedAt));
        await context.SaveChangesAsync();
        var vector = new float[OfferEmbedding.SearchDimensions];
        vector[0] = 1f;
        context.OfferEmbeddings.Add(new OfferEmbedding(offer.Id, EmbeddingModel, new string('a', 64), vector, FetchedAt));
        await context.SaveChangesAsync();
        return new SeededOffer(offer.Id, url);
    }

    /// <summary>A question service that cancels the request's token source and throws its cancellation, as an aborted request does.</summary>
    private sealed class CancelledMarketQuestionService(CancellationTokenSource request) : IMarketQuestionService
    {
        public async Task<MarketAnswer> AskAsync(string question, CancellationToken cancellationToken)
        {
            await request.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The token was not cancelled.");
        }
    }

    [GeneratedRegex("<div class=\"notice notice-stop failure\" role=\"alert\">.*?</dl>", RegexOptions.Singleline)]
    private static partial Regex FailureNotice();

    private static async Task<string> AskFormTokenAsync(TestBrowser browser)
    {
        using var response = await browser.GetAsync("/ask");
        var token = AskFormToken(await response.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrEmpty(token), "the ask form carries no antiforgery token");
        return token;
    }

    /// <summary>The token of the ask form itself, never the layout's sign-out form.</summary>
    private static string AskFormToken(string page)
    {
        var form = AskForm().Match(page);
        if (!form.Success)
        {
            return string.Empty;
        }

        var token = AntiforgeryField().Match(form.Groups["body"].Value);
        return token.Success ? WebUtility.HtmlDecode(token.Groups["value"].Value) : string.Empty;
    }

    private static string TextareaContent(string page) =>
        QuestionBox().Match(page) is { Success: true } match ? match.Groups["text"].Value : throw new InvalidOperationException("The page has no question box.");

    [GeneratedRegex("<form[^>]*class=\"ask\"[^>]*>(?<body>.*?)</form>", RegexOptions.Singleline)]
    private static partial Regex AskForm();

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<value>[^\"]+)\"")]
    private static partial Regex AntiforgeryField();

    [GeneratedRegex("<textarea[^>]*id=\"question\"[^>]*>(?<text>.*?)</textarea>", RegexOptions.Singleline)]
    private static partial Regex QuestionBox();

    [GeneratedRegex("href=\"[^\"]*javascript:[^\"]*\"")]
    private static partial Regex JavascriptHref();

    [GeneratedRegex("<ol class=\"sources\"[^>]*>.*?</ol>", RegexOptions.Singleline)]
    private static partial Regex SourcesList();

    [GeneratedRegex("<a\\s")]
    private static partial Regex AnchorTag();

    [GeneratedRegex("<table>.*?</table>", RegexOptions.Singleline)]
    private static partial Regex ResultTable();

    [GeneratedRegex("<th scope=\"col\">(?<text>.*?)</th>", RegexOptions.Singleline)]
    private static partial Regex HeaderCell();

    [GeneratedRegex("<td>(?<text>.*?)</td>", RegexOptions.Singleline)]
    private static partial Regex BodyCell();

    /// <summary>A question service that counts every call and answers with a canned <see cref="Answer"/>.</summary>
    private sealed class CountingMarketQuestionService : IMarketQuestionService
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public MarketAnswer Answer { get; set; } = new(MarketAnswerStatus.NotEnoughData, "Fictional answer text.", [], []);

        public Task<MarketAnswer> AskAsync(string question, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(Answer);
        }
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri("https://localhost"),
        });

    /// <summary>
    /// The API as deployed (Production) with substituted staging markers and the private-data flag, optionally
    /// replacing the question service and exporting to OTLP.
    /// </summary>
    private static WebApplicationFactory<Program> CreateFactory(
        string connectionString,
        FakeGoogle google,
        IMarketQuestionService? service = null,
        OtlpTestReceiver? otlp = null,
        MarketSteps? steps = null,
        CollectingLoggerProvider? logs = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:JobRadar", connectionString);
            var settings = PrivateDataTestSettings.Open();
            settings["ConnectionStrings:JobRadar"] = connectionString;
            settings[TelemetryTestSettings.OtlpEndpoint] = otlp?.BaseUrl ?? string.Empty;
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
                services.AddSingleton<IEnvironmentVariableReader>(FixedEnvironmentVariables.Staging());
                if (service is not null)
                {
                    services.AddSingleton(service);
                }

                if (steps is not null)
                {
                    services.AddKeyedSingleton<IChatClient>(LlmSteps.MarketClassify, steps.Classify);
                    services.AddKeyedSingleton<IChatClient>(LlmSteps.MarketFilters, steps.Filters);
                    services.AddKeyedSingleton<IChatClient>(LlmSteps.MarketRerank, steps.Rerank);
                    services.AddKeyedSingleton<IChatClient>(LlmSteps.MarketAnswer, steps.Answer);
                    services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(steps.Embeddings);
                }
            });
        });
}
