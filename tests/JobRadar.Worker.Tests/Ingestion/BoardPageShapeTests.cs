using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Criteria;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using Microsoft.Extensions.AI;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>
/// Board shapes whose offers the setup must reach (#414), on invented pages served by one <see cref="LoopbackHttpServer"/>
/// through the real <see cref="PublicSourceFetcher"/>, a fake <c>board-setup</c> model and a fake extraction model. Each
/// test runs <see cref="BoardSetupAnalyzer"/> and then <see cref="BoardTestRead"/> with one <see cref="BoardSetupBudget"/>,
/// the path <c>BoardSetupService.SetUpAsync</c> takes. The fake model gives its final plan only when the page holding the
/// offers reached it, so a test fails when the setup stops reaching that page. No network, no real model.
/// </summary>
public sealed class BoardPageShapeTests
{
    private const string UserAgent = "JobRadarTest/1.0 (+https://example.test)";
    private const string BoardAddress = "93.184.216.34";
    private const string NoOffers = """{"outcome":"no_offers","plan":null,"open_url":null,"open_kind":null}""";

    private static readonly SourceCriteria Criteria = new([new SourceCriterion("c1", SourceCriterionKind.Skill, ".NET")]);

    // ---- (a) offers after a very large <head> ------------------------------------------------------------------

    [Fact]
    public async Task OffersAfterAHeadLargerThanThePageLimitStillGiveAPlanWhoseTestReadFindsThem()
    {
        const string host = "bigheadjobs.example.test";
        const string marker = "BIGHEAD-LIST-7f31";
        string[] titles = ["Invented Platform Engineer", "Invented Backend Developer"];
        var head = LargeHead();
        Assert.True(head.Length >= 100_000);
        await using var board = new Board(host, new Dictionary<string, string>
        {
            ["/"] = $"<!doctype html><html><head>{head}</head><body><h1>Open roles</h1>{OfferList(titles, marker)}</body></html>",
        });
        var model = new ScriptedChatClient()
            .On(marker, ScriptedAnswer.Reply(HtmlPlan(board.Url("/"))))
            .Respond(_ => ScriptedAnswer.Reply(NoOffers));
        var budget = BoardSetupBudget.Create(new LlmOptions());

        var setup = await board.Analyzer(model).AnalyzeAsync(new Uri(board.Url("/")), Criteria, budget, CancellationToken.None);

        Assert.Null(setup.RefusalCode);
        var plan = Assert.IsType<ReadPlan>(setup.Plan);
        Assert.Equal(ReadMethod.HtmlListing, plan.Method);
        var read = await board.TestRead().RunAsync(Settings(), plan, Criteria, budget, CancellationToken.None);
        AssertReadFinds(read, titles);
        board.AssertStayedOnTestHosts();
    }

    // ---- (b) a home page that only links to the job list ---------------------------------------------------------

    [Fact]
    public async Task AHomePageThatOnlyLinksToTheJobListGivesAPlanOnTheJobListWhoseTestReadFindsItsOffers()
    {
        const string host = "linkhome.example.test";
        const string marker = "LINKED-LIST-29ac";
        string[] titles = ["Invented Data Engineer", "Invented Site Reliability Engineer"];
        await using var board = new Board(host, new Dictionary<string, string>
        {
            ["/"] = """
                <html><head><title>Welcome</title></head><body>
                <h1>Find your next role with us</h1><p>We connect people with teams.</p>
                <a href="/jobs">Browse all jobs</a></body></html>
                """,
            ["/jobs"] = $"<html><head><title>Jobs</title></head><body>{OfferList(titles, marker)}</body></html>",
        });
        var jobList = board.Url("/jobs");
        var model = new ScriptedChatClient()
            .On(marker, ScriptedAnswer.Reply(HtmlPlan(jobList)))
            .Respond(_ => ScriptedAnswer.Reply(OpenListing(jobList)));
        var budget = BoardSetupBudget.Create(new LlmOptions());

        var setup = await board.Analyzer(model).AnalyzeAsync(new Uri(board.Url("/")), Criteria, budget, CancellationToken.None);
        var setupRequests = board.Server.Requests;

        Assert.Null(setup.RefusalCode);
        var plan = Assert.IsType<ReadPlan>(setup.Plan);
        Assert.Equal(jobList, plan.ListingUrlTemplate);
        Assert.Single(setupRequests, r => r.Path == "/jobs");
        Assert.Equal(2, model.Calls.Count);
        var read = await board.TestRead().RunAsync(Settings(), plan, Criteria, budget, CancellationToken.None);
        AssertReadFinds(read, titles);
        board.AssertStayedOnTestHosts();
    }

