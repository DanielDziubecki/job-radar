using System.Net;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Market;
using JobRadar.Core.PrivateData;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
    // ---- AC9: the default registration is the fake, and it answers NotEnoughData ----------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheDefaultRegistrationResolvesTheFakeServiceWhichAnswersNotEnoughDataWithNoSourcesOrTables()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);

        var service = factory.Services.GetRequiredService<IMarketQuestionService>();
        Assert.IsType<NotEnoughDataMarketQuestionService>(service);

        var first = await service.AskAsync("Which companies hire .NET engineers for AI work on B2B in Warsaw?", CancellationToken.None);
        var second = await service.AskAsync("What is the median B2B rate for Python developers in Kraków?", CancellationToken.None);

        foreach (var answer in new[] { first, second })
        {
            Assert.Equal(MarketAnswerStatus.NotEnoughData, answer.Status);
            Assert.Equal("The archive doesn't hold enough offers to answer this yet, so no answer is given rather than a guess.", answer.Text);
            Assert.Empty(answer.Citations);
            Assert.Empty(answer.SqlResults);
        }
    }

    // ---- AC1: the owner's GET shows the form with its own token and the current Ask link --------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheOwnerOpensAskAndSeesTheQuestionFormWithItsOwnTokenAndTheCurrentAskLink()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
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
        Assert.Contains("<a href=\"/ask\" aria-current=\"page\">Ask</a>", page, StringComparison.Ordinal);
    }

    // ---- AC2: a valid POST shows the fake's not-enough-data answer and the question again -------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheOwnerPostsAQuestionAndSeesTheNotEnoughDataAnswerWithTheQuestionAgain()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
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
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google);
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
    }

    // ---- AC5: a question sent only in the query string is not a form question ------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AQuestionSentOnlyInTheQueryStringIsRefusedAsBlankAndNeverCallsTheService()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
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
        var canary = TelemetryCanary.Create();
        await using var otlp = new OtlpTestReceiver();
        await using var google = new FakeGoogle();
        HttpResponseMessage valid;
        HttpResponseMessage overlong;
        using var output = new CapturedConsole();
        await using (var factory = CreateFactory(db, google, otlp: otlp))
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

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static IEnumerable<Otlp.DetailedLog> AskLogs(IEnumerable<OtlpRequest> requests) =>
        Otlp.DetailedLogs(requests.Where(r => r.Path == "/v1/logs"))
            .Where(l => l.Body.StartsWith("market question", StringComparison.Ordinal));

    private static IEnumerable<Otlp.DetailedSpan> AskServerSpans(IEnumerable<OtlpRequest> requests) =>
        Otlp.DetailedSpans(requests.Where(r => r.Path == "/v1/traces"))
            .Where(s => s.Attributes.TryGetValue("url.path", out var path) && path.Text == "/ask"
                && s.Attributes.TryGetValue("http.request.method", out var method) && method.Text == "POST");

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
                services.AddSingleton<IEnvironmentVariableReader>(FixedEnvironmentVariables.Staging());
                if (service is not null)
                {
                    services.AddSingleton(service);
                }
            });
        });
}
