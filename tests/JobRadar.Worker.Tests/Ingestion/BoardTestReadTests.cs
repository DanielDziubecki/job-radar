using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Criteria;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>
/// The test read of a candidate read plan (#265) against a synthetic JSON-API board on a loopback server. The board
/// answers per query parameter; the fake judge reads markers such as <c>c1=meets</c> or <c>c1=fails</c> in the payload
/// (no marker: unclear; <c>judge=fail</c>: a failed call).
/// </summary>
public sealed partial class BoardTestReadTests
{
    private const string BoardHost = "board.jobs.test";
    private const string BoardAddress = "93.184.216.34";
    private const decimal CallCost = 0.0125m;
    private const decimal ExtractionCost = 0.0025m;

    private static readonly SourceCriteria Criteria = new([
        new SourceCriterion("c1", SourceCriterionKind.Skill, ".NET"),
        new SourceCriterion("c2", SourceCriterionKind.WorkMode, "Remote"),
        new SourceCriterion("c3", SourceCriterionKind.Location, "Warsaw"),
    ]);

    /// <summary>The offers of the read without options: id and content markers.</summary>
    private static readonly Dictionary<string, string> Offers = new(StringComparer.Ordinal)
    {
        ["o1"] = "c1=meets c2=meets",
        ["o2"] = "c1=meets c2=fails",
        ["o3"] = "c1=fails c2=meets",
        ["o4"] = "c1=fails c2=fails",
    };

    [Fact]
    public async Task AnOptionThatReturnsExactlyTheMatchingOffersIsKeptAndItsCriterionIsAppliedByTheBoard()
    {
        await using var board = Board(new() { ["skill"] = ["o1", "o2"] });
        var judge = new FakeJudge();

        var result = await Run(board, judge, Option("skill", "c1"));

        Assert.Equal(BoardTestReadStatus.Read, result.Status);
        Assert.Equal(["skill"], Assert.IsType<ReadPlan>(result.VerifiedPlan).SearchOptions.Select(o => o.Parameter));
        Assert.Contains("c1", result.AppliedCriteria);
        Assert.DoesNotContain("c1", result.JudgedAfterReading);
        Assert.Empty(result.DroppedOptions);
    }

    [Fact]
    public async Task AnOptionTheBoardIgnoresIsDroppedAsNotNarrowing()
    {
        await using var board = Board(new() { ["ignored"] = ["o1", "o2", "o3", "o4"] });

        var result = await Run(board, new FakeJudge(), Option("ignored", "c1"));

        AssertDropped(result, "ignored", "c1", BoardTestRead.NotNarrowingReason);
    }

    [Fact]
    public async Task AnOptionWhoseReadReturnsNothingIsDroppedAsNoOffers()
    {
        await using var board = Board(new() { ["empty"] = [] });

        var result = await Run(board, new FakeJudge(), Option("empty", "c1"));

        AssertDropped(result, "empty", "c1", BoardTestRead.NoOffersReason);
    }

    [Fact]
    public async Task AnOptionThatReturnsAnOfferFailingItsCriterionIsDroppedAsFailsCriterion()
    {
        await using var board = Board(new() { ["skill"] = ["o1", "o3"] });

        var result = await Run(board, new FakeJudge(), Option("skill", "c1"));

        AssertDropped(result, "skill", "c1", BoardTestRead.FailsCriterionReason);
    }

    [Fact]
    public async Task AnOptionThatLeavesOutAMatchingOfferOfTheUnfilteredReadIsDroppedAsHidesMatch()
    {
        await using var board = Board(new() { ["skill"] = ["o1"] });

        var result = await Run(board, new FakeJudge(), Option("skill", "c1"));

        AssertDropped(result, "skill", "c1", BoardTestRead.HidesMatchReason);
    }

    [Fact]
    public async Task AnOptionWhoseCriterionNoUnfilteredOfferMeetsIsDroppedAsUndetermined()
    {
        // The option read returns an offer meeting c3 that the unfiltered read didn't show; no unfiltered offer meets c3.
        var offers = new Dictionary<string, string>(Offers) { ["o6"] = "c3=meets" };
        await using var board = Board(new() { ["city"] = ["o6"] }, offers, unfiltered: ["o1", "o2", "o3", "o4"]);

        var result = await Run(board, new FakeJudge(), Option("city", "c3"));

        AssertDropped(result, "city", "c3", BoardTestRead.UndeterminedReason);
    }

