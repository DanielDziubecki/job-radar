using System.Globalization;
using System.Net;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;

namespace JobRadar.Api.Tests.Market;

/// <summary>#300: the monthly question allowance on /ask, checked before any chat or embedding call.</summary>
public sealed partial class AskPageTests
{
    private const string AllowanceQuestion = "Which companies hire .NET engineers for AI work on B2B in Warsaw?";

    public static TheoryData<string, string> RefusedApprovals => new()
    {
        { "en", "none" }, { "en", "expired" }, { "en", "other-environment" }, { "en", "null-allowance" }, { "en", "used-up" },
        { "pl", "none" }, { "pl", "expired" }, { "pl", "other-environment" }, { "pl", "null-allowance" }, { "pl", "used-up" },
    };

    [Theory]
    [MemberData(nameof(RefusedApprovals))]
    [Trait("Category", "Integration")]
    public async Task WithoutAValidQuestionAllowanceOrWithItUsedUpAPostSendsNoModelOrEmbeddingRequestAndSaysWhyInTheLanguage(
        string language, string approval)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, language);
        switch (approval)
        {
            case "expired":
                await SeedQuestionApprovalAsync(db, allowance: 10, createdAt: DateTimeOffset.UtcNow.AddDays(-31));
                break;
            case "other-environment":
                await SeedQuestionApprovalAsync(db, allowance: 10, environment: "production");
                break;
            case "null-allowance":
                await SeedQuestionApprovalAsync(db, allowance: null);
                break;
            case "used-up":
                await SeedQuestionApprovalAsync(db, allowance: 2);
                await SeedUseAsync(db, DateTimeOffset.UtcNow.AddDays(-10), UsageKinds.MarketQuestion);
                await SeedUseAsync(db, DateTimeOffset.UtcNow.AddHours(-1), UsageKinds.MarketQuestion);
                break;
        }

        var usedUp = approval == "used-up";
        var steps = MarketSteps.Lookup(Claims(("Never shown.", [])));
        var logs = new CollectingLoggerProvider();
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, steps: steps, logs: logs);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var usesBefore = await UsesAsync(db);

        using var post = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", await AskFormTokenAsync(browser)), new("Question", AllowanceQuestion)]);
        var page = WebUtility.HtmlDecode(await post.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        var culture = language == "pl" ? ProfileTexts.Polish : CultureInfo.InvariantCulture;
        var headline = Text(usedUp ? "AllowanceUsedUpHeadline" : "AllowanceNotApprovedHeadline", culture);
        Assert.Contains($"<h2 id=\"allowance-title\">{headline}</h2>", page, StringComparison.Ordinal);
        Assert.Contains(Text(usedUp ? "AllowanceUsedUpText" : "AllowanceNotApprovedText", culture), page, StringComparison.Ordinal);
        if (language == "pl")
        {
            foreach (var english in new[] { "Market questions are not approved.", "The monthly question limit is reached.", "Monthly question allowance", "No model call" })
            {
                Assert.DoesNotContain(english, page, StringComparison.Ordinal);
            }
        }

        Assert.Equal(AllowanceQuestion, TextareaContent(page));
        Assert.DoesNotContain("class=\"answer\"", page, StringComparison.Ordinal);
        Assert.Equal(0, steps.ChatCalls);
        Assert.Empty(steps.Embeddings.Calls);
        Assert.Equal(usesBefore, await UsesAsync(db));
        var rejected = Assert.Single(logs.Entries, e => e.Message.StartsWith("market question", StringComparison.Ordinal));
        Assert.Equal(
            $"market question rejected: {(usedUp ? "allowance_used_up" : "no_approval")}, length {AllowanceQuestion.Length}",
            rejected.Message);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OnlyQuestionsInsideTheThirtyOneDayWindowCountSoAnOlderOneLeavesRoomForTheNext()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SeedQuestionApprovalAsync(db, allowance: 2);
        await SeedUseAsync(db, DateTimeOffset.UtcNow.AddDays(-32), UsageKinds.MarketQuestion);
        await SeedUseAsync(db, DateTimeOffset.UtcNow.AddDays(-1), UsageKinds.MarketQuestion);
        var steps = MarketSteps.Lookup(Claims(("Northwind hires .NET engineers for AI work.", [])));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, steps: steps);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);

        using var post = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", await AskFormTokenAsync(browser)), new("Question", AllowanceQuestion)]);
        var page = await post.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.DoesNotContain("id=\"allowance-title\"", page, StringComparison.Ordinal);
        Assert.Contains("class=\"answer\"", page, StringComparison.Ordinal);
        Assert.NotEmpty(steps.Classify.Calls);
        var uses = await UsesAsync(db);
        Assert.Equal(3, uses.Count);
        Assert.All(uses, u => Assert.Equal(UsageKinds.MarketQuestion, u.Kind));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplicationHelperUsesDoNotCountAgainstTheQuestionAllowanceAndAnAnsweredQuestionRecordsOneMarketQuestionUseNow()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SeedQuestionApprovalAsync(db, allowance: 2);
        for (var i = 0; i < 5; i++)
        {
            await SeedUseAsync(db, DateTimeOffset.UtcNow.AddHours(-1), UsageKinds.ApplicationHelper);
        }

        var steps = MarketSteps.Lookup(Claims(("Northwind hires .NET engineers for AI work.", [])));
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, steps: steps);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AskFormTokenAsync(browser);
        var before = DateTimeOffset.UtcNow;

        using var post = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", token), new("Question", AllowanceQuestion)]);
        var after = DateTimeOffset.UtcNow;
        var page = await post.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.DoesNotContain("id=\"allowance-title\"", page, StringComparison.Ordinal);
        Assert.Contains("class=\"answer\"", page, StringComparison.Ordinal);
        var uses = await UsesAsync(db);
        Assert.Equal(5, uses.Count(u => u.Kind == UsageKinds.ApplicationHelper));
        var question = Assert.Single(uses, u => u.Kind == UsageKinds.MarketQuestion);
        Assert.InRange(question.At, before.AddSeconds(-1), after.AddSeconds(1));
    }

    [Theory]
    [MemberData(nameof(Failures))]
    [Trait("Category", "Integration")]
    public async Task AQuestionWhoseFirstModelCallFailsStillCountsSoTheNextOneFindsTheLimitReached(string failure)
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        await SeedQuestionApprovalAsync(db, allowance: 1);
        Exception exception = failure == nameof(TimeoutException) ? new TimeoutException("Synthetic timeout") : new LlmRequestFailedException(null, "Synthetic failure");
        var steps = MarketSteps.Lookup(Claims(("Never shown.", []))) with
        {
            Classify = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Throw(exception)),
        };
        await using var google = new FakeGoogle();
        await using var factory = CreateFactory(db, google, steps: steps);
        var browser = new TestBrowser(CreateClient(factory));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await AskFormTokenAsync(browser);

        using var first = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", token), new("Question", AllowanceQuestion)]);
        var firstPage = await first.Content.ReadAsStringAsync();
        var callsAfterFirst = steps.ChatCalls;
        var usesAfterFirst = await UsesAsync(db);
        using var second = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", token), new("Question", AllowanceQuestion)]);
        var secondPage = await second.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.True(FailureNotice().IsMatch(firstPage), "the first post shows no failure notice");
        Assert.Equal(1, callsAfterFirst);
        Assert.Equal(UsageKinds.MarketQuestion, Assert.Single(usesAfterFirst).Kind);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Contains("<h2 id=\"allowance-title\">The monthly question limit is reached.</h2>", secondPage, StringComparison.Ordinal);
        Assert.Equal(callsAfterFirst, steps.ChatCalls);
        Assert.Empty(steps.Embeddings.Calls);
        Assert.Single(await UsesAsync(db));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACanaryQuestionNotApprovedUsedUpAndAnsweredNeverReachesSpansExportedLogsOrTheConsole()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        await ProfileTexts.StoreLanguageAsync(db, "en");
        var canary = TelemetryCanary.Create();
        var question = canary.Value + " which companies hire .NET engineers for AI work on B2B in Warsaw?";
        var steps = MarketSteps.Lookup(Claims(("Northwind hires .NET engineers for AI work.", [])));
        await using var otlp = new OtlpTestReceiver();
        await using var google = new FakeGoogle();
        using var output = new CapturedConsole();
        await using (var factory = CreateFactory(db, google, steps: steps, otlp: otlp))
        {
            var browser = new TestBrowser(CreateClient(factory));
            await GoogleSignIn.SignInOwnerAsync(browser, google);
            var token = await AskFormTokenAsync(browser);

            using var notApproved = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", token), new("Question", question)]);
            await SeedQuestionApprovalAsync(db, allowance: 1);
            using var answered = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", token), new("Question", question)]);
            using var usedUp = await browser.PostFormAsync("/ask", [new("__RequestVerificationToken", token), new("Question", question)]);

            Assert.Contains("Market questions are not approved.", await notApproved.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Contains("class=\"answer\"", await answered.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Contains("The monthly question limit is reached.", await usedUp.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.True(
                await otlp.WaitUntilAsync(r => AskLogs(r).Any(l => l.Attributes.TryGetValue("Reason", out var reason) && reason.Text == "no_approval")
                    && AskLogs(r).Any(l => l.Attributes.TryGetValue("Reason", out var reason) && reason.Text == "allowance_used_up")
                    && AskLogs(r).Any(l => l.Attributes.ContainsKey("Status"))),
                "the market question log records of the three posts never reached OTLP");
            Assert.True(await otlp.WaitUntilAsync(r => AskServerSpans(r).Count() >= 3), "the three POST /ask server spans were not exported");
            factory.Services.GetRequiredService<TracerProvider>().ForceFlush();
            factory.Services.GetRequiredService<LoggerProvider>().ForceFlush();
        }

        var length = question.Length.ToString(CultureInfo.InvariantCulture);
        Assert.All(AskLogs(otlp.Requests), l =>
        {
            Assert.Equal(length, l.Attributes["Length"].Text);
            Assert.True(l.Attributes.ContainsKey("Reason") || l.Attributes.ContainsKey("Status"), "a market question log carries neither a reason nor a status");
        });
        canary.AssertAbsentFrom(otlp);
        canary.AssertAbsentFrom(output);
    }

    /// <summary>The /ask resource <paramref name="key"/> in <paramref name="culture"/>.</summary>
    private static string Text(string key, CultureInfo culture) =>
        AskResources.GetString(key, culture) ?? throw new InvalidOperationException($"No resource '{key}'.");
}
