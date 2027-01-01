using System.Collections.Concurrent;
using System.Diagnostics;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Criteria;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>
/// The real <see cref="BoardSetupService"/> over the analyzer (scripted board-setup client, synthetic pages) and the test
/// read (a synthetic JSON-API board on a loopback server, scripted extraction client): each outcome carries the calls and
/// the reported USD of its own setup budget (#416).
/// </summary>
public sealed class BoardSetupServiceTests
{
    private const string BoardHost = "board.jobs.test";
    private const string BoardAddress = "93.184.216.34";
    private const decimal SetupCost = 0.01m;
    private const decimal ExtractionCost = 0.0025m;

    [Fact]
    public async Task APlanOutcomeCarriesTheCallsAndUsdOfTheAnalyzerAndTheTestRead()
    {
        await using var board = Board();
        var service = Service(board, ScriptedAnswer.Reply(PlanAnswer(board.Port), (double)SetupCost));

        var outcome = await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        Assert.Null(outcome.RefusalCode);
        Assert.Equal(BoardTestReadStatus.Read, Assert.IsType<BoardTestReadResult>(outcome.TestRead).Status);
        // One board-setup call, then one extraction call for each of the first three samples.
        Assert.Equal(4, outcome.Calls);
        Assert.Equal(0.0175m, outcome.SpentUsd);
    }

    [Fact]
    public async Task ARefusalAfterTheAnalyzerCalledTheModelCarriesThatCallAndItsUsd()
    {
        await using var board = Board();
        var service = Service(board, ScriptedAnswer.Reply("""{"outcome":"sign_in_required","plan":null,"open_url":null,"open_kind":null}""", 0.02));

        var outcome = await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        Assert.Equal(BoardSetupRefusals.SignInRequired, outcome.RefusalCode);
        Assert.Equal(1, outcome.Calls);
        Assert.Equal(0.02m, outcome.SpentUsd);
    }

    [Fact]
    public async Task AnAnalyzerRefusalCarriesThePagesTheAnalyzerOpenedAndNoPlanTried()
    {
        await using var board = Board();
        var service = Service(board, ScriptedAnswer.Reply("""{"outcome":"sign_in_required","plan":null,"open_url":null,"open_kind":null}""", 0.02));

        var outcome = await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        Assert.Equal(BoardSetupRefusals.SignInRequired, outcome.RefusalCode);
        // The address, robots.txt (a 404 still counts) and the one API hint.
        Assert.Equal(3, outcome.PagesOpened);
        Assert.Equal(0, outcome.PlansTried);
    }

    [Fact]
    public async Task AnEmptyTestReadIsNoOffersWithThePagesOpenedAndThePlanTried()
    {
        await using var board = new LoopbackHttpServer(_ => ServedResponse.Ok("{\"items\":[]}"));
        var service = Service(board, ScriptedAnswer.Reply(PlanAnswer(board.Port), (double)SetupCost));

        var outcome = await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        Assert.Equal(BoardSetupRefusals.NoOffers, outcome.RefusalCode);
        Assert.Equal(3, outcome.PagesOpened);
        Assert.Equal(1, outcome.PlansTried);
    }