    [Fact]
    public async Task AnOptionMissingAMatchingOfferWhileItsReadFilledBothPagesIsDroppedAsUndetermined()
    {
        // The unfiltered read has o1, o2 on page 1 and nothing after; the option read has o1 on page 1 and a new
        // matching offer on page 2, so o2 may be on a later page.
        var offers = new Dictionary<string, string>(Offers) { ["o5"] = "c1=meets" };
        await using var board = Board(
            new() { ["skill"] = ["o1"] },
            offers,
            unfiltered: ["o1", "o2", "o3", "o4"],
            secondPage: new() { ["skill"] = ["o5"] });

        var result = await Run(board, new FakeJudge(), Option("skill", "c1"));

        AssertDropped(result, "skill", "c1", BoardTestRead.UndeterminedReason);
    }

    [Fact]
    public async Task AnOptionIsDroppedAsUndeterminedWhenTheJudgeFailsForAnOfferTheDecisionNeeds()
    {
        var offers = new Dictionary<string, string>(Offers) { ["o4"] = "judge=fail" };
        await using var board = Board(new() { ["skill"] = ["o1", "o2"] }, offers);

        var result = await Run(board, new FakeJudge(), Option("skill", "c1"));

        AssertDropped(result, "skill", "c1", BoardTestRead.UndeterminedReason);
    }

    [Fact]
    public async Task EveryReadFetchesAtMostTwoListingPagesEvenWhenTheBoardAlwaysHasANextPage()
    {
        await using var server = new LoopbackHttpServer(request =>
        {
            var page = QueryValue(request.Target, "page");
            var tag = request.Target.Contains("skill", StringComparison.Ordinal) ? "s" : request.Target.Contains("remote", StringComparison.Ordinal) ? "r" : "u";
            return ServedResponse.Ok(Items([($"{tag}{page}", "c1=meets c2=meets")]));
        });

        await Run(server, new FakeJudge(), Option("skill", "c1"), Option("remote", "c2"));

        var listing = server.Requests.Where(r => r.Path == "/api").ToList();
        Assert.Equal(2, listing.Count(r => !r.Target.Contains("skill", StringComparison.Ordinal) && !r.Target.Contains("remote", StringComparison.Ordinal)));
        Assert.Equal(2, listing.Count(r => r.Target.Contains("skill=", StringComparison.Ordinal)));
        Assert.Equal(2, listing.Count(r => r.Target.Contains("remote=", StringComparison.Ordinal)));
        Assert.True(listing.Count <= 2 * (2 + 1));
    }

    [Fact]
    public async Task TheCostSpentIsTheSumOfTheReportedCostOfEveryJudgeAndExtractionCall()
    {
        var offers = new Dictionary<string, string>(Offers) { ["o5"] = "c2=meets" };
        await using var board = Board(new() { ["skill"] = ["o1", "o2"], ["remote"] = ["o1", "o3", "o5"] }, offers);
        var judge = new FakeJudge();

        var extraction = Extraction();

        var result = await Run(board, judge, extraction, detail: false, null, Option("skill", "c1"), Option("remote", "c2"));

        Assert.NotEmpty(judge.Calls);
        Assert.NotEmpty(extraction.Calls);
        Assert.Equal((judge.Calls.Count * CallCost) + (extraction.Calls.Count * ExtractionCost), result.CostSpent);
        Assert.True(judge.Calls.Count <= offers.Count + (5 * 2));
    }

    [Fact]
    public async Task FirstPageOffersCountsTheDistinctOffersOfPageOneOfTheReadWithoutOptions()
    {
        // Page 1 has o1..o3 (o2 twice), page 2 adds o4 and o5.
        await using var server = new LoopbackHttpServer(request => ServedResponse.Ok(QueryValue(request.Target, "page") switch
        {
            "1" => Items([("o1", "c1=meets"), ("o2", "c1=meets"), ("o2", "c1=meets"), ("o3", "c1=meets")]),
            "2" => Items([("o4", "c1=meets"), ("o5", "c1=meets")]),
            _ => Items([]),
        }));

        var result = await Run(server, new FakeJudge());

        Assert.Equal(BoardTestReadStatus.Read, result.Status);
        Assert.Equal(3, result.FirstPageOffers);
    }

    [Fact]
    public async Task FirstPageOffersIsZeroWhenTheBoardHasNoOffers()
    {
        await using var server = new LoopbackHttpServer(_ => ServedResponse.Ok(Items([])));

        var result = await Run(server, new FakeJudge());

        Assert.Equal(BoardTestReadStatus.NoOffers, result.Status);
        Assert.Equal(0, result.FirstPageOffers);
    }

