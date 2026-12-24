using JobRadar.Api.Tests.Support;
using JobRadar.Core.Criteria;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using Microsoft.Extensions.AI;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>
/// Board shapes the setup must refuse or must not read around (#415), on made-up pages and a fake model. No network.
/// (e) a JavaScript-only app shell; (g) a home page that answers while its job list answers 403. Shape (f), a sign-in
/// page, is covered by <see cref="BoardSetupAnalyzerTests.ASignInPageTheModelRefusesGivesSignInRequired"/> and
/// <see cref="BoardSetupAnalyzerTests.AnAddressAnswering401GivesSignInRequiredWithoutAModelCall"/>.
/// </summary>
public sealed class BoardRefusalShapeTests
{
    private const string Host = "shapes.example.test";
    private const string UserAgent = "JobRadarTest/1.0 (+https://example.test)";
    private const string BoardHost = "shapes.jobs.test";
    private const string BoardAddress = "93.184.216.34";
    private static readonly Uri Address = new($"https://{Host}/");

    private const string AppShell =
        "<!doctype html><html><head><title>Careers</title><script src=\"/static/app.js\"></script></head>"
        + "<body><div id=\"root\"></div><noscript>You need to enable JavaScript to run this app.</noscript></body></html>";

    private static readonly SourceCriteria Criteria = new([
        new SourceCriterion("c1", SourceCriterionKind.WorkMode, "Fully remote work"),
    ]);

    // ---- (e) a JavaScript-only app shell ------------------------------------------------------------------

    [Fact]
    public async Task AJavaScriptOnlyAppShellWithNoLinkToFollowGivesNoListingFoundAndNoPlan()
    {
        var fetcher = new FakeFetcher().Page(Address, AppShell);
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("""{"outcome":"no_offers","plan":null,"open_url":null,"open_kind":null}"""));

        var result = await Analyzer(client, fetcher).AnalyzeAsync(Address, Criteria, BoardSetupBudget.Create(new LlmOptions()), CancellationToken.None);