    // ---- (c) a home page aimed at employers, the job list elsewhere on the host ----------------------------------

    [Fact]
    public async Task AnEmployersHomePageGivesAPlanOnTheCandidatesJobListElsewhereOnTheHost()
    {
        const string host = "hireside.example.test";
        const string marker = "CANDIDATES-LIST-c4e0";
        string[] titles = ["Invented Mobile Developer", "Invented QA Automation Engineer"];
        await using var board = new Board(host, new Dictionary<string, string>
        {
            ["/"] = """
                <html><head><title>Hire faster</title></head><body>
                <h1>Reach thousands of engineers</h1>
                <nav><a href="/employers/post-a-job">Post a job</a> <a href="/pricing">Pricing</a>
                <a href="/contact-sales">Contact sales</a> <a href="/employers/login">Employer login</a></nav>
                <section><h2>Plans for every team</h2><p>Starter, Growth and Enterprise.</p></section>
                <footer><a href="/candidates/offers">Looking for a job?</a></footer></body></html>
                """,
            ["/candidates/offers"] = $"<html><head><title>Offers</title></head><body>{OfferList(titles, marker)}</body></html>",
        });
        var jobList = board.Url("/candidates/offers");
        var model = new ScriptedChatClient()
            .On(marker, ScriptedAnswer.Reply(HtmlPlan(jobList)))
            .Respond(_ => ScriptedAnswer.Reply(OpenListing(jobList)));
        var budget = BoardSetupBudget.Create(new LlmOptions());

        var setup = await board.Analyzer(model).AnalyzeAsync(new Uri(board.Url("/")), Criteria, budget, CancellationToken.None);

        Assert.Null(setup.RefusalCode);
        var plan = Assert.IsType<ReadPlan>(setup.Plan);
        Assert.Equal(jobList, plan.ListingUrlTemplate);
        var read = await board.TestRead().RunAsync(Settings(), plan, Criteria, budget, CancellationToken.None);
        AssertReadFinds(read, titles);
        board.AssertStayedOnTestHosts();
    }

    // ---- (d) a page without offers whose board has a public JSON API ---------------------------------------------

    [Fact]
    public async Task APageWithoutOffersThatReferencesAPublicJsonApiGivesAJsonApiPlanWhoseTestReadFindsItsOffers()
    {
        const string host = "apiboard.example.test";
        const string marker = "API-ANSWER-5b9d";
        string[] titles = ["Invented Cloud Architect", "Invented Frontend Engineer"];
        await using var board = new Board(host, new Dictionary<string, string>
        {
            ["/"] = """
                <html><head><title>Careers</title></head><body><h1>Careers</h1><div id="app">Loading…</div>
                <script src="/api/offers.json?page=1"></script></body></html>
                """,
        });
        board.Json("/api/offers.json", new JsonObject
        {
            ["offers"] = new JsonArray([.. titles.Select((t, i) => (JsonNode)new JsonObject
            {
                ["id"] = $"o{i + 1}",
                ["url"] = $"http://{host}/offers/{i + 1}",
                ["title"] = t,
                ["content"] = $"{marker} remote, invented team",
            })]),
        }.ToJsonString());
        var model = new ScriptedChatClient()
            .On(marker, ScriptedAnswer.Reply(JsonApiPlan(board.Url("/api/offers.json") + "?page={page}")))
            .Respond(_ => ScriptedAnswer.Reply(NoOffers));
        var budget = BoardSetupBudget.Create(new LlmOptions());

        var setup = await board.Analyzer(model).AnalyzeAsync(new Uri(board.Url("/")), Criteria, budget, CancellationToken.None);
        var setupRequests = board.Server.Requests;

        Assert.Null(setup.RefusalCode);
        var plan = Assert.IsType<ReadPlan>(setup.Plan);
        Assert.Equal(ReadMethod.JsonApi, plan.Method);
        Assert.Contains(setupRequests, r => r.Path == "/api/offers.json");
        var read = await board.TestRead().RunAsync(Settings(), plan, Criteria, budget, CancellationToken.None);
        AssertReadFinds(read, titles);
        board.AssertStayedOnTestHosts();
    }

    // ---- (e) a search form and a filter panel before 200 linked cards (#455) -------------------------------------