    [Fact]
    public async Task ABoardWhoseUnfilteredReadHasNoOffersGivesNoOffersWithoutAnyJudgeCall()
    {
        await using var server = new LoopbackHttpServer(_ => ServedResponse.Ok(Items([])));
        var judge = new FakeJudge();

        var result = await Run(server, judge, Option("skill", "c1"));

        Assert.Equal(BoardTestReadStatus.NoOffers, result.Status);
        Assert.Empty(Assert.IsType<ReadPlan>(result.VerifiedPlan).SearchOptions);
        Assert.Empty(result.AppliedCriteria);
        Assert.Empty(judge.Calls);
        Assert.Equal(0m, result.CostSpent);
    }

    [Fact]
    public async Task TheResultHoldsTheVerifiedPlanSamplesFromTheKeptReadAndBothCriteriaLists()
    {
        await using var board = Board(new() { ["skill"] = ["o1", "o2"], ["ignored"] = ["o1", "o2", "o3", "o4"] });

        var result = await Run(board, new FakeJudge(), Option("skill", "c1"), Option("ignored", "c2"));

        Assert.Equal(["skill"], Assert.IsType<ReadPlan>(result.VerifiedPlan).SearchOptions.Select(o => o.Parameter));
        Assert.Equal(5, Assert.IsType<ReadPlan>(result.VerifiedPlan).Paging.MaxPages);
        Assert.Equal(
            [new BoardTestSample("Offer o1", $"http://{BoardHost}/o/o1"), new BoardTestSample("Offer o2", $"http://{BoardHost}/o/o2")],
            result.Samples);
        Assert.Equal(["c1"], result.AppliedCriteria);
        Assert.Equal(["c2", "c3"], result.JudgedAfterReading);
        var dropped = Assert.Single(result.DroppedOptions);
        Assert.Equal("ignored", dropped.Option.Parameter);
        Assert.Equal(BoardTestRead.NotNarrowingReason, dropped.Reason);
    }

    [Fact]
    public async Task WithoutAKeptOptionTheSamplesComeFromTheUnfilteredReadCappedAtFive()
    {
        var offers = Enumerable.Range(1, 7).ToDictionary(i => $"x{i}", _ => "c1=meets", StringComparer.Ordinal);
        await using var board = Board(new() { ["empty"] = [] }, offers);

        var result = await Run(board, new FakeJudge(), Option("empty", "c1"));

        Assert.Equal(["x1", "x2", "x3", "x4", "x5"], result.Samples.Select(s => s.Title![6..]));
        Assert.Empty(result.AppliedCriteria);
        Assert.Equal(["c1", "c2", "c3"], result.JudgedAfterReading);
    }

    [Fact]
    public async Task ATestReadOfAnHtmlListingPlanKeepsItsListingSelectorsInTheVerifiedPlan()
    {
        await using var server = new LoopbackHttpServer(request => ServedResponse.Ok(QueryValue(request.Target, "skill") is null
            ? HtmlPage([("o1", "c1=meets"), ("o2", "c1=meets"), ("o3", "c1=fails")], next: null)
            : HtmlPage([("o1", "c1=meets"), ("o2", "c1=meets")], next: null)));
        var listing = new ListingSelectors("li.offer", "a.go", "h3", "p.lead", "a.next");

        var result = await RunHtml(server, listing, Option("skill", "c1"));

        Assert.Equal(BoardTestReadStatus.Read, result.Status);
        Assert.Equal(ReadMethod.HtmlListing, Assert.IsType<ReadPlan>(result.VerifiedPlan).Method);
        Assert.Equal(listing, Assert.IsType<ReadPlan>(result.VerifiedPlan).Listing);
        Assert.Equal(["skill"], Assert.IsType<ReadPlan>(result.VerifiedPlan).SearchOptions.Select(o => o.Parameter));
        Assert.Equal(["c1"], result.AppliedCriteria);
    }

    [Fact]
    public async Task ATestReadOfAnEmbeddedJsonPlanReadsTheScriptsOffersAndKeepsItsSelectorInTheVerifiedPlan()
    {
        const string selector = "script[type=\"application/ld+json\"]";
        await using var server = new LoopbackHttpServer(request => ServedResponse.Ok(
            "<html><head><script>{\"items\":[]}</script><script type=\"application/ld+json\">"
            + (QueryValue(request.Target, "page") == "1" ? Items([("e1", "c1=meets"), ("e2", "c1=fails")]) : Items([]))
            + "</script></head><body><ul><li class=\"offer\"><a href=\"/o/decoy\">Decoy</a></li></ul></body></html>"));
        var resolver = new StrictHostResolver().Map(BoardHost, BoardAddress);
        var plan = new ReadPlan(
            ReadMethod.JsonApi, BoardHost, $"http://{BoardHost}:{server.Port}/jobs?page={{page}}", new ReadPaging(1, 1, 5),
            new ItemLocators("$.items", "$.id", "$.url", "$.title", "$.content"), [], null, null, selector);
        var settings = new OfferSourceSettings("board", "Board", "JobRadarTest/1.0", 60_000, TimeSpan.FromDays(1), null);

        var result = await TestRead(new FakeJudge(), resolver, Extraction())
            .RunAsync(settings, plan, Criteria, BoardSetupBudget.Create(new LlmOptions()), CancellationToken.None);

        Assert.Equal(BoardTestReadStatus.Read, result.Status);
        Assert.Equal(
            [new BoardTestSample("Offer e1", $"http://{BoardHost}/o/e1"), new BoardTestSample("Offer e2", $"http://{BoardHost}/o/e2")],
            result.Samples);
        Assert.Equal(selector, Assert.IsType<ReadPlan>(result.VerifiedPlan).EmbeddedJsonSelector);
    }

