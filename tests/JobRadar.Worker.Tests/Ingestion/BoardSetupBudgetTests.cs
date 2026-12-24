using System.Collections.Concurrent;
using System.Diagnostics;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Criteria;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>
/// One board setup (the setup call of <see cref="BoardSetupAnalyzer"/>, then the judge calls of
/// <see cref="BoardTestRead"/>) shares one <see cref="BoardSetupBudget"/> (#268). Synthetic pages, a scripted chat client
/// and a fake judge, each reporting a fixed cost per call. No network beyond a loopback board.
/// </summary>
public sealed class BoardSetupBudgetTests
{
    private const string SetupHost = "jobs.example.test";
    private const string BoardHost = "board.jobs.test";
    private const string BoardAddress = "93.184.216.34";
    private const string UserAgent = "JobRadarTest/1.0 (+https://example.test)";

    private const string SetupAnswer = $$"""
        {
          "outcome": "plan",
          "open_url": null,
          "open_kind": null,
          "plan": {
            "method": "JsonApi",
            "listingUrlTemplate": "https://{{SetupHost}}/api/offers?page={page}",
            "paging": { "start": 1, "step": 1, "maxPages": 3 },
            "items": { "itemsPath": "$.items", "idPath": "$.id", "urlPath": "$.url", "titlePath": "$.title", "contentPath": "$.content" },
            "searchOptions": [],
            "detail": null,
            "listing": null,
            "embeddedJsonSelector": null
          }
        }
        """;

    private static readonly SourceCriteria Criteria = new([new SourceCriterion("c1", SourceCriterionKind.Skill, ".NET")]);

    private static LlmOptions Caps(string? maxCalls, string? maxUsd) => new()
    {
        Limits = new LlmLimitsOptions { BoardSetup = new LlmBoardSetupLimitsOptions { MaxCalls = maxCalls, MaxUsd = maxUsd } },
    };

    [Fact]
    public async Task ASetupWhoseReportedCostsReachTheUsdCapStopsWithSetupCostLimitAfterTheCallThatCrossedIt()
    {
        var budget = BoardSetupBudget.Create(Caps("1000", "0.10"));
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(SetupAnswer, 0.04));
        var judge = new FakeJudge(0.04m);
        await using var board = Board(offers: 5);

        var setup = await Analyzer(client).AnalyzeAsync(new Uri($"https://{SetupHost}/"), Criteria, budget, CancellationToken.None);
        var read = await TestRead(judge).RunAsync(Settings(), Plan(board), Criteria, budget, CancellationToken.None);