    [Fact]
    public async Task ASearchFormAndAFilterPanelBeforeTwoHundredCardsStillLetTheFirstCallSeeTheOfferLinksAndGiveAPlan()
    {
        const string host = "filtersfirst.example.test";
        var titles = Enumerable.Range(1, 200).Select(i => $"Invented Filtered Role {i}").ToArray();
        var head = LargeHead();
        var cards = string.Concat(titles.Select((t, i) =>
            $"<div class=\"card-{(i + 1) * 7919 % 4096:x3}\"><a href=\"/offers/{i + 1}\"><img src=\"/c/{i + 1}.png\" alt=\"\"></a>"
            + $"<div><div><h3><a href=\"/offers/{i + 1}\">{t}</a></h3></div></div><p>Remote, invented team</p></div>"));
        var search = "<form role=\"search\"><input type=\"text\" name=\"q\" aria-label=\"Search\"><button type=\"submit\">Search</button></form>";
        var filters = "<aside class=\"filters\"><form>" + string.Concat(Enumerable.Range(1, 220).Select(i =>
            $"<label class=\"flt-{i}\"><input type=\"checkbox\" name=\"tech{i}\">Invented technology {i}</label>")) + "</form></aside>";
        Assert.True(filters.Length > 10_000);
        await using var board = new Board(host, new Dictionary<string, string>
        {
            ["/"] = $"<!doctype html><html><head>{head}</head><body>{search}{filters}<main><div class=\"offers\">{cards}</div></main></body></html>",
        });
        var model = new ScriptedChatClient()
            .On("href=\"/offers/1\"", ScriptedAnswer.Reply(HtmlPlan(board.Url("/"), "div.offers > div", "h3", "p")))
            .Respond(_ => ScriptedAnswer.Reply(NoOffers));
        var budget = BoardSetupBudget.Create(new LlmOptions());

        var setup = await board.Analyzer(model).AnalyzeAsync(new Uri(board.Url("/")), Criteria, budget, CancellationToken.None);

        var firstCall = UserText(model.Calls[0]);
        Assert.Contains("href=\"/offers/1\"", firstCall, StringComparison.Ordinal);
        Assert.Contains("href=\"/offers/2\"", firstCall, StringComparison.Ordinal);
        Assert.Null(setup.RefusalCode);
        var plan = Assert.IsType<ReadPlan>(setup.Plan);
        Assert.Equal(ReadMethod.HtmlListing, plan.Method);
        var read = await board.TestRead().RunAsync(Settings(), plan, Criteria, budget, CancellationToken.None);
        AssertReadFinds(read, titles[..2]);
        board.AssertStayedOnTestHosts();
    }

    // ---- (f) an HTML listing of titles and links, the description on each offer's own page (#456) ----------------

    [Fact]
    public async Task AnHtmlListingWhoseDetailHasNoUrlFieldsOpensEachItemsLinkAndTheTestReadFindsWorkingOfferPages()
    {
        const string host = "linkdetail.example.test";
        const string marker = "LINK-DETAIL-LIST-3d8e";
        string[] titles = ["Invented Machine Learning Engineer", "Invented Platform Developer"];
        await using var board = new Board(host, new Dictionary<string, string>
        {
            ["/jobs"] = "<html><head><title>Jobs</title></head><body><ul class=\"offers\">" + string.Concat(titles.Select((t, i) =>
                $"<li class=\"offer\"><a href=\"/offers/{i + 1}\"><h2>{t}</h2></a></li>")) + $"</ul><p>{marker}</p></body></html>",
            ["/offers/1"] = "<html><body><nav>Other offers</nav><section class=\"description\">Invented ML role, B2B 200 PLN/h, Python and C#.</section></body></html>",
            ["/offers/2"] = "<html><body><nav>Other offers</nav><section class=\"description\">Invented platform role, UoP 20000 PLN, .NET.</section></body></html>",
        });
        var jobList = board.Url("/jobs");
        var model = new ScriptedChatClient()
            .On(marker, ScriptedAnswer.Reply(HtmlPlanWithLinkDetail(jobList, "section.description")))
            .Respond(_ => ScriptedAnswer.Reply(NoOffers));
        var budget = BoardSetupBudget.Create(new LlmOptions());

        var setup = await board.Analyzer(model).AnalyzeAsync(new Uri(jobList), Criteria, budget, CancellationToken.None);

        Assert.Null(setup.RefusalCode);
        var plan = Assert.IsType<ReadPlan>(setup.Plan);
        Assert.Equal(ReadMethod.HtmlListing, plan.Method);
        Assert.NotNull(plan.Detail);
        Assert.Null(plan.Detail.UrlPath);
        Assert.Null(plan.Detail.UrlTemplate);
        var read = await board.TestRead().RunAsync(Settings(), plan, Criteria, budget, CancellationToken.None);
        AssertReadFinds(read, titles);
        Assert.Equal(OfferPagesStatus.Working, read.OfferPages);
        Assert.Contains(board.Server.Requests, r => r.Path.StartsWith("/offers/", StringComparison.Ordinal));
        board.AssertStayedOnTestHosts();
    }