        Assert.Equal(BoardSetupRefusals.NoListingFound, result.RefusalCode);
        Assert.Null(result.Plan);
        Assert.Empty(result.Warnings);
        Assert.Single(client.Calls);
        Assert.DoesNotContain(new Uri($"https://{Host}/static/app.js"), fetcher.Requests);
    }

    [Fact]
    public async Task AJavaScriptOnlyAppShellTestReadFindsNoOffers()
    {
        await using var server = new LoopbackHttpServer(_ => ServedResponse.Ok(AppShell));
        var judge = new FakeJudge();
        var extraction = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("{}"));
        var plan = new ReadPlan(
            ReadMethod.HtmlListing, BoardHost, $"http://{BoardHost}:{server.Port}/", new ReadPaging(1, 1, 1),
            null, [], null, new ListingSelectors("li.offer", "a", "h2", "p", null));

        var result = await TestRead(judge, extraction).RunAsync(Settings(), plan, Criteria, BoardSetupBudget.Create(new LlmOptions()), CancellationToken.None);

        Assert.Equal(BoardTestReadStatus.NoOffers, result.Status);
        Assert.Empty(extraction.Calls);
        Assert.Empty(judge.Calls);
    }

    // ---- (g) a home page that answers while its job list answers 403 -------------------------------------

    [Fact]
    public async Task AJobListAnswering403GivesAPlanOnlyFromPagesThatAnswered()
    {
        var jobs = new Uri($"https://{Host}/api/jobs");
        var offers = new Uri($"https://{Host}/api/offers.json");
        var fetcher = new FakeFetcher()
            .Page(Address, "<html><body><a href=\"/api/jobs\">Jobs</a><a href=\"/api/offers.json\">All offers</a></body></html>")
            .Status(jobs, 403)
            .Page(offers, """{"data":[{"id":"1","url":"https://shapes.example.test/o/1","title":"Engineer","body":"Remote"}]}""");
        var answer = $$"""
            {
              "outcome": "plan",
              "open_url": null,
              "open_kind": null,
              "plan": {
                "method": "JsonApi",
                "listingUrlTemplate": "https://{{Host}}/api/offers.json",
                "paging": { "start": 1, "step": 1, "maxPages": 1 },
                "items": { "itemsPath": "$.data", "idPath": "$.id", "urlPath": "$.url", "titlePath": "$.title", "contentPath": "$.body" },
                "searchOptions": [],
                "detail": null,
                "listing": null,
                "embeddedJsonSelector": null
              }
            }
            """;
        var client = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply(answer));

        var result = await Analyzer(client, fetcher).AnalyzeAsync(Address, Criteria, BoardSetupBudget.Create(new LlmOptions()), CancellationToken.None);

        Assert.Null(result.RefusalCode);
        var plan = Assert.IsType<ReadPlan>(result.Plan);
        Assert.Equal(offers.AbsoluteUri, plan.ListingUrlTemplate);
        Assert.NotEqual(jobs.AbsoluteUri, plan.ListingUrlTemplate);
        Assert.Single(fetcher.Requests, u => u == jobs);
        var user = UserText(Assert.Single(client.Calls));
        Assert.DoesNotContain($"url=\"{jobs.AbsoluteUri}\"", user, StringComparison.Ordinal);
        Assert.Contains($"url=\"{offers.AbsoluteUri}\"", user, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APlanOnA403JobListFailsTheTestReadWithoutAnotherFetch()
    {
        await using var server = new LoopbackHttpServer(_ => new ServedResponse(403));
        var judge = new FakeJudge();
        var extraction = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("{}"));
        var plan = new ReadPlan(
            ReadMethod.JsonApi, BoardHost, $"http://{BoardHost}:{server.Port}/api/jobs?page={{page}}", new ReadPaging(1, 1, 5),
            new ItemLocators("$.items", "$.id", "$.url", "$.title", "$.content"), [], null);

        var failure = await Assert.ThrowsAsync<SourceFetchFailedException>(() =>
            TestRead(judge, extraction).RunAsync(Settings(), plan, Criteria, BoardSetupBudget.Create(new LlmOptions()), CancellationToken.None));

        Assert.Equal(403, failure.Status);
        var request = Assert.Single(server.Requests);
        Assert.Equal("/api/jobs", request.Path);
        Assert.Equal("/api/jobs?page=1", request.Target);
        Assert.Empty(extraction.Calls);
        Assert.Empty(judge.Calls);
    }

    // ---- helpers -----------------------------------------------------------------------------------------

    private static string UserText(FakeChatCall call) => string.Join('\n', call.Messages.Where(m => m.Role == ChatRole.User).Select(m => m.Text));

    private static BoardSetupAnalyzer Analyzer(IChatClient client, FakeFetcher fetcher) =>
        new(client, new EmbeddedOnlyPrompts(), UserAgent, _ => fetcher);

    private static OfferSourceSettings Settings() => new("board", "Board", "JobRadarTest/1.0", 60_000, TimeSpan.FromDays(1), null);

    private static BoardTestRead TestRead(FakeJudge judge, ScriptedChatClient extraction) =>
        new(judge, extraction, new EmbeddedOnlyPrompts(), new StrictHostResolver().Map(BoardHost, BoardAddress), TimeProvider.System, connector: new RecordingConnector());

    /// <summary>Serves a synthetic URL → page map; an unknown URL answers 404. Records every fetched URL.</summary>
    private sealed class FakeFetcher : IPublicSourceFetcher
    {
        private readonly Dictionary<Uri, Func<string>> _pages = [];

        public List<Uri> Requests { get; } = [];

        public FakeFetcher Page(Uri uri, string body)
        {
            _pages[uri] = () => body;
            return this;
        }

        public FakeFetcher Status(Uri uri, int status)
        {
            _pages[uri] = () => throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.HttpStatus, status);
            return this;
        }

        public Task<string> FetchAsync(Uri uri, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(uri);
            return _pages.TryGetValue(uri, out var page)
                ? Task.FromResult(page())
                : throw new SourceFetchFailedException(SourceFetchFailedException.Reasons.HttpStatus, 404);
        }

        public void Dispose()
        {
        }
    }

    private sealed class EmbeddedOnlyPrompts : IPromptProvider
    {
        public Task<PromptResolution> GetAsync(string name, CancellationToken cancellationToken) =>
            Task.FromResult(PromptResolution.Embedded(name, EmbeddedPrompts.Text(name)));
    }

    /// <summary>Records every call; answers every criterion as unclear.</summary>
    private sealed class FakeJudge : ICriteriaJudge
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _calls = new();

        public IReadOnlyList<string> Calls => [.. _calls];

        public Task<CriteriaJudgment> JudgeAsync(string offerText, SourceCriteria criteria, CancellationToken cancellationToken)
        {
            _calls.Enqueue(offerText);
            var verdicts = criteria.Criteria.Select(c => new CriterionVerdict(
                c.Id, CriterionVerdictStatus.Answered, CriterionAnswer.Unclear, new CriterionProbabilities(0.1, 0.1, 0.8))).ToList();
            return Task.FromResult(new CriteriaJudgment(verdicts, 0m, null));
        }
    }
}