        Assert.Null(setup.RefusalCode);
        Assert.Single(client.Calls);
        // 1 setup call + 2 judge calls = 0.12 ≥ 0.10: the third judge call never reaches the judge.
        Assert.Equal(2, judge.Calls);
        Assert.Equal(3, budget.Calls);
        Assert.Equal(0.12m, budget.SpentUsd);
        Assert.Equal(BoardTestReadStatus.CostLimit, read.Status);
        Assert.Equal("setup_cost_limit", read.StopCode);
        Assert.Null(read.VerifiedPlan);
        Assert.Empty(read.Samples);
    }

    [Fact]
    public async Task ASetupWhoseUsdCapIsReachedByTheSetupCallsStopsTheAnalyzerWithSetupCostLimitAndNoPlan()
    {
        var budget = BoardSetupBudget.Create(Caps("1000", "0.03"));
        var askToOpen = $$"""{"outcome":"open_page","plan":null,"open_url":"https://{{SetupHost}}/offer/1","open_kind":"offer"}""";
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(askToOpen, 0.04));

        var setup = await Analyzer(client).AnalyzeAsync(new Uri($"https://{SetupHost}/"), Criteria, budget, CancellationToken.None);

        Assert.Single(client.Calls);
        Assert.Equal("setup_cost_limit", setup.RefusalCode);
        Assert.Null(setup.Plan);
    }

    [Theory]
    [InlineData("2", "1000", 0.0, 2)]
    [InlineData("1000", "0.03", 0.04, 1)]
    public async Task AModelThatKeepsAskingToOpenPagesStopsAtTheSetupCapsWithSetupCostLimit(string maxCalls, string maxUsd, double cost, int expectedCalls)
    {
        var budget = BoardSetupBudget.Create(Caps(maxCalls, maxUsd));
        var opened = 0;
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(
            $$"""{"outcome":"open_page","plan":null,"open_url":"https://{{SetupHost}}/jobs/{{Interlocked.Increment(ref opened)}}","open_kind":"listing"}""",
            cost));

        var setup = await Analyzer(client).AnalyzeAsync(new Uri($"https://{SetupHost}/"), Criteria, budget, CancellationToken.None);

        Assert.Equal(expectedCalls, client.Calls.Count);
        Assert.Equal(expectedCalls, budget.Calls);
        Assert.Equal("setup_cost_limit", setup.RefusalCode);
        Assert.Null(setup.Plan);
    }

    [Fact]
    public async Task ASetupAtItsCallCapMakesExactlyThatManyModelCallsAcrossSetupAndTestRead()
    {
        var budget = BoardSetupBudget.Create(Caps("2", "1000"));
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(SetupAnswer, 0));
        var judge = new FakeJudge(0m);
        await using var board = Board(offers: 5);

        var setup = await Analyzer(client).AnalyzeAsync(new Uri($"https://{SetupHost}/"), Criteria, budget, CancellationToken.None);
        var read = await TestRead(judge).RunAsync(Settings(), Plan(board), Criteria, budget, CancellationToken.None);

        Assert.Null(setup.RefusalCode);
        Assert.Equal(2, client.Calls.Count + judge.Calls);
        Assert.Equal("setup_cost_limit", read.StopCode);
        Assert.Null(read.VerifiedPlan);
    }

    [Fact]
    public async Task ASetupUnderBothCapsReturnsItsPlanAndPreviewWithNoCostLimitCode()
    {
        var budget = BoardSetupBudget.Create(Caps("30", "0.20"));
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(SetupAnswer, 0.01));
        var judge = new FakeJudge(0.01m);
        await using var board = Board(offers: 3);

        var setup = await Analyzer(client).AnalyzeAsync(new Uri($"https://{SetupHost}/"), Criteria, budget, CancellationToken.None);
        var read = await TestRead(judge).RunAsync(Settings(), Plan(board), Criteria, budget, CancellationToken.None);

        Assert.Null(setup.RefusalCode);
        Assert.NotNull(setup.Plan);
        Assert.Equal(BoardTestReadStatus.Read, read.Status);
        Assert.Null(read.StopCode);
        Assert.NotNull(read.VerifiedPlan);
        Assert.Equal(3, read.Samples.Count);
        Assert.Equal(3, judge.Calls);
    }

    [Fact]
    public async Task ASecondSetupWithItsOwnBudgetStartsFromZeroAfterTheFirstStoppedAtTheCap()
    {
        var options = Caps("1000", "0.03");
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(SetupAnswer, 0.04));
        var judge = new FakeJudge(0.04m);
        await using var board = Board(offers: 2);

        var first = BoardSetupBudget.Create(options);
        await Analyzer(client).AnalyzeAsync(new Uri($"https://{SetupHost}/"), Criteria, first, CancellationToken.None);
        var firstRead = await TestRead(judge).RunAsync(Settings(), Plan(board), Criteria, first, CancellationToken.None);
        Assert.Equal("setup_cost_limit", firstRead.StopCode);

        var second = BoardSetupBudget.Create(options);
        Assert.Equal(0, second.Calls);
        Assert.Equal(0m, second.SpentUsd);
        var secondSetup = await Analyzer(client).AnalyzeAsync(new Uri($"https://{SetupHost}/"), Criteria, second, CancellationToken.None);

        Assert.Null(secondSetup.RefusalCode);
        Assert.Equal(2, client.Calls.Count);
        Assert.Equal(1, second.Calls);
    }

    [Fact]
    public async Task TheLogsAndSpansOfACostLimitStopCarryOnlyTheCodeAndCountsNeverTheBoardAddressOrFilter()
    {
        var canary = TelemetryCanary.Create().Value;
        var criteria = new SourceCriteria([new SourceCriterion("c1", SourceCriterionKind.Skill, $"Wish {canary}")]);
        var setupHost = $"{canary}.example.test";
        var address = new Uri($"https://{setupHost}/offers-{canary}");
        var answer = SetupAnswer.Replace(SetupHost, setupHost, StringComparison.Ordinal);
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(answer, 0.04));
        var judge = new FakeJudge(0.04m);
        var budget = BoardSetupBudget.Create(Caps("1000", "0.10"));
        await using var board = Board(offers: 5, content: $"c1=meets {canary}");
        var logs = new CollectingLoggerProvider();
        using var loggers = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        using var source = new ActivitySource("BoardSetupBudgetTests");
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name is "JobRadar" or "BoardSetupBudgetTests",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        BoardTestReadResult read;
        ActivityTraceId trace;
        using (var root = source.StartActivity("setup"))
        {
            trace = root!.TraceId;
            await Analyzer(client, setupHost).AnalyzeAsync(address, criteria, budget, CancellationToken.None);
            read = await TestRead(judge, loggers.CreateLogger<PublicSourceFetcher>()).RunAsync(Settings(), Plan(board), criteria, budget, CancellationToken.None);
        }

        Assert.Equal("setup_cost_limit", read.StopCode);
        var ours = spans.Where(s => s.TraceId == trace).ToList();
        var testReadSpan = Assert.Single(ours, s => s.OperationName == BoardTestRead.SpanName);
        Assert.Equal("setup_cost_limit", testReadSpan.GetTagItem("jobradar.board_test_read.outcome"));
        Assert.Equal(3, testReadSpan.GetTagItem("jobradar.board_test_read.calls"));
        Assert.Equal(0.12, testReadSpan.GetTagItem("jobradar.board_test_read.usd"));
        var spanText = ours.SelectMany(s => s.TagObjects.Select(t => $"{t.Key}={t.Value}")
            .Concat([s.DisplayName, s.StatusDescription ?? string.Empty])
            .Concat(s.Events.Select(e => e.Name))).ToList();
        Assert.All(spanText, text => Assert.DoesNotContain(canary, text, StringComparison.OrdinalIgnoreCase));
        Assert.All(spanText, text => Assert.DoesNotContain(BoardHost, text, StringComparison.OrdinalIgnoreCase));
        Assert.All(logs.Entries.SelectMany(e => e.AllText()), text =>
        {
            Assert.DoesNotContain(canary, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(BoardHost, text, StringComparison.OrdinalIgnoreCase);
        });
    }

    private static BoardSetupAnalyzer Analyzer(IChatClient client, string host = SetupHost) =>
        new(client, new EmbeddedOnlyPrompts(), UserAgent, _ => new OnePageFetcher(host));

    private static BoardTestRead TestRead(ICriteriaJudge judge, ILogger<PublicSourceFetcher>? logger = null) =>
        new(
            judge,
            new ScriptedChatClient().Respond(_ => ScriptedAnswer.Throw(new LlmNotConfiguredException("Llm:Models:Extraction", "is not set"))),
            new EmbeddedOnlyPrompts(),
            new StrictHostResolver().Map(BoardHost, BoardAddress),
            TimeProvider.System,
            logger,
            new RecordingConnector());

    private static OfferSourceSettings Settings() => new("board", "Board", "JobRadarTest/1.0", 60_000, TimeSpan.FromDays(1), null);

    /// <summary>A JSON-API plan on the loopback board with one search option for c1, so every base offer is judged.</summary>
    private static ReadPlan Plan(LoopbackHttpServer board) => new(
        ReadMethod.JsonApi, BoardHost, $"http://{BoardHost}:{board.Port}/api?page={{page}}", new ReadPaging(1, 1, 5),
        new ItemLocators("$.items", "$.id", "$.url", "$.title", "$.content"), [new PlanSearchOption("skill", "yes", "c1")], null);

    /// <summary>A board with <paramref name="offers"/> offers on page 1 (any query), nothing after.</summary>
    private static LoopbackHttpServer Board(int offers, string content = "c1=meets") => new(request =>
    {
        var ids = request.Target.Contains("page=1", StringComparison.Ordinal) ? Enumerable.Range(1, offers) : [];
        return ServedResponse.Ok("{\"items\":[" + string.Join(',', ids.Select(i =>
            $$"""{"id":"o{{i}}","url":"http://{{BoardHost}}/o/{{i}}","title":"Offer {{i}}","content":"{{content}}"}""")) + "]}");
    });

    /// <summary>
    /// Serves the board address page and, for the setup's dry read, one offer at the plan's API; every other URL
    /// (robots.txt included) answers 404.
    /// </summary>
    private sealed class OnePageFetcher(string host) : IPublicSourceFetcher
    {
        public Task<string> FetchAsync(Uri uri, CancellationToken cancellationToken) =>
            uri.Host != host || uri.AbsolutePath == "/robots.txt"
                ? throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.HttpStatus, 404)
                : Task.FromResult(uri.AbsolutePath == "/api/offers"
                    ? $$"""{"items":[{"id":"o1","url":"https://{{host}}/o/1","title":"Offer 1","content":"snippet"}]}"""
                    : "<html><body>Offers</body></html>");

        public void Dispose()
        {
        }
    }

    /// <summary>Answers every criterion with Meets and reports <paramref name="cost"/> per call.</summary>
    private sealed class FakeJudge(decimal cost) : ICriteriaJudge
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<CriteriaJudgment> JudgeAsync(string offerText, SourceCriteria criteria, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            var verdicts = criteria.Criteria.Select(c => new CriterionVerdict(
                c.Id, CriterionVerdictStatus.Answered, CriterionAnswer.Meets, new CriterionProbabilities(0.8, 0.1, 0.1))).ToList();
            return Task.FromResult(new CriteriaJudgment(verdicts, cost, null));
        }
    }

    private sealed class EmbeddedOnlyPrompts : IPromptProvider
    {
        public Task<PromptResolution> GetAsync(string name, CancellationToken cancellationToken) =>
            Task.FromResult(PromptResolution.Embedded(name, EmbeddedPrompts.Text(name)));
    }
}