    // ---- helpers -----------------------------------------------------------------------------------------------

    private static void AssertReadFinds(BoardTestReadResult read, string[] titles)
    {
        Assert.Equal(BoardTestReadStatus.Read, read.Status);
        Assert.NotNull(read.VerifiedPlan);
        Assert.All(titles, title => Assert.Contains(read.Samples, s => s.Title == title));
    }

    private static OfferSourceSettings Settings() => new("board", "Board", "JobRadarTest/1.0", 60_000, TimeSpan.FromDays(1), null);

    /// <summary>A head of invented scripts, styles and meta tags, well over 100,000 characters.</summary>
    private static string LargeHead()
    {
        var head = new StringBuilder("<title>Invented board</title>");
        for (var i = 0; head.Length < 120_000; i++)
        {
            head.Append(CultureInvariant($"<meta name=\"invented-meta-{i}\" content=\"invented value number {i} for the test page\">"));
            head.Append(CultureInvariant($"<style>.invented-{i} {{ margin: {i % 9}px; padding: {i % 7}px; color: #{i % 999:000}; }}</style>"));
            head.Append(CultureInvariant($"<script>window.inventedConfig{i} = {{ id: {i}, flag: true, label: \"invented setting {i}\" }};</script>"));
        }

        return head.ToString();
    }

    private static string CultureInvariant(FormattableString text) => FormattableString.Invariant(text);

    private static string OfferList(string[] titles, string marker) =>
        "<ul class=\"offers\">" + string.Concat(titles.Select((t, i) =>
            $"<li class=\"offer\"><a href=\"/offers/{i + 1}\"><h2>{t}</h2></a><p>{marker} remote, invented team</p></li>")) + "</ul>";

    private static string OpenListing(string url) => new JsonObject
    {
        ["outcome"] = "open_page",
        ["plan"] = null,
        ["open_url"] = url,
        ["open_kind"] = "listing",
    }.ToJsonString();

    private static string UserText(FakeChatCall call) => string.Join('\n', call.Messages.Where(m => m.Role == ChatRole.User).Select(m => m.Text));

    private static string HtmlPlan(string listingUrl, string itemSelector = "li.offer", string titleSelector = "h2", string contentSelector = "p") => new JsonObject
    {
        ["outcome"] = "plan",
        ["open_url"] = null,
        ["open_kind"] = null,
        ["plan"] = new JsonObject
        {
            ["method"] = "HtmlListing",
            ["listingUrlTemplate"] = listingUrl,
            ["paging"] = new JsonObject { ["start"] = 1, ["step"] = 1, ["maxPages"] = 1 },
            ["items"] = null,
            ["searchOptions"] = new JsonArray(),
            ["detail"] = null,
            ["embeddedJsonSelector"] = null,
            ["listing"] = new JsonObject
            {
                ["itemSelector"] = itemSelector,
                ["linkSelector"] = "a",
                ["titleSelector"] = titleSelector,
                ["contentSelector"] = contentSelector,
                ["nextPageSelector"] = null,
            },
        },
    }.ToJsonString();

    private static string HtmlPlanWithLinkDetail(string listingUrl, string descriptionSelector)
    {
        var answer = JsonNode.Parse(HtmlPlan(listingUrl))!.AsObject();
        var plan = answer["plan"]!.AsObject();
        plan["detail"] = new JsonObject
        {
            ["urlPath"] = null,
            ["urlTemplate"] = null,
            ["content"] = new JsonObject { ["kind"] = "CssSelector", ["value"] = descriptionSelector },
        };
        plan["listing"]!["contentSelector"] = null;
        return answer.ToJsonString();
    }