    [Fact]
    public async Task AnHtmlOptionReadPagedByNextLinkThatFillsBothPagesAndMissesAMatchIsDroppedAsUndetermined()
    {
        // The unfiltered read has o1..o4 on one page; the option read has o1 on page 1 and a new matching o5 on page 2,
        // each with a next link, so the missing o2 may be on a later page.
        await using var server = new LoopbackHttpServer(request =>
        {
            var option = QueryValue(request.Target, "skill") is not null;
            return ServedResponse.Ok(request.Path switch
            {
                "/jobs" when !option => HtmlPage([("o1", "c1=meets"), ("o2", "c1=meets"), ("o3", "c1=fails"), ("o4", "c1=fails")], next: null),
                "/jobs" => HtmlPage([("o1", "c1=meets")], next: "/jobs/p2?skill=yes"),
                _ => HtmlPage([("o5", "c1=meets")], next: "/jobs/p3?skill=yes"),
            });
        });
        var listing = new ListingSelectors("li.offer", "a.go", "h3", "p.lead", "a.next");

        var result = await RunHtml(server, listing, Option("skill", "c1"));

        Assert.Equal(2, server.Requests.Count(r => QueryValue(r.Target, "skill") is not null));
        AssertDropped(result, "skill", "c1", BoardTestRead.UndeterminedReason);
    }

    [Fact]
    public async Task ASnippetOnlyListingWithADetailPartGetsPayContractAndRequirementsFoundFromTheOfferPages()
    {
        await using var board = DetailBoard(ids: 5, page: _ => ServedResponse.Ok(PageJson("pay=yes contract=yes skills=yes")));

        var result = await Run(board, new FakeJudge(), Extraction(), detail: true, null);

        Assert.Equal(BoardTestReadStatus.Read, result.Status);
        Assert.Equal(OfferPagesStatus.Working, result.OfferPages);
        Assert.Equal(5, result.Samples.Count);
        Assert.Equal(BoardTestRead.OfferPageCap, result.FieldChecks.Count);
        Assert.All(result.FieldChecks, check =>
        {
            Assert.True(check.FromPage);
            Assert.Null(check.PageReason);
            Assert.Null(check.NotCheckedReason);
            Assert.Equal((FieldMark.Found, FieldMark.Found, FieldMark.Found), (check.Pay, check.ContractType, check.Requirements));
        });
    }

    [Fact]
    public async Task OfferPagesWithoutPayGetPayMarkedNotFoundWhileContractAndRequirementsAreFound()
    {
        await using var board = DetailBoard(ids: 3, page: _ => ServedResponse.Ok(PageJson("contract=yes skills=yes")));

        var result = await Run(board, new FakeJudge(), Extraction(), detail: true, null);

        Assert.Equal(3, result.FieldChecks.Count);
        Assert.All(result.FieldChecks, check =>
            Assert.Equal((FieldMark.NotFound, FieldMark.Found, FieldMark.Found), (check.Pay, check.ContractType, check.Requirements)));
    }

    [Fact]
    public async Task ABoardWithMoreOffersThanTheCapGetsAtMostOfferPageCapPageRequestsAndExtractionCalls()
    {
        await using var board = DetailBoard(ids: 8, page: _ => ServedResponse.Ok(PageJson("pay=yes contract=yes skills=yes")));
        var extraction = Extraction();

        await Run(board, new FakeJudge(), extraction, detail: true, null);

        Assert.Equal(BoardTestRead.OfferPageCap, board.Requests.Count(r => r.Path.StartsWith("/o/", StringComparison.Ordinal)));
        Assert.Equal(BoardTestRead.OfferPageCap, extraction.Calls.Count);
    }