    [Fact]
    public async Task EverySetupStartsFromZeroCallsAndZeroUsd()
    {
        await using var board = Board();
        var service = Service(board, ScriptedAnswer.Reply(PlanAnswer(board.Port), (double)SetupCost));

        await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);
        var second = await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        Assert.Equal(4, second.Calls);
        Assert.Equal(0.0175m, second.SpentUsd);
    }

    private const string BlogMarker = "MADE-UP-BLOG-POST";

    [Fact]
    public async Task ABlogFeedWhoseSamplesHaveNoOfferFieldsGoesBackToTheModelWithTheNotJobOffersReason()
    {
        await using var board = Board();
        var setup = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(FeedPlanAnswer(board.Port), (double)SetupCost));
        var service = Service(board, setup);

        await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        var second = string.Join('\n', setup.Calls[1].Messages.Where(m => m.Role == Microsoft.Extensions.AI.ChatRole.User).Select(m => m.Text));
        Assert.Contains("previous_plan: {", second, StringComparison.Ordinal);
        var result = second.Split('\n').First(l => l.StartsWith("previous_plan_result", StringComparison.Ordinal));
        Assert.Equal(
            "previous_plan_result: its test read found items, but not job offers: "
                + new BoardPlanDiagnostic(BoardPlanDiagnostics.NotJobOffers, Count: BoardTestRead.OfferPageCap).Sentence(),
            result);
        var outsideFences = second[..second.IndexOf("<untrusted_data", StringComparison.Ordinal)];
        Assert.DoesNotContain(BlogMarker, outsideFences, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABlogFeedPlanAnsweredEveryTimeEndsWithTheNotJobOffersRefusalWithinTheCorrectionsAndTheBudget()
    {
        await using var board = Board();
        var setup = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(FeedPlanAnswer(board.Port), (double)SetupCost));
        var service = Service(board, setup);

        var outcome = await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        Assert.Equal(BoardSetupRefusals.NotJobOffers, outcome.RefusalCode);
        Assert.Equal("not_job_offers", outcome.RefusalCode);
        Assert.Equal(BoardSetupRefusalDetails.NotJobOffers, outcome.RefusalDetail);
        Assert.Null(outcome.TestRead);
        Assert.Equal(1 + BoardSetupAnalyzer.MaxCorrections, setup.Calls.Count);
        // Each of the three rounds: one board-setup call and one extraction call for each of the first three samples.
        Assert.Equal((1 + BoardSetupAnalyzer.MaxCorrections) * (1 + BoardTestRead.OfferPageCap), outcome.Calls);
        Assert.True(outcome.Calls <= BoardSetupBudget.Create(new LlmOptions()).MaxCalls);
    }

    [Fact]
    public async Task ABlogFeedPlanCorrectedToTheJobApiIsAcceptedWithATestReadOfTheSecondPlan()
    {
        await using var board = Board();
        var setup = new ScriptedChatClient()
            .On("previous_plan", ScriptedAnswer.Reply(PlanAnswer(board.Port), (double)SetupCost))
            .Respond(_ => ScriptedAnswer.Reply(FeedPlanAnswer(board.Port), (double)SetupCost));
        var service = Service(board, setup);

        var outcome = await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        Assert.Null(outcome.RefusalCode);
        var read = Assert.IsType<BoardTestReadResult>(outcome.TestRead);
        Assert.Equal(BoardTestReadStatus.Read, read.Status);
        Assert.Equal(ReadMethod.JsonApi, read.VerifiedPlan!.Method);
        Assert.Equal(2, setup.Calls.Count);
    }

    // ---- #476: an offer-page selector that reads no text ----------------------------------------------

    private const string StreamedMarker = "MADE-UP-OFFER-TEXT";

    /// <summary>An invented streamed offer page: an empty main, then the offer in an article after it.</summary>
    private const string StreamedOfferPage =
        $"<html><body><main></main><article><h1>{StreamedMarker} Engineer</h1><p>{StreamedMarker} We pay well.</p></article></body></html>";

    [Fact]
    public async Task AStreamedOfferPageSelectorCorrectedToTheArticleIsAcceptedWithOfferText()
    {
        await using var board = StreamedBoard();
        var setup = new ScriptedChatClient()
            .On("previous_plan", ScriptedAnswer.Reply(DetailPlanAnswer(board.Port, "article"), (double)SetupCost))
            .Respond(_ => ScriptedAnswer.Reply(DetailPlanAnswer(board.Port, "main article"), (double)SetupCost));
        var service = StreamedService(board, setup);

        var outcome = await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        Assert.Null(outcome.RefusalCode);
        var read = Assert.IsType<BoardTestReadResult>(outcome.TestRead);
        Assert.Equal(OfferPagesStatus.Working, read.OfferPages);
        Assert.Contains(read.FieldChecks, c => c is { FromPage: true, PageReason: null });
        Assert.Equal(2, setup.Calls.Count);
    }

    [Fact]
    public async Task TheDetailContentEmptyCorrectionCarriesTheSelectorAndItsPartCountsButNoOfferPageText()
    {
        await using var board = StreamedBoard();
        var setup = new ScriptedChatClient()
            .On("previous_plan", ScriptedAnswer.Reply(DetailPlanAnswer(board.Port, "article"), (double)SetupCost))
            .Respond(_ => ScriptedAnswer.Reply(DetailPlanAnswer(board.Port, "main article"), (double)SetupCost));
        var service = StreamedService(board, setup);

        await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        var second = string.Join('\n', setup.Calls[1].Messages.Where(m => m.Role == Microsoft.Extensions.AI.ChatRole.User).Select(m => m.Text));
        Assert.Contains("previous_plan: {", second, StringComparison.Ordinal);
        var result = second.Split('\n').First(l => l.StartsWith("previous_plan_result", StringComparison.Ordinal));
        Assert.Equal(
            "previous_plan_result: its offer pages were read, but gave no text: "
                + "the offer pages answered, but the detail content selector \"main article\" gave no text on any of them. "
                + "On one sample offer page its parts match: \"main\" 1 element, \"main article\" 0 elements. "
                + "An element may sit outside its visual parent in the HTML (for example on a streamed page), "
                + "so a short selector on the content itself is safer than one through its ancestors.",
            result);
        Assert.Contains("detail_content_empty", BoardPlanDiagnostics.DetailContentEmpty, StringComparison.Ordinal);
        Assert.All(setup.Calls, call => Assert.All(call.Messages, m => Assert.DoesNotContain(StreamedMarker, m.Text, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AStreamedOfferPageSelectorAnsweredEveryTimeIsAcceptedAsListOnlyAfterTheCorrections()
    {
        await using var board = StreamedBoard();
        var setup = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(DetailPlanAnswer(board.Port, "main article"), (double)SetupCost));
        var service = StreamedService(board, setup);

        var outcome = await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        Assert.Null(outcome.RefusalCode);
        var read = Assert.IsType<BoardTestReadResult>(outcome.TestRead);
        Assert.Equal(BoardTestReadStatus.Read, read.Status);
        Assert.Equal(OfferPagesStatus.NotWorking, read.OfferPages);
        Assert.Equal(1 + BoardSetupAnalyzer.MaxCorrections, setup.Calls.Count);
    }

    [Fact]
    public async Task OfferPagesThatAllAnswer403SendNoCorrectionAndAreAcceptedWithFetchFailed()
    {
        await using var board = StreamedBoard(forbidden: _ => true);
        var setup = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(DetailPlanAnswer(board.Port, "main article"), (double)SetupCost));
        var service = StreamedService(board, setup);

        var outcome = await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        Assert.Single(setup.Calls);
        Assert.Null(outcome.RefusalCode);
        var read = Assert.IsType<BoardTestReadResult>(outcome.TestRead);
        Assert.Equal(OfferPagesStatus.NotWorking, read.OfferPages);
        Assert.All(read.FieldChecks, c => Assert.Equal(BoardOfferPageReader.FetchFailedReason, c.PageReason));
    }

    [Fact]
    public async Task AMixedSampleWithOne403PageAndOneEmpty200PageSendsTheCorrectionWithCountsFromThe200Page()
    {
        await using var board = StreamedBoard(forbidden: path => path == "/o/o1");
        var setup = new ScriptedChatClient()
            .On("previous_plan", ScriptedAnswer.Reply(DetailPlanAnswer(board.Port, "article"), (double)SetupCost))
            .Respond(_ => ScriptedAnswer.Reply(DetailPlanAnswer(board.Port, "main article"), (double)SetupCost));
        var service = StreamedService(board, setup);

        var outcome = await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        Assert.Equal(2, setup.Calls.Count);
        var second = string.Join('\n', setup.Calls[1].Messages.Where(m => m.Role == Microsoft.Extensions.AI.ChatRole.User).Select(m => m.Text));
        Assert.Contains(
            "its parts match: \"main\" 1 element, \"main article\" 0 elements.", second, StringComparison.Ordinal);
        Assert.Equal(OfferPagesStatus.Working, Assert.IsType<BoardTestReadResult>(outcome.TestRead).OfferPages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoSampledOfferPageIsRequestedTwiceAcrossTheCorrection(bool firstForbidden)
    {
        await using var board = StreamedBoard(forbidden: path => firstForbidden && path == "/o/o1");
        var setup = new ScriptedChatClient()
            .On("previous_plan", ScriptedAnswer.Reply(DetailPlanAnswer(board.Port, "article"), (double)SetupCost))
            .Respond(_ => ScriptedAnswer.Reply(DetailPlanAnswer(board.Port, "main article"), (double)SetupCost));
        var service = StreamedService(board, setup);

        await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        Assert.Equal(2, setup.Calls.Count);
        var offerRequests = board.Requests.Where(r => r.Path.StartsWith("/o/", StringComparison.Ordinal)).GroupBy(r => r.Target).ToList();
        Assert.NotEmpty(offerRequests);
        Assert.All(offerRequests, g => Assert.Single(g));
    }

    [Fact]
    public async Task AJsonPathDetailContentThatReadsNothingSendsNoCorrectionAndIsAcceptedAsListOnly()
    {
        await using var board = StreamedBoard();
        var setup = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(
            DetailPlanAnswer(board.Port, "main article").Replace("\"CssSelector\", \"value\": \"main article\"", "\"JsonPath\", \"value\": \"$.description\"", StringComparison.Ordinal),
            (double)SetupCost));
        var service = StreamedService(board, setup);

        var outcome = await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        Assert.Single(setup.Calls);
        Assert.Null(outcome.RefusalCode);
        Assert.Equal(OfferPagesStatus.NotWorking, Assert.IsType<BoardTestReadResult>(outcome.TestRead).OfferPages);
    }

    private static string DetailPlanAnswer(int port, string contentSelector) => $$"""
        {
          "outcome": "plan",
          "open_url": null,
          "open_kind": null,
          "plan": {
            "method": "JsonApi",
            "listingUrlTemplate": "http://{{BoardHost}}:{{port}}/api?page={page}",
            "paging": { "start": 1, "step": 1, "maxPages": 3 },
            "items": { "itemsPath": "$.items", "idPath": "$.id", "urlPath": "$.url", "titlePath": "$.title", "contentPath": "$.content" },
            "searchOptions": [],
            "detail": { "urlPath": "$.url", "urlTemplate": null, "content": { "kind": "CssSelector", "value": "{{contentSelector}}" } },
            "listing": null,
            "embeddedJsonSelector": null
          }
        }
        """;

    /// <summary>
    /// The JSON API of <see cref="Board()"/>, with offer URLs on the server's port; each <c>/o/oN</c> is the streamed page, or
    /// 403 when <paramref name="forbidden"/> says so for its path.
    /// </summary>
    private static LoopbackHttpServer StreamedBoard(Func<string, bool>? forbidden = null, Func<ServedRequest, ServedResponse?>? planB = null)
    {
        LoopbackHttpServer? server = null;
        server = new LoopbackHttpServer(request =>
            planB?.Invoke(request) ?? (request.Path.StartsWith("/o/", StringComparison.Ordinal)
                ? forbidden?.Invoke(request.Path) == true ? new ServedResponse(403, "forbidden") : ServedResponse.Ok(StreamedOfferPage)
                : ServedResponse.Ok(request.Target.Contains("page=1", StringComparison.Ordinal)
                    ? "{\"items\":[" + string.Join(',', Enumerable.Range(1, 5).Select(i =>
                        $$"""{"id":"o{{i}}","url":"http://{{BoardHost}}:{{server!.Port}}/o/o{{i}}","title":"Offer o{{i}}","content":"snippet"}""")) + "]}"
                    : "{\"items\":[]}")));
        return server;
    }

    /// <summary>The service over <paramref name="board"/>; the extraction answer echoes the offer URL its payload carries.</summary>
    private static BoardSetupService StreamedService(
        LoopbackHttpServer board, ScriptedChatClient setup, LlmOptions? llmOptions = null, string? robots = null, ICriteriaJudge? judge = null)
    {
        var pages = new PageFetcher($"<html><body><script src=\"/api?page=1\"></script>Offers on port {board.Port}</body></html>", robots: robots);
        var analyzer = new BoardSetupAnalyzer(setup, new EmbeddedOnlyPrompts(), "JobRadarTest/1.0", _ => pages);
        var extraction = new ScriptedChatClient().Respond(user =>
        {
            if (user.Contains(BlogMarker, StringComparison.Ordinal))
            {
                return ScriptedAnswer.Reply(BlogPostExtractionAnswer(user), (double)ExtractionCost);
            }

            var url = System.Text.RegularExpressions.Regex.Match(user, $@"http://{BoardHost}:\d+/o/o\d").Value;
            return ScriptedAnswer.Reply(ExtractionAnswer.Replace("http://board.jobs.test/o/o1", url, StringComparison.Ordinal), (double)ExtractionCost);
        });
        var resolver = new StrictHostResolver().Map(BoardHost, BoardAddress);
        var testRead = new BoardTestRead(
            judge ?? new NeverJudge(), extraction, new EmbeddedOnlyPrompts(), resolver, TimeProvider.System, connector: new RecordingConnector());
        return new BoardSetupService(
            analyzer, testRead, Options.Create(new IngestionOptions { UserAgent = "JobRadarTest/1.0" }), llmOptions ?? new LlmOptions());
    }

    // ---- #479: the latest detail_content_empty plan is kept as a list-only fallback ----------------------

    /// <summary>Plan B: the same JSON API with <c>v=b</c> and no detail part; its dry read finds the one offer.</summary>
    private static string PlanBAnswer(int port, bool withOption = false) =>
        PlanAnswer(port).Replace("/api?page={page}", "/api?page={page}&v=b", StringComparison.Ordinal).Replace(
            "\"searchOptions\": []",
            withOption ? "\"searchOptions\": [ { \"parameter\": \"remote\", \"value\": \"true\", \"criterionId\": \"c1\" } ]" : "\"searchOptions\": []",
            StringComparison.Ordinal);

    /// <summary>A plan whose listing URL answers the HTML page, not JSON: its dry read matches nothing.</summary>
    private static string MatchesNothingAnswer(int port) =>
        PlanAnswer(port).Replace("/api?page={page}", "/empty?page={page}", StringComparison.Ordinal);

    private static void AssertPlanAWithItsOwnRead(BoardSetupOutcome outcome)
    {
        Assert.Null(outcome.RefusalCode);
        Assert.Null(outcome.RefusalDetail);
        var read = Assert.IsType<BoardTestReadResult>(outcome.TestRead);
        Assert.Equal(BoardTestReadStatus.Read, read.Status);
        Assert.Equal(OfferPagesStatus.NotWorking, read.OfferPages);
        Assert.EndsWith("/api?page={page}", read.VerifiedPlan!.ListingUrlTemplate, StringComparison.Ordinal);
        Assert.Equal("main article", read.VerifiedPlan.Detail!.Content.Value);
        Assert.Empty(outcome.Warnings);
    }

    [Fact]
    public async Task APlanWithEmptyOfferPagesThenTwoInvalidAnswersIsAcceptedListOnlyWithItsOwnTestRead()
    {
        await using var board = StreamedBoard();
        var setup = new ScriptedChatClient()
            .On("correction:", ScriptedAnswer.Reply("not json at all", (double)SetupCost))
            .On("previous_plan", ScriptedAnswer.Reply("not json at all", (double)SetupCost))
            .Respond(_ => ScriptedAnswer.Reply(DetailPlanAnswer(board.Port, "main article"), (double)SetupCost));
        var service = StreamedService(board, setup);

        var outcome = await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        AssertPlanAWithItsOwnRead(outcome);
        Assert.Equal(1 + BoardSetupAnalyzer.MaxCorrections, setup.Calls.Count);
    }

    [Fact]
    public async Task APlanWithEmptyOfferPagesThenCorrectedPlansThatMatchNothingIsKept()
    {
        await using var board = StreamedBoard();
        var setup = new ScriptedChatClient()
            .On("previous_plan", ScriptedAnswer.Reply(MatchesNothingAnswer(board.Port), (double)SetupCost))
            .Respond(_ => ScriptedAnswer.Reply(DetailPlanAnswer(board.Port, "main article"), (double)SetupCost));
        var service = StreamedService(board, setup);

        var outcome = await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        AssertPlanAWithItsOwnRead(outcome);
        Assert.Equal(1 + BoardSetupAnalyzer.MaxCorrections, outcome.PlansTried);
    }

    [Fact]
    public async Task APlanWithEmptyOfferPagesThenTheSetupCostLimitIsKeptWithTheBudgetsTotals()
    {
        await using var board = StreamedBoard();
        var setup = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(DetailPlanAnswer(board.Port, "main article"), (double)SetupCost));
        // Plan A's board-setup call is the only call left; the correction call is refused.
        var service = StreamedService(board, setup, new LlmOptions { Limits = { BoardSetup = { MaxCalls = "1" } } });

        var outcome = await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        AssertPlanAWithItsOwnRead(outcome);
        Assert.Single(setup.Calls);
        Assert.Equal(1, outcome.Calls);
        Assert.Equal(SetupCost, outcome.SpentUsd);
    }

    [Fact]
    public async Task APlanWithEmptyOfferPagesThenEarlyAndLateNoOffersIsKept()
    {
        await using var board = StreamedBoard();
        const string noOffers = """{"outcome":"no_offers","plan":null,"open_url":null,"open_kind":null}""";
        var early = new ScriptedChatClient()
            .On("previous_plan", ScriptedAnswer.Reply(noOffers, (double)SetupCost))
            .Respond(_ => ScriptedAnswer.Reply(DetailPlanAnswer(board.Port, "main article"), (double)SetupCost));
        var late = new ScriptedChatClient()
            .On("opened_pages", ScriptedAnswer.Reply(noOffers, (double)SetupCost))
            .On("previous_plan", ScriptedAnswer.Reply(
                $$"""{"outcome":"open_page","plan":null,"open_url":"http://{{BoardHost}}:{{board.Port}}/jobs","open_kind":"listing"}""", (double)SetupCost))
            .Respond(_ => ScriptedAnswer.Reply(DetailPlanAnswer(board.Port, "main article"), (double)SetupCost));

        var earlyOutcome = await StreamedService(board, early).SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);
        var lateOutcome = await StreamedService(board, late).SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        AssertPlanAWithItsOwnRead(earlyOutcome);
        AssertPlanAWithItsOwnRead(lateOutcome);
        Assert.Contains(late.Calls, c => c.Messages.Any(m => m.Text.Contains("opened_pages", StringComparison.Ordinal)));
    }

    public static TheoryData<string> LaterTestReadEndings => new() { "fetch failure", "cost limit", "no offers" };

    [Theory]
    [MemberData(nameof(LaterTestReadEndings))]
    public async Task APlanWithEmptyOfferPagesIsKeptWhenTheAcceptedLaterPlansTestReadEndsWithoutOffers(string ending)
    {
        var judge = new PricedJudge();
        await using var board = StreamedBoard(planB: request => !judge.PlanBServed(request.Target.Contains("v=b", StringComparison.Ordinal)) ? null
            : ending == "fetch failure" ? new ServedResponse(500, "down")
            : ending == "no offers" ? ServedResponse.Ok("{\"items\":[]}")
            : ServedResponse.Ok($$"""{"items":[{"id":"b1","url":"http://{{BoardHost}}/o/b1","title":"Offer b1","content":"{{PlanBMarker}}"},{"id":"b2","url":"http://{{BoardHost}}/o/b2","title":"Offer b2","content":"{{PlanBMarker}}"}]}"""));
        var setup = new ScriptedChatClient()
            .On("previous_plan", ScriptedAnswer.Reply(PlanBAnswer(board.Port, withOption: ending == "cost limit"), (double)SetupCost))
            .Respond(_ => ScriptedAnswer.Reply(DetailPlanAnswer(board.Port, "main article"), (double)SetupCost));
        // Plan B's listing path is disallowed, so its own warnings would differ from plan A's.
        const string robots = "User-agent: *\nDisallow: /api?page=1&";
        // Plan B's search option makes its test read judge each offer; the first judgment spends the setup's USD cap, so
        // the next judge call is refused and plan B's test read ends with CostLimit.
        var criteria = ending == "cost limit"
            ? new SourceCriteria([new SourceCriterion("c1", SourceCriterionKind.WorkMode, "Fully remote work")])
            : new SourceCriteria([]);
        var service = StreamedService(board, setup, robots: robots, judge: judge);

        var outcome = await service.SetUpAsync(Address(board), criteria, CancellationToken.None);

        AssertPlanAWithItsOwnRead(outcome);
        Assert.Equal(2, setup.Calls.Count);
        Assert.Contains(board.Requests, r => r.Target.Contains("v=b", StringComparison.Ordinal));
    }

    private const string PlanBMarker = "MADE-UP-PLAN-B";

    /// <summary>
    /// Every criterion meets; once plan B's listing was served, a judgment costs more than the setup's whole USD cap.
    /// </summary>
    private sealed class PricedJudge : ICriteriaJudge
    {
        private int _planB;

        public bool PlanBServed(bool served)
        {
            if (served)
            {
                Interlocked.Exchange(ref _planB, 1);
            }

            return served;
        }

        public Task<CriteriaJudgment> JudgeAsync(string offerText, SourceCriteria criteria, CancellationToken cancellationToken) =>
            Task.FromResult(new CriteriaJudgment(
                criteria.Criteria.Select(c => new CriterionVerdict(
                    c.Id, CriterionVerdictStatus.Answered, CriterionAnswer.Meets, new CriterionProbabilities(0.8, 0.1, 0.1))).ToList(),
                Volatile.Read(ref _planB) == 1 ? 1m : 0m,
                null));
    }

    [Fact]
    public async Task APlanWithEmptyOfferPagesThenSignInRequiredStaysARefusal()
    {
        await using var board = StreamedBoard();
        var setup = new ScriptedChatClient()
            .On("previous_plan", ScriptedAnswer.Reply("""{"outcome":"sign_in_required","plan":null,"open_url":null,"open_kind":null}""", (double)SetupCost))
            .Respond(_ => ScriptedAnswer.Reply(DetailPlanAnswer(board.Port, "main article"), (double)SetupCost));

        var outcome = await StreamedService(board, setup).SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        Assert.Equal(BoardSetupRefusals.SignInRequired, outcome.RefusalCode);
        Assert.Equal(BoardSetupRefusalDetails.SignInRequired, outcome.RefusalDetail);
        Assert.Null(outcome.TestRead);
    }

    [Fact]
    public async Task APlanWithEmptyOfferPagesThenABlogFeedUntilTheCorrectionsRunOutStaysNotJobOffers()
    {
        await using var board = StreamedBoard(planB: request => request.Path == "/blog.xml" ? ServedResponse.Ok(BlogFeed) : null);
        var setup = new ScriptedChatClient()
            .On("previous_plan", ScriptedAnswer.Reply(FeedPlanAnswer(board.Port), (double)SetupCost))
            .Respond(_ => ScriptedAnswer.Reply(DetailPlanAnswer(board.Port, "main article"), (double)SetupCost));

        var outcome = await StreamedService(board, setup).SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        Assert.Equal(BoardSetupRefusals.NotJobOffers, outcome.RefusalCode);
        Assert.Equal(BoardSetupRefusalDetails.NotJobOffers, outcome.RefusalDetail);
        Assert.Null(outcome.TestRead);
        Assert.Equal(1 + BoardSetupAnalyzer.MaxCorrections, setup.Calls.Count);
    }

    private static string FeedPlanAnswer(int port) => $$"""
        {
          "outcome": "plan",
          "open_url": null,
          "open_kind": null,
          "plan": {
            "method": "Feed",
            "listingUrlTemplate": "http://{{BoardHost}}:{{port}}/blog.xml",
            "paging": { "start": 1, "step": 1, "maxPages": 1 },
            "items": null,
            "searchOptions": [],
            "detail": null,
            "listing": null,
            "embeddedJsonSelector": null
          }
        }
        """;

    // ---- #450: an unreadable feed and the fixed refusal detail ---------------------------------------------

    private const string MalformedFeed = "<rss><channel><item>";

    [Fact]
    public async Task AFeedPlanWhoseDryReadPageIsNotWellFormedXmlGoesBackWithTheFixedReasonAndTheValidPlanThatFollowsIsTestRead()
    {
        await using var board = Board();
        var setup = new ScriptedChatClient()
            .On("could not be read as XML", ScriptedAnswer.Reply(PlanAnswer(board.Port), (double)SetupCost))
            .Respond(_ => ScriptedAnswer.Reply(FeedPathPlanAnswer(board.Port), (double)SetupCost));
        var service = Service(board, setup, feedForDryRead: MalformedFeed);

        var outcome = await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        Assert.Equal(2, setup.Calls.Count);
        var second = string.Join('\n', setup.Calls[1].Messages.Where(m => m.Role == Microsoft.Extensions.AI.ChatRole.User).Select(m => m.Text));
        var beforeFences = second[..second.IndexOf("<untrusted_data", StringComparison.Ordinal)];
        Assert.Contains(
            "previous_plan_result: its first listing page gave no offers: " + new BoardPlanDiagnostic(BoardPlanDiagnostics.FeedUnreadable).Sentence(),
            beforeFences,
            StringComparison.Ordinal);
        Assert.DoesNotContain(MalformedFeed, second, StringComparison.Ordinal);
        Assert.DoesNotContain("not closed", second, StringComparison.Ordinal);
        Assert.Null(outcome.RefusalCode);
        Assert.Equal(BoardTestReadStatus.Read, Assert.IsType<BoardTestReadResult>(outcome.TestRead).Status);
    }

    [Fact]
    public async Task AFeedThatTheTestReadCantParseGivesTestReadFailedWithFeedUnreadableAndTheSetupsBudget()
    {
        await using var board = Board(_ => ServedResponse.Ok(MalformedFeed));
        var service = Service(board, Answer(ScriptedAnswer.Reply(FeedPathPlanAnswer(board.Port), (double)SetupCost)), feedForDryRead: OneItemFeed);

        var outcome = await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        Assert.Equal(BoardSetupPageCodes.TestReadFailed, outcome.RefusalCode);
        Assert.Equal(BoardSetupRefusalDetails.FeedUnreadable, outcome.RefusalDetail);
        Assert.Equal(1, outcome.Calls);
        Assert.Equal(SetupCost, outcome.SpentUsd);
    }

    public static TheoryData<string, string, string> Refusals => new()
    {
        { "missing model", BoardSetupRefusals.SetupFailed, BoardSetupRefusalDetails.ModelNotConfigured },
        { "failed call", BoardSetupRefusals.SetupFailed, BoardSetupRefusalDetails.CallFailed },
        { "input too large", BoardSetupRefusals.SetupFailed, BoardSetupRefusalDetails.InputTooLarge },
        { "rejected answer", BoardSetupRefusals.SetupFailed, BoardSetupRefusalDetails.AnswerInvalid },
        { "page cap", BoardSetupRefusals.NoListingFound, BoardSetupRefusalDetails.PageCap },
        { "no offers", BoardSetupRefusals.NoOffers, BoardSetupRefusalDetails.NoOffers },
        { "unreadable feed", BoardSetupPageCodes.TestReadFailed, BoardSetupRefusalDetails.FeedUnreadable },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task EachRefusalWritesOneWarningAndTagsTheRunSpanWithItsCodeAndFixedDetail(string scenario, string code, string detail)
    {
        await using var board = scenario switch
        {
            "no offers" => Board(_ => ServedResponse.Ok("{\"items\":[]}")),
            "unreadable feed" => Board(_ => ServedResponse.Ok(MalformedFeed)),
            _ => Board(),
        };
        var pageCalls = 0;
        ScriptedAnswer Scripted(string _) => scenario switch
        {
            "missing model" => ScriptedAnswer.Throw(new LlmNotConfiguredException("Llm:Steps:BoardSetup:Model", "is missing")),
            "failed call" => ScriptedAnswer.Throw(new LlmRequestFailedException(500, "http")),
            "input too large" => ScriptedAnswer.Throw(new LlmInputTooLargeException(LlmSteps.BoardSetup, "MaxInputTokens")),
            "rejected answer" => ScriptedAnswer.Reply("not json at all"),
            "page cap" => ScriptedAnswer.Reply(
                $$"""{"outcome":"open_page","plan":null,"open_url":"http://{{BoardHost}}:{{board.Port}}/p{{pageCalls++}}","open_kind":"listing"}"""),
            "unreadable feed" => ScriptedAnswer.Reply(FeedPathPlanAnswer(board.Port)),
            _ => ScriptedAnswer.Reply(PlanAnswer(board.Port)),
        };
        var logs = new CollectingLoggerProvider();
        using var loggers = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var service = Service(board, new ScriptedChatClient().Respond(Scripted), loggers.CreateLogger<BoardSetupService>(), OneItemFeed);
        using var capture = new SpanCapture();

        var outcome = await capture.RunAsync(() => service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None));

        Assert.Equal(code, outcome.RefusalCode);
        Assert.Equal(detail, outcome.RefusalDetail);
        var entry = Assert.Single(logs.Entries, e => e.Category == typeof(BoardSetupService).FullName);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Equal(code, entry.State.Single(p => p.Key == "RefusalCode").Value);
        Assert.Equal(detail, entry.State.Single(p => p.Key == "RefusalDetail").Value);
        Assert.Null(entry.Exception);
        var run = Assert.Single(capture.Spans, s => s.OperationName == BoardSetupService.SpanName);
        Assert.Equal(code, run.GetTagItem(BoardSetupAnalyzer.OutcomeTag));
        Assert.Equal(detail, run.GetTagItem(BoardSetupAnalyzer.RefusalReasonTag));
        var analyzerSpan = Assert.Single(capture.Spans, s => s.OperationName == BoardSetupAnalyzer.SpanName);
        Assert.Equal(run.SpanId, analyzerSpan.ParentSpanId);
        if (analyzerSpan.GetTagItem(BoardSetupAnalyzer.OutcomeTag) is not "success")
        {
            Assert.Equal(detail, analyzerSpan.GetTagItem(BoardSetupAnalyzer.RefusalReasonTag));
        }
    }

    [Fact]
    public async Task ASuccessfulSetupWritesNoRefusalLineAndItsSpansCarrySuccessWithoutAReasonTag()
    {
        await using var board = Board();
        var logs = new CollectingLoggerProvider();
        using var loggers = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var service = Service(board, Answer(ScriptedAnswer.Reply(PlanAnswer(board.Port), (double)SetupCost)), loggers.CreateLogger<BoardSetupService>());
        using var capture = new SpanCapture();

        var outcome = await capture.RunAsync(() => service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None));

        Assert.Null(outcome.RefusalCode);
        Assert.Null(outcome.RefusalDetail);
        Assert.DoesNotContain(logs.Entries, e => e.Category == typeof(BoardSetupService).FullName);
        foreach (var name in new[] { BoardSetupService.SpanName, BoardSetupAnalyzer.SpanName })
        {
            var span = Assert.Single(capture.Spans, s => s.OperationName == name);
            Assert.Equal("success", span.GetTagItem(BoardSetupAnalyzer.OutcomeTag));
            Assert.Null(span.GetTagItem(BoardSetupAnalyzer.RefusalReasonTag));
        }
    }

    private const string OneItemFeed =
        $"<rss><channel><item><guid>f1</guid><link>http://{BoardHost}/o/f1</link><title>Offer f1</title><description>snippet</description></item></channel></rss>";

    private static string FeedPathPlanAnswer(int port) => $$"""
        {
          "outcome": "plan", "open_url": null, "open_kind": null,
          "plan": {
            "method": "Feed", "listingUrlTemplate": "http://{{BoardHost}}:{{port}}/feed", "paging": { "start": 1, "step": 1, "maxPages": 1 },
            "items": null, "searchOptions": [], "detail": null, "listing": null, "embeddedJsonSelector": null
          }
        }
        """;

    /// <summary>A made-up blog: three posts with titles and text, no job content.</summary>
    private const string BlogFeed = $$"""
        <rss version="2.0"><channel><title>Made-up engineering blog</title>
          <item><guid>post-1</guid><link>http://{{BoardHost}}/posts/1</link><title>{{BlogMarker}} 1: our new office plants</title><description>{{BlogMarker}} We repotted the ferns.</description></item>
          <item><guid>post-2</guid><link>http://{{BoardHost}}/posts/2</link><title>{{BlogMarker}} 2: a recipe for soup</title><description>{{BlogMarker}} Boil the water first.</description></item>
          <item><guid>post-3</guid><link>http://{{BoardHost}}/posts/3</link><title>{{BlogMarker}} 3: team picnic photos</title><description>{{BlogMarker}} It rained.</description></item>
        </channel></rss>
        """;

    private static ScriptedChatClient Answer(ScriptedAnswer answer) => new ScriptedChatClient().Respond(_ => answer);

    /// <summary>
    /// Records the spans of one run only: a root span of its own is the parent, so spans of tests running in parallel
    /// are left out.
    /// </summary>
    private sealed class SpanCapture : IDisposable
    {
        private static readonly ActivitySource Root = new("BoardSetupServiceTests");
        private readonly ConcurrentQueue<Activity> _spans = new();
        private readonly ActivityListener _listener;
        private ActivityTraceId _trace;

        public SpanCapture()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name is "JobRadar" or "BoardSetupServiceTests",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = _spans.Enqueue,
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public IReadOnlyList<Activity> Spans => _spans.Where(s => s.TraceId == _trace && s.Source.Name == "JobRadar").ToList();

        public async Task<T> RunAsync<T>(Func<Task<T>> run)
        {
            using var root = Root.StartActivity("test");
            _trace = root!.TraceId;
            return await run();
        }

        public void Dispose() => _listener.Dispose();
    }

    private static Uri Address(LoopbackHttpServer board) => new($"http://{BoardHost}:{board.Port}/");

    private static string PlanAnswer(int port) => $$"""
        {
          "outcome": "plan",
          "open_url": null,
          "open_kind": null,
          "plan": {
            "method": "JsonApi",
            "listingUrlTemplate": "http://{{BoardHost}}:{{port}}/api?page={page}",
            "paging": { "start": 1, "step": 1, "maxPages": 3 },
            "items": { "itemsPath": "$.items", "idPath": "$.id", "urlPath": "$.url", "titlePath": "$.title", "contentPath": "$.content" },
            "searchOptions": [],
            "detail": null,
            "listing": null,
            "embeddedJsonSelector": null
          }
        }
        """;

    /// <summary>Page 1 of the API has five offers, every other page none.</summary>
    private static LoopbackHttpServer Board(Func<ServedRequest, ServedResponse> respond) => new(respond);

    private static LoopbackHttpServer Board() => new(request => ServedResponse.Ok(
        request.Target.StartsWith("/blog.xml", StringComparison.Ordinal) ? BlogFeed
        : request.Target.Contains("page=1", StringComparison.Ordinal)
            ? "{\"items\":[" + string.Join(',', Enumerable.Range(1, 5).Select(i =>
                $$"""{"id":"o{{i}}","url":"http://{{BoardHost}}/o/o{{i}}","title":"Offer o{{i}}","content":"snippet"}""")) + "]}"
            : "{\"items\":[]}"));

    private static BoardSetupService Service(LoopbackHttpServer board, ScriptedAnswer setupAnswer) =>
        Service(board, new ScriptedChatClient().Respond(_ => setupAnswer));

    private static BoardSetupService Service(
        LoopbackHttpServer board, ScriptedChatClient setup, ILogger<BoardSetupService>? logger = null, string? feedForDryRead = null)
    {
        var pages = new PageFetcher($"<html><body><script src=\"/api?page=1\"></script>Offers on port {board.Port}</body></html>", feedForDryRead);
        var analyzer = new BoardSetupAnalyzer(setup, new EmbeddedOnlyPrompts(), "JobRadarTest/1.0", _ => pages);
        // A blog post's extraction finds no offer fields; an offer's finds its company.
        var extraction = new ScriptedChatClient().Respond(user =>
            ScriptedAnswer.Reply(user.Contains(BlogMarker, StringComparison.Ordinal) ? BlogPostExtractionAnswer(user) : ExtractionAnswer, (double)ExtractionCost));
        var resolver = new StrictHostResolver().Map(BoardHost, BoardAddress);
        var testRead = new BoardTestRead(
            new NeverJudge(), extraction, new EmbeddedOnlyPrompts(), resolver, TimeProvider.System, connector: new RecordingConnector());
        return new BoardSetupService(analyzer, testRead, Options.Create(new IngestionOptions { UserAgent = "JobRadarTest/1.0" }), new LlmOptions(), logger);
    }

    /// <summary>No company, location, skill or salary; the url is the post's own, so the answer is valid.</summary>
    private static string BlogPostExtractionAnswer(string user)
    {
        var post = Enumerable.Range(1, 3).First(i => user.Contains($"http://{BoardHost}/posts/{i}", StringComparison.Ordinal));
        return $$"""
            {"title":"Post","company":null,"seniority":null,"contractTypes":[],"salaryRanges":[],"workMode":null,"locations":[],"requiredSkills":[],"niceToHaveSkills":[],"postedDate":null,"url":"http://{{BoardHost}}/posts/{{post}}"}
            """;
    }

    private const string ExtractionAnswer = """
        {"title":"Offer","company":"Example Made-up Co","seniority":null,"seniority":null,"contractTypes":[],"salaryRanges":[],"workMode":null,"locations":[],"requiredSkills":[],"niceToHaveSkills":[],"postedDate":null,"url":"http://board.jobs.test/o/o1"}
        """;

    /// <summary>
    /// Answers the board's pages with the same synthetic page and the API (the setup's dry read) with one offer;
    /// robots.txt is 404, and <c>/feed</c> answers <paramref name="feed"/> when given.
    /// </summary>
    private sealed class PageFetcher(string page, string? feed = null, string? robots = null) : IPublicSourceFetcher
    {
        public Task<string> FetchAsync(Uri uri, CancellationToken cancellationToken) => uri.AbsolutePath switch
        {
            "/robots.txt" when robots is not null => Task.FromResult(robots),
            "/robots.txt" => throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.HttpStatus, 404),
            "/blog.xml" => Task.FromResult(BlogFeed),
            "/feed" when feed is not null => Task.FromResult(feed),
            "/api" => Task.FromResult($$"""{"items":[{"id":"o1","url":"http://{{BoardHost}}/o/o1","title":"Offer o1","content":"snippet"}]}"""),
            _ => Task.FromResult(page),
        };

        public void Dispose()
        {
        }
    }

    /// <summary>Empty criteria need no judge: any call fails the test.</summary>
    private sealed class NeverJudge : ICriteriaJudge
    {
        public Task<CriteriaJudgment> JudgeAsync(string offerText, SourceCriteria criteria, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The judge is not called with empty criteria.");
    }

    private sealed class EmbeddedOnlyPrompts : IPromptProvider
    {
        public Task<PromptResolution> GetAsync(string name, CancellationToken cancellationToken) =>
            Task.FromResult(PromptResolution.Embedded(name, EmbeddedPrompts.Text(name)));
    }
}