    private static string JsonApiPlan(string listingUrlTemplate) => new JsonObject
    {
        ["outcome"] = "plan",
        ["open_url"] = null,
        ["open_kind"] = null,
        ["plan"] = new JsonObject
        {
            ["method"] = "JsonApi",
            ["listingUrlTemplate"] = listingUrlTemplate,
            ["paging"] = new JsonObject { ["start"] = 1, ["step"] = 1, ["maxPages"] = 1 },
            ["items"] = new JsonObject
            {
                ["itemsPath"] = "$.offers",
                ["idPath"] = "$.id",
                ["urlPath"] = "$.url",
                ["titlePath"] = "$.title",
                ["contentPath"] = "$.content",
            },
            ["searchOptions"] = new JsonArray(),
            ["detail"] = null,
            ["embeddedJsonSelector"] = null,
            ["listing"] = null,
        },
    }.ToJsonString();

    /// <summary>
    /// One invented board on a loopback server, answering by path (any other path, robots.txt included, is 404). Its host
    /// is known only to a <see cref="StrictHostResolver"/>, and a <see cref="RecordingConnector"/> records every
    /// connection; the analyzer and the test read share both.
    /// </summary>
    private sealed class Board : IAsyncDisposable
    {
        private readonly string _host;
        private readonly Dictionary<string, ServedResponse> _pages;
        private readonly StrictHostResolver _resolver;
        private readonly RecordingConnector _connector = new();

        public Board(string host, Dictionary<string, string> pages)
        {
            _host = host;
            _pages = pages.ToDictionary(p => p.Key, p => ServedResponse.Ok(p.Value), StringComparer.Ordinal);
            _resolver = new StrictHostResolver().Map(host, BoardAddress);
            Server = new LoopbackHttpServer(Serve);
        }

        public LoopbackHttpServer Server { get; }

        public string Url(string path) => $"http://{_host}:{Server.Port}{path}";

        public void Json(string path, string body) => _pages[path] = ServedResponse.Ok(body);

        /// <summary>The real analyzer over a real fetcher; only its pacing is raised so a test doesn't wait 2 s a page.</summary>
        public BoardSetupAnalyzer Analyzer(ScriptedChatClient model) =>
            new(model, new EmbeddedOnlyPrompts(), UserAgent, settings =>
                new PublicSourceFetcher(settings with { RateLimit = 60_000 }, _resolver, TimeProvider.System, connector: _connector));

        public BoardTestRead TestRead() =>
            new(
                new UnclearJudge(),
                new ScriptedChatClient().Respond(_ => ScriptedAnswer.Throw(new LlmNotConfiguredException("Llm:Models:Extraction", "is not set"))),
                new EmbeddedOnlyPrompts(),
                _resolver,
                TimeProvider.System,
                connector: _connector);

        public void AssertStayedOnTestHosts()
        {
            Assert.NotEmpty(_resolver.Lookups);
            Assert.All(_resolver.Lookups, h => Assert.Equal(_host, h));
            Assert.NotEmpty(_connector.Calls);
            Assert.All(_connector.Calls, endpoint => Assert.Equal(IPAddress.Parse(BoardAddress), endpoint.Address));
            Assert.All(Server.Requests, r => Assert.Equal(_host, r.Headers.GetValueOrDefault("Host", string.Empty).Split(':')[0]));
        }

        public ValueTask DisposeAsync() => Server.DisposeAsync();

        private ServedResponse Serve(ServedRequest request) =>
            _pages.TryGetValue(request.Path, out var page) ? page : new ServedResponse(404);
    }

    private sealed class EmbeddedOnlyPrompts : IPromptProvider
    {
        public Task<PromptResolution> GetAsync(string name, CancellationToken cancellationToken) =>
            Task.FromResult(PromptResolution.Embedded(name, EmbeddedPrompts.Text(name)));
    }

    /// <summary>Never called: the plans have no search options. Answers every criterion as unclear if it were.</summary>
    private sealed class UnclearJudge : ICriteriaJudge
    {
        public Task<CriteriaJudgment> JudgeAsync(string offerText, SourceCriteria criteria, CancellationToken cancellationToken) =>
            Task.FromResult(new CriteriaJudgment(
                [.. criteria.Criteria.Select(c => new CriterionVerdict(
                    c.Id, CriterionVerdictStatus.Answered, CriterionAnswer.Unclear, new CriterionProbabilities(0.1, 0.1, 0.8)))],
                0m,
                null));
    }
}