    [Fact]
    public async Task OnceTheSetupCostLimitIsReachedNoExtractionCallIsMadeAndTheSamplesAreNotCheckedForCostLimit()
    {
        // One option for c1 makes the base read judged (3 calls of 0.0125); a 0.03 USD cap is passed by the third.
        await using var server = new LoopbackHttpServer(request => request.Path.StartsWith("/o/", StringComparison.Ordinal)
            ? ServedResponse.Ok(PageJson("pay=yes contract=yes skills=yes"))
            : ServedResponse.Ok(QueryValue(request.Target, "page") == "1" && QueryValue(request.Target, "skill") is null
                ? Items([("o1", "c1=meets"), ("o2", "c1=meets"), ("o3", "c1=meets")])
                : Items([])));
        var extraction = Extraction();
        var budget = BoardSetupBudget.Create(new LlmOptions
        {
            Limits = new LlmLimitsOptions { BoardSetup = new LlmBoardSetupLimitsOptions { MaxCalls = "1000", MaxUsd = "0.03" } },
        });
        var judge = new FakeJudge();

        var result = await Run(server, judge, extraction, detail: true, budget, Option("skill", "c1"));

        Assert.Equal(BoardTestReadStatus.Read, result.Status);
        Assert.Empty(extraction.Calls);
        Assert.Equal(3, result.FieldChecks.Count);
        Assert.All(result.FieldChecks, check =>
        {
            Assert.Equal(BoardTestRead.CostLimitReason, check.NotCheckedReason);
            Assert.Equal((FieldMark.NotChecked, FieldMark.NotChecked, FieldMark.NotChecked), (check.Pay, check.ContractType, check.Requirements));
        });
        Assert.Equal(judge.Calls.Count * CallCost, result.CostSpent);
    }

    [Fact]
    public async Task WhenEverySamplePageFailsTheOfferPagesAreNotWorkingEachSampleHasItsCodeAndNoExtractionIsMade()
    {
        await using var board = DetailBoard(ids: 3, page: target => target.EndsWith("o1", StringComparison.Ordinal)
            ? new ServedResponse(500)
            : ServedResponse.Ok("{\"other\":\"nothing here\"}"));
        var extraction = Extraction();

        var result = await Run(board, new FakeJudge(), extraction, detail: true, null);

        Assert.Equal(BoardTestReadStatus.Read, result.Status);
        Assert.Equal(OfferPagesStatus.NotWorking, result.OfferPages);
        Assert.Equal(
            [BoardOfferPageReader.FetchFailedReason, BoardOfferPageReader.NotFoundOnPageReason, BoardOfferPageReader.NotFoundOnPageReason],
            result.FieldChecks.Select(c => c.PageReason));
        Assert.All(result.FieldChecks, check => Assert.Equal(FieldMark.NotChecked, check.Pay));
        Assert.Empty(extraction.Calls);
    }

    [Fact]
    public async Task AnOfferPageOffTheBoardHostIsReportedAsHostNotAllowedWithoutBeingFetched()
    {
        await using var board = new LoopbackHttpServer(request => request.Path.StartsWith("/o/", StringComparison.Ordinal)
            ? ServedResponse.Ok(PageJson("pay=yes"))
            : ServedResponse.Ok(QueryValue(request.Target, "page") == "1"
                ? """{"items":[{"id":"o1","url":"http://elsewhere.test/o/o1","title":"Offer o1","content":"snippet"}]}"""
                : Items([])));
        var plan = new ReadPlan(
            ReadMethod.JsonApi, BoardHost, $"http://{BoardHost}:{board.Port}/api?page={{page}}", new ReadPaging(1, 1, 5),
            new ItemLocators("$.items", "$.id", "$.url", "$.title", "$.content"), [],
            new DetailPart("$.url", null, new ContentLocator(ContentLocatorKind.JsonPath, "$.description")));
        var settings = new OfferSourceSettings("board", "Board", "JobRadarTest/1.0", 60_000, TimeSpan.FromDays(1), null);
        var extraction = Extraction();

        var result = await TestRead(new FakeJudge(), new StrictHostResolver().Map(BoardHost, BoardAddress), extraction)
            .RunAsync(settings, plan, Criteria, BoardSetupBudget.Create(new LlmOptions()), CancellationToken.None);

        Assert.Equal(OfferPagesStatus.NotWorking, result.OfferPages);
        Assert.Equal(BoardOfferPageReader.HostNotAllowedReason, Assert.Single(result.FieldChecks).PageReason);
        Assert.DoesNotContain(board.Requests, r => r.Path.StartsWith("/o/", StringComparison.Ordinal));
        Assert.Empty(extraction.Calls);
    }

