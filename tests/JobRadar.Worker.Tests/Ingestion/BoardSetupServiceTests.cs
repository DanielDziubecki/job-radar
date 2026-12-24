using JobRadar.Api.Tests.Support;
using JobRadar.Core.Criteria;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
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
    public async Task EverySetupStartsFromZeroCallsAndZeroUsd()
    {
        await using var board = Board();
        var service = Service(board, ScriptedAnswer.Reply(PlanAnswer(board.Port), (double)SetupCost));

        await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);
        var second = await service.SetUpAsync(Address(board), new SourceCriteria([]), CancellationToken.None);

        Assert.Equal(4, second.Calls);
        Assert.Equal(0.0175m, second.SpentUsd);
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
    private static LoopbackHttpServer Board() => new(request => ServedResponse.Ok(request.Target.Contains("page=1", StringComparison.Ordinal)
        ? "{\"items\":[" + string.Join(',', Enumerable.Range(1, 5).Select(i =>
            $$"""{"id":"o{{i}}","url":"http://{{BoardHost}}/o/o{{i}}","title":"Offer o{{i}}","content":"snippet"}""")) + "]}"
        : "{\"items\":[]}"));

    private static BoardSetupService Service(LoopbackHttpServer board, ScriptedAnswer setupAnswer)
    {
        var pages = new PageFetcher($"<html><body><script src=\"/api?page=1\"></script>Offers on port {board.Port}</body></html>");
        var analyzer = new BoardSetupAnalyzer(
            new ScriptedChatClient().Respond(_ => setupAnswer), new EmbeddedOnlyPrompts(), "JobRadarTest/1.0", _ => pages);
        var extraction = new ScriptedChatClient().Respond(user => ScriptedAnswer.Reply(ExtractionAnswer, (double)ExtractionCost));
        var resolver = new StrictHostResolver().Map(BoardHost, BoardAddress);
        var testRead = new BoardTestRead(
            new NeverJudge(), extraction, new EmbeddedOnlyPrompts(), resolver, TimeProvider.System, connector: new RecordingConnector());
        return new BoardSetupService(analyzer, testRead, Options.Create(new IngestionOptions { UserAgent = "JobRadarTest/1.0" }), new LlmOptions());
    }

    private const string ExtractionAnswer = """
        {"title":"Offer","company":null,"seniority":null,"contractTypes":[],"salaryRanges":[],"workMode":null,"locations":[],"requiredSkills":[],"niceToHaveSkills":[],"postedDate":null,"url":"http://board.jobs.test/o/o1"}
        """;

    /// <summary>
    /// Answers the board's pages with the same synthetic page and the API (the setup's dry read) with one offer;
    /// robots.txt is 404.
    /// </summary>
    private sealed class PageFetcher(string page) : IPublicSourceFetcher
    {
        public Task<string> FetchAsync(Uri uri, CancellationToken cancellationToken) => uri.AbsolutePath switch
        {
            "/robots.txt" => throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.HttpStatus, 404),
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