    [Fact]
    public async Task APlanWithoutADetailPartChecksTheFieldsOnTheListingContentAndOpensNoOfferPage()
    {
        var offers = Enumerable.Range(1, 5).ToDictionary(i => $"x{i}", _ => "pay=yes contract=yes skills=yes", StringComparer.Ordinal);
        await using var board = Board([], offers);
        var extraction = Extraction();

        var result = await Run(board, new FakeJudge(), extraction, detail: false, null);

        Assert.Equal(OfferPagesStatus.NotUsed, result.OfferPages);
        Assert.DoesNotContain(board.Requests, r => r.Path.StartsWith("/o/", StringComparison.Ordinal));
        Assert.Equal(3, extraction.Calls.Count);
        Assert.Equal(3, result.FieldChecks.Count);
        Assert.All(result.FieldChecks, check =>
        {
            Assert.False(check.FromPage);
            Assert.Equal((FieldMark.Found, FieldMark.Found, FieldMark.Found), (check.Pay, check.ContractType, check.Requirements));
        });
    }

    [Fact]
    public async Task AnExtractionStepWithoutAModelLeavesTheTestReadIntactAndMarksTheSamplesExtractionUnavailable()
    {
        await using var board = Board(new() { ["skill"] = ["o1", "o2"] });
        var extraction = new ScriptedChatClient().Respond(_ =>
            ScriptedAnswer.Throw(new LlmNotConfiguredException(LlmOptions.StepModelSetting(LlmSteps.Extraction), "is blank")));

        var result = await Run(board, new FakeJudge(), extraction, detail: false, null, Option("skill", "c1"));

        Assert.Equal(BoardTestReadStatus.Read, result.Status);
        Assert.Equal(["c1"], result.AppliedCriteria);
        Assert.Empty(result.DroppedOptions);
        Assert.Equal(2, result.Samples.Count);
        Assert.All(result.FieldChecks, check => Assert.Equal(BoardTestRead.ExtractionUnavailableReason, check.NotCheckedReason));
        Assert.Equal(2, result.FieldChecks.Count);
    }

    [Fact]
    public async Task AFailedExtractionCallLeavesTheTestReadIntactAndMarksTheSamplesExtractionFailed()
    {
        await using var board = Board(new() { ["skill"] = ["o1", "o2"] });
        var extraction = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Throw(new LlmRequestFailedException(502, "http")));

        var result = await Run(board, new FakeJudge(), extraction, detail: false, null, Option("skill", "c1"));

        Assert.Equal(BoardTestReadStatus.Read, result.Status);
        Assert.Equal(["c1"], result.AppliedCriteria);
        Assert.Empty(result.DroppedOptions);
        Assert.Equal(2, result.FieldChecks.Count);
        Assert.All(result.FieldChecks, check =>
        {
            Assert.Equal(BoardTestRead.ExtractionFailedReason, check.NotCheckedReason);
            Assert.Equal(FieldMark.NotChecked, check.Requirements);
        });
    }

    [Fact]
    public async Task ABoardWithNoOffersOpensNoOfferPageMakesNoExtractionCallAndHasNoFieldChecks()
    {
        await using var server = new LoopbackHttpServer(_ => ServedResponse.Ok(Items([])));
        var extraction = Extraction();

        var result = await Run(server, new FakeJudge(), extraction, detail: true, null);

        Assert.Equal(BoardTestReadStatus.NoOffers, result.Status);
        Assert.DoesNotContain(server.Requests, r => r.Path.StartsWith("/o/", StringComparison.Ordinal));
        Assert.Empty(extraction.Calls);
        Assert.Empty(result.FieldChecks);
    }

    /// <summary>A board whose listing has <paramref name="ids"/> snippet-only offers and whose <c>/o/{id}</c> pages answer <paramref name="page"/>.</summary>
    [Fact]
    public async Task AnOptionWhoseReadReturnsAFeedThatIsNotWellFormedXmlIsDroppedAsUndeterminedAndTheReadGoesOn()
    {
        await using var board = new LoopbackHttpServer(request => ServedResponse.Ok(QueryValue(request.Target, "skill") is not null
            ? "<rss><channel><item>"
            : "<rss><channel>" + string.Concat(Offers.Select(o =>
                $"<item><guid>{o.Key}</guid><link>http://{BoardHost}/o/{o.Key}</link><title>Offer {o.Key}</title><description>{o.Value}</description></item>"))
                + "</channel></rss>"));
        var resolver = new StrictHostResolver().Map(BoardHost, BoardAddress);
        var testRead = TestRead(new FakeJudge(), resolver, Extraction());
        var plan = new ReadPlan(
            ReadMethod.Feed, BoardHost, $"http://{BoardHost}:{board.Port}/feed", new ReadPaging(1, 1, 1), null, [Option("skill", "c1")], null);
        var settings = new OfferSourceSettings("board", "Board", "JobRadarTest/1.0", 60_000, TimeSpan.FromDays(1), null);

        var result = await testRead.RunAsync(settings, plan, Criteria, BoardSetupBudget.Create(new LlmOptions()), CancellationToken.None);

        AssertDropped(result, "skill", "c1", BoardTestRead.UndeterminedReason);
    }

    private static LoopbackHttpServer DetailBoard(int ids, Func<string, ServedResponse> page) => new(request =>
        request.Path.StartsWith("/o/", StringComparison.Ordinal)
            ? page(request.Path)
            : ServedResponse.Ok(QueryValue(request.Target, "page") == "1"
                ? Items(Enumerable.Range(1, ids).Select(i => ($"o{i}", "snippet")))
                : Items([])));

    private static string PageJson(string markers) => $$"""{"description":"Full offer text {{markers}}"}""";

    private static string HtmlPage(IEnumerable<(string Id, string Content)> items, string? next) =>
        "<html><body><ul>" + string.Concat(items.Select(i =>
            $"<li class=\"offer\"><a class=\"go\" href=\"/o/{i.Id}\">go</a><h3>Offer {i.Id}</h3><p class=\"lead\">{i.Content}</p></li>"))
        + "</ul>" + (next is null ? "" : $"<a class=\"next\" href=\"{next}\">next</a>") + "</body></html>";

    private static async Task<BoardTestReadResult> RunHtml(LoopbackHttpServer server, ListingSelectors listing, params PlanSearchOption[] options)
    {
        var resolver = new StrictHostResolver().Map(BoardHost, BoardAddress);
        var testRead = TestRead(new FakeJudge(), resolver, Extraction());
        var plan = new ReadPlan(
            ReadMethod.HtmlListing, BoardHost, $"http://{BoardHost}:{server.Port}/jobs", new ReadPaging(1, 1, 5),
            null, options, null, listing);
        var settings = new OfferSourceSettings("board", "Board", "JobRadarTest/1.0", 60_000, TimeSpan.FromDays(1), null);
        return await testRead.RunAsync(settings, plan, Criteria, BoardSetupBudget.Create(new LlmOptions()), CancellationToken.None);
    }

    private static void AssertDropped(BoardTestReadResult result, string parameter, string criterionId, string reason)
    {
        Assert.Equal(BoardTestReadStatus.Read, result.Status);
        Assert.DoesNotContain(Assert.IsType<ReadPlan>(result.VerifiedPlan).SearchOptions, o => o.Parameter == parameter);
        var dropped = Assert.Single(result.DroppedOptions);
        Assert.Equal(parameter, dropped.Option.Parameter);
        Assert.Equal(reason, dropped.Reason);
        Assert.Contains(criterionId, result.JudgedAfterReading);
        Assert.DoesNotContain(criterionId, result.AppliedCriteria);
    }

    private static PlanSearchOption Option(string parameter, string criterionId) => new(parameter, "yes", criterionId);

    /// <summary>
    /// A board whose page 1 answers the unfiltered read with <paramref name="unfiltered"/> (default: every offer) and an
    /// option read with its scripted ids; page 2 answers <paramref name="secondPage"/>'s ids or nothing.
    /// </summary>
    private static LoopbackHttpServer Board(
        Dictionary<string, string[]> byOption,
        Dictionary<string, string>? offers = null,
        string[]? unfiltered = null,
        Dictionary<string, string[]>? secondPage = null)
    {
        var known = offers ?? Offers;
        return new LoopbackHttpServer(request =>
        {
            var page = QueryValue(request.Target, "page");
            var option = byOption.Keys.FirstOrDefault(p => QueryValue(request.Target, p) is not null);
            string[] ids = page == "1"
                ? option is null ? unfiltered ?? [.. known.Keys] : byOption[option]
                : option is not null && secondPage?.TryGetValue(option, out var more) == true ? more : [];
            return ServedResponse.Ok(Items(ids.Select(id => (id, known[id]))));
        });
    }

    private static string Items(IEnumerable<(string Id, string Content)> items) =>
        "{\"items\":[" + string.Join(',', items.Select(i =>
            $$"""{"id":"{{i.Id}}","url":"http://{{BoardHost}}/o/{{i.Id}}","title":"Offer {{i.Id}}","content":"{{i.Content}}"}""")) + "]}";

    private static Task<BoardTestReadResult> Run(LoopbackHttpServer server, FakeJudge judge, params PlanSearchOption[] options) =>
        Run(server, judge, Extraction(), detail: false, null, options);

    private static async Task<BoardTestReadResult> Run(
        LoopbackHttpServer server, FakeJudge judge, ScriptedChatClient extraction, bool detail, BoardSetupBudget? budget, params PlanSearchOption[] options)
    {
        var resolver = new StrictHostResolver().Map(BoardHost, BoardAddress);
        var testRead = TestRead(judge, resolver, extraction);
        var plan = new ReadPlan(
            ReadMethod.JsonApi, BoardHost, $"http://{BoardHost}:{server.Port}/api?page={{page}}", new ReadPaging(1, 1, 5),
            new ItemLocators("$.items", "$.id", "$.url", "$.title", "$.content"), options,
            detail ? new DetailPart(null, $"http://{BoardHost}:{server.Port}/o/{{id}}", new ContentLocator(ContentLocatorKind.JsonPath, "$.description")) : null);
        var settings = new OfferSourceSettings("board", "Board", "JobRadarTest/1.0", 60_000, TimeSpan.FromDays(1), null);
        return await testRead.RunAsync(settings, plan, Criteria, budget ?? BoardSetupBudget.Create(new LlmOptions()), CancellationToken.None);
    }

    private static BoardTestRead TestRead(FakeJudge judge, StrictHostResolver resolver, ScriptedChatClient extraction) =>
        new(judge, extraction, new EmbeddedOnlyPrompts(), resolver, TimeProvider.System, connector: new RecordingConnector());

    /// <summary>
    /// A fake extraction client: a schema-valid answer for the payload's url, with salary ranges, contract types and
    /// required skills only when the payload carries <c>pay=yes</c>, <c>contract=yes</c> and <c>skills=yes</c>.
    /// Reports <see cref="ExtractionCost"/> per call.
    /// </summary>
    private static ScriptedChatClient Extraction() => new ScriptedChatClient().Respond(user =>
    {
        var url = PayloadUrl().Match(user).Groups[1].Value;
        var answer = new JsonObject
        {
            ["title"] = "Offer",
            ["company"] = null,
            ["seniority"] = null,
            ["contractTypes"] = user.Contains("contract=yes", StringComparison.Ordinal) ? new JsonArray("B2B") : new JsonArray(),
            ["salaryRanges"] = user.Contains("pay=yes", StringComparison.Ordinal)
                ? new JsonArray(new JsonObject { ["contractType"] = "B2B", ["min"] = 150, ["max"] = 200, ["currency"] = "PLN", ["period"] = "hour" })
                : new JsonArray(),
            ["workMode"] = null,
            ["locations"] = new JsonArray(),
            ["requiredSkills"] = user.Contains("skills=yes", StringComparison.Ordinal) ? new JsonArray("C#") : new JsonArray(),
            ["niceToHaveSkills"] = new JsonArray(),
            ["postedDate"] = null,
            ["url"] = url,
        };
        return ScriptedAnswer.Reply(answer.ToJsonString(), (double)ExtractionCost);
    });

    [GeneratedRegex("\"url\":\"([^\"]+)\"")]
    private static partial Regex PayloadUrl();

    private static string? QueryValue(string target, string name) => target.Split('?', 2) is [_, var query]
        ? query.Split('&').Select(pair => pair.Split('=', 2)).Where(pair => pair[0] == name).Select(pair => pair[1]).FirstOrDefault()
        : null;

    private sealed class EmbeddedOnlyPrompts : IPromptProvider
    {
        public Task<PromptResolution> GetAsync(string name, CancellationToken cancellationToken) =>
            Task.FromResult(PromptResolution.Embedded(name, EmbeddedPrompts.Text(name)));
    }

    /// <summary>Answers by payload marker, reports <see cref="CallCost"/> per successful call and records every call.</summary>
    private sealed class FakeJudge : ICriteriaJudge
    {
        private readonly ConcurrentQueue<IReadOnlyList<string>> _calls = new();

        public IReadOnlyList<IReadOnlyList<string>> Calls => [.. _calls];

        public Task<CriteriaJudgment> JudgeAsync(string offerText, SourceCriteria criteria, CancellationToken cancellationToken)
        {
            _calls.Enqueue([.. criteria.Criteria.Select(c => c.Id)]);
            if (offerText.Contains("judge=fail", StringComparison.Ordinal))
            {
                return Task.FromResult(new CriteriaJudgment([], 0m, CriteriaJudgeFailure.Unreachable));
            }

            var verdicts = criteria.Criteria.Select(c => new CriterionVerdict(
                c.Id,
                CriterionVerdictStatus.Answered,
                offerText.Contains($"{c.Id}=meets", StringComparison.Ordinal) ? CriterionAnswer.Meets
                    : offerText.Contains($"{c.Id}=fails", StringComparison.Ordinal) ? CriterionAnswer.Fails
                    : CriterionAnswer.Unclear,
                new CriterionProbabilities(0.8, 0.1, 0.1))).ToList();
            return Task.FromResult(new CriteriaJudgment(verdicts, CallCost, null));
        }
    }
}
