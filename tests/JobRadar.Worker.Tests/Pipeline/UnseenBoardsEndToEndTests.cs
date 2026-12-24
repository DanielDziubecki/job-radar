extern alias Api;

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Criteria;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using JobRadar.Core.Telemetry;
using JobRadar.Worker.Tests.Ingestion;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using ApiProgram = Api::Program;

namespace JobRadar.Worker.Tests.Pipeline;

/// <summary>
/// Three invented job boards that no prompt or production code names (a JSON API, a feed only, and HTML listing pages
/// with offer pages), each added by its address on /sources in the real API host, previewed, confirmed and then read
/// by the real scheduled worker host over one migrated Postgres database (#269). The boards are served by one loopback
/// server through the test connector; the setup model, the source-filter model, extraction and the criteria judge are
/// fakes. No other host can be resolved, so no live board or model is contacted.
/// </summary>
[Collection(HostTestsGroup.Name)]
public sealed partial class UnseenBoardsEndToEndTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>, IDisposable
{
    // Invented hosts under the reserved .test TLD; UnseenBoardHostsAppearNowhereInSrc proves src/ never names them.
    private const string ApiBoardHost = "vantlow-careers.test";
    private const string FeedBoardHost = "mirefeed-jobs.test";
    private const string HtmlBoardHost = "plinthwork-board.test";
    private const string BoardAddress = "93.184.216.34";
    private const string Filter = "remote roles only";

    private static readonly string[] Hosts = [ApiBoardHost, FeedBoardHost, HtmlBoardHost];

    private readonly string _root = Directory.CreateTempSubdirectory("jobradar-unseen-boards-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ThreeUnseenBoardsAddedByAddressArePreviewedConfirmedAndArchivedByTheScheduledRunWithNoSetupCall()
    {
        await using var server = new LoopbackHttpServer(Boards.Serve);
        var boards = new Boards(server.Port);
        var database = await postgres.CreateMigratedDatabaseAsync();
        await using (var settings = PostgresContainerFixture.NewContext(database))
        {
            await new AppSettingsStore(settings).SetLanguageAsync(AppLanguage.En, CancellationToken.None);
        }

        // Each check's filter sentence takes one use of the monthly source-filter allowance (#301).
        await SourceFilterAllowanceSeeds.SeedApprovalAsync(database, SourceFilterAllowanceSeeds.Ample);

        var apiResolver = new StrictHostResolver().Map(ApiBoardHost, BoardAddress).Map(FeedBoardHost, BoardAddress).Map(HtmlBoardHost, BoardAddress);
        var apiConnector = new RecordingConnector();
        var setupModel = new ScriptedChatClient()
            .On(Boards.ApiPageMarker, ScriptedAnswer.Reply(boards.ApiPlanAnswer()))
            .On(Boards.FeedPageMarker, ScriptedAnswer.Reply(boards.FeedPlanAnswer()))
            .On(Boards.HtmlPageMarker, ScriptedAnswer.Reply(boards.HtmlPlanAnswer()));
        await using var google = new FakeGoogle();
        await using var api = CreateApi(database, google, services =>
        {
            services.AddKeyedSingleton<IChatClient>(LlmSteps.BoardSetup, setupModel);
            services.AddKeyedSingleton<IChatClient>(LlmSteps.SourceFilter, FilterModel());
            services.AddKeyedSingleton<IChatClient>(LlmSteps.Extraction, ExtractionModel());
            services.AddSingleton<ICriteriaJudge>(new MeetsEveryCriterionJudge());
            services.AddSingleton<TelemetryHostResolver>(apiResolver);
            services.AddSingleton<ISourceConnector>(apiConnector);
        });
        var browser = new TestBrowser(api.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri("https://localhost"),
        }));
        await GoogleSignIn.SignInOwnerAsync(browser, google);
        var token = await EditorTokenAsync(browser);

        // AC1: each typed address is set up and previewed from its own pages; nothing is saved yet.
        var previews = new Dictionary<string, string>();
        foreach (var (host, name, address) in boards.Added)
        {
            using var check = await browser.PostFormAsync("/sources?handler=Check", BoardFields(token, name, address));
            Assert.Equal(HttpStatusCode.OK, check.StatusCode);
            var form = WebUtility.HtmlDecode(EditorForm(await check.Content.ReadAsStringAsync()));
            Assert.NotEmpty(Hidden(form, "PendingSetup"));
            Assert.Contains($"<span class=\"sample-title\">{Boards.Titles[host][0]}</span>", form, StringComparison.Ordinal);
            previews[host] = form;
        }

        Assert.Single(setupModel.CallsFor(Boards.ApiPageMarker));
        Assert.Single(setupModel.CallsFor(Boards.FeedPageMarker));
        Assert.Single(setupModel.CallsFor(Boards.HtmlPageMarker));
        Assert.Equal(3, setupModel.Calls.Count);
        Assert.Empty(await SourcesAsync(database));

        // AC2: board C's preview shows the pay / contract type / requirements marks, read from its offer pages.
        var htmlPreview = previews[HtmlBoardHost];
        var marks = FieldMarkPattern().Matches(htmlPreview).Select(m => $"{m.Groups["name"].Value}:{m.Groups["state"].Value}").ToList();
        Assert.Equal(["Pay:Found", "Contract type:Found", "Requirements:Found", "Pay:Found", "Contract type:Found", "Requirements:Found"], marks);
        Assert.Contains("From its offer page", htmlPreview, StringComparison.Ordinal);
        Assert.Contains(server.Requests, r => Boards.HostOf(r) == HtmlBoardHost && Boards.HtmlOfferPaths.Contains(r.Path));

        // AC3: confirming each preview saves one enabled Board row with its verified plan and its own archive key.
        foreach (var (host, name, address) in boards.Added)
        {
            using var confirm = await browser.PostFormAsync("/sources", BoardFields(token, name, address, Hidden(previews[host], "PendingSetup")));
            Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        }

        var saved = (await SourcesAsync(database)).ToDictionary(s => new Uri(s.Url).Host);
        Assert.Equal(Hosts.Order(), saved.Keys.Order());
        Assert.Equal(ReadMethod.JsonApi, ReadPlan.FromJson(Assert.IsType<string>(saved[ApiBoardHost].ReadPlan)).Method);
        Assert.Equal(ReadMethod.Feed, ReadPlan.FromJson(Assert.IsType<string>(saved[FeedBoardHost].ReadPlan)).Method);
        Assert.Equal(ReadMethod.HtmlListing, ReadPlan.FromJson(Assert.IsType<string>(saved[HtmlBoardHost].ReadPlan)).Method);
        foreach (var (host, name, address) in boards.Added)
        {
            var source = saved[host];
            Assert.Equal((OfferSource.BoardKind, address, true, name), (source.Kind, source.Url, source.Enabled, source.DisplayName));
            Assert.StartsWith(OfferSource.ArchiveKeyPrefix, source.ArchiveKey, StringComparison.Ordinal);
            Assert.Null(source.LastRunAt);
        }

        Assert.Equal(3, saved.Values.Select(s => s.ArchiveKey).Distinct(StringComparer.Ordinal).Count());
        using (var listed = await browser.GetAsync("/sources"))
        {
            var page = await listed.Content.ReadAsStringAsync();
            foreach (var (_, name, _) in boards.Added)
            {
                Assert.Contains("Never fetched", SourceRow(page, name), StringComparison.Ordinal);
            }
        }

        // AC4: the worker waits for its 06:00 run on a fake clock, then reads the three saved plans.
        var setupCallsAfterChecks = setupModel.Calls.Count;
        var requestsBeforeRun = server.Requests.Count;
        var workerResolver = new StrictHostResolver().Map(ApiBoardHost, BoardAddress).Map(FeedBoardHost, BoardAddress).Map(HtmlBoardHost, BoardAddress);
        var workerConnector = new RecordingConnector();
        var workerSetupModel = new ScriptedChatClient();
        var workerFilterModel = new ScriptedChatClient();
        var clock = new ScheduleClock();
        using var worker = BuildWorker(database, clock, services =>
        {
            services.AddSingleton<TelemetryHostResolver>(workerResolver);
            services.AddSingleton<ISourceConnector>(workerConnector);
            services.AddKeyedSingleton<IChatClient>(LlmSteps.BoardSetup, workerSetupModel);
            services.AddKeyedSingleton<IChatClient>(LlmSteps.SourceFilter, workerFilterModel);
            services.AddKeyedSingleton<IChatClient>(LlmSteps.Extraction, ExtractionModel());
            services.AddKeyedSingleton<IChatClient>(LlmSteps.Ranking, new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("""{"score":70,"reason":"Synthetic fit.","gaps":[]}""")));
            services.AddSingleton<ICriteriaJudge>(new MeetsEveryCriterionJudge());
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await worker.StartAsync(timeout.Token);
        try
        {
            await clock.Ready.Task.WaitAsync(timeout.Token);
            // The fetcher spaces each board's requests on the worker's clock: keep it moving until every row has a result.
            while (true)
            {
                var rows = await SourcesAsync(database);
                if (rows.All(r => r.LastRunAt is not null))
                {
                    break;
                }

                clock.Advance(TimeSpan.FromSeconds(2));
                await Task.Delay(100, timeout.Token);
            }
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        var recorded = (await SourcesAsync(database)).ToDictionary(s => new Uri(s.Url).Host);
        await using var context = PostgresContainerFixture.NewContext(database);
        var raw = await context.RawOffers.AsNoTracking().ToListAsync();
        foreach (var host in Hosts)
        {
            var source = recorded[host];
            Assert.Equal((OfferSourceFetchStatus.Succeeded, (string?)null), (source.LastStatus, source.FailureReason));
            Assert.True(source.OffersRead > 0, $"{host} read no offers");
            var archivedUrls = raw.Where(r => r.Source == source.ArchiveKey).Select(r => PayloadString(r.Payload, "url")).Order(StringComparer.Ordinal);
            Assert.Equal(boards.OfferUrls(host).Order(StringComparer.Ordinal), archivedUrls);
        }

        Assert.Equal(6, raw.Count);
        Assert.Empty(workerSetupModel.Calls);
        Assert.Empty(workerFilterModel.Calls);
        Assert.Equal(setupCallsAfterChecks, setupModel.Calls.Count);

        // AC5: board C's archived offers carry their offer page's own text, fully read; each page opened once in the run.
        foreach (var offer in raw.Where(r => r.Source == recorded[HtmlBoardHost].ArchiveKey))
        {
            var id = new Uri(PayloadString(offer.Payload, "url")).AbsolutePath.Split('/')[^1];
            Assert.Contains(Boards.PageOnlyText(id), PayloadString(offer.Payload, "content"), StringComparison.Ordinal);
            Assert.DoesNotContain(Boards.PageOnlyText(id), Boards.HtmlListingPage(), StringComparison.Ordinal);
            Assert.Null(offer.NotFullyReadSince);
        }

        var runRequests = server.Requests.Skip(requestsBeforeRun).ToList();
        foreach (var path in Boards.HtmlOfferPaths)
        {
            Assert.Single(runRequests, r => Boards.HostOf(r) == HtmlBoardHost && r.Path == path);
        }

        // AC8: only the three invented hosts were ever looked up, and every connection went to their mapped address.
        Assert.All(apiResolver.Lookups.Concat(workerResolver.Lookups), host => Assert.Contains(host, Hosts));
        Assert.All(apiConnector.Calls.Concat(workerConnector.Calls), endpoint => Assert.Equal(IPAddress.Parse(BoardAddress), endpoint.Address));
        Assert.All(server.Requests, r => Assert.Contains(Boards.HostOf(r), Hosts));
    }

    [Fact]
    public void UnseenBoardHostsAppearNowhereInSrc()
    {
        var src = Path.Combine(RepositoryRoot(), "src");
        var separator = Path.DirectorySeparatorChar;
        var files = Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{separator}bin{separator}", StringComparison.Ordinal) && !f.Contains($"{separator}obj{separator}", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(files);

        var hits = files
            .SelectMany(f => Hosts.Where(h => File.ReadAllText(f).Contains(h, StringComparison.OrdinalIgnoreCase)).Select(h => $"{h} in {Path.GetRelativePath(src, f)}"))
            .ToList();

        Assert.Empty(hits);
    }

    /// <summary>The three invented boards: their pages, offers and the plans the fake setup model answers with.</summary>
    private sealed class Boards(int port)
    {
        public const string ApiPageMarker = "Vantlow Careers: open roles";
        public const string FeedPageMarker = "Mirefeed Jobs: subscribe to our openings";
        public const string HtmlPageMarker = "Plinthwork Board: today's offers";

        public static readonly Dictionary<string, string[]> Titles = new()
        {
            [ApiBoardHost] = ["Vantlow Platform Engineer", "Vantlow Backend Developer"],
            [FeedBoardHost] = ["Mirefeed Data Engineer", "Mirefeed Site Reliability Engineer"],
            [HtmlBoardHost] = ["Plinthwork .NET Developer", "Plinthwork ML Engineer"],
        };

        public static readonly string[] HtmlOfferPaths = ["/offers/c1", "/offers/c2"];

        public IEnumerable<(string Host, string Name, string Address)> Added =>
        [
            (ApiBoardHost, "Invented JSON board", $"http://{ApiBoardHost}:{port}/careers"),
            (FeedBoardHost, "Invented feed board", $"http://{FeedBoardHost}:{port}/"),
            (HtmlBoardHost, "Invented HTML board", $"http://{HtmlBoardHost}:{port}/offers"),
        ];

        public IEnumerable<string> OfferUrls(string host) => host switch
        {
            ApiBoardHost => [$"http://{ApiBoardHost}:{port}/careers/a1", $"http://{ApiBoardHost}:{port}/careers/a2"],
            FeedBoardHost => [$"http://{FeedBoardHost}:{port}/jobs/b1", $"http://{FeedBoardHost}:{port}/jobs/b2"],
            _ => HtmlOfferPaths.Select(p => $"http://{HtmlBoardHost}:{port}{p}"),
        };

        public static string PageOnlyText(string id) => $"Full description of offer {id}, only on its own page: B2B 120-150 PLN/h, requires C# and Kubernetes.";

        public static string HostOf(ServedRequest request) => request.Headers.GetValueOrDefault("Host", string.Empty).Split(':')[0];

        public static ServedResponse Serve(ServedRequest request) => (HostOf(request), request.Path) switch
        {
            (ApiBoardHost, "/careers") => ServedResponse.Ok($"""
                <html><head><title>{ApiPageMarker}</title></head><body><h1>{ApiPageMarker}</h1>
                <script src="/api/openings.json?page=1"></script></body></html>
                """),
            (ApiBoardHost, "/api/openings.json") => ServedResponse.Ok(request.Target.Contains("page=1", StringComparison.Ordinal)
                ? new JsonObject
                {
                    ["openings"] = new JsonArray(
                        Opening(request, "a1", Titles[ApiBoardHost][0]),
                        Opening(request, "a2", Titles[ApiBoardHost][1])),
                }.ToJsonString()
                : """{"openings":[]}"""),
            (FeedBoardHost, "/") => ServedResponse.Ok($"""
                <html><head><title>{FeedPageMarker}</title>
                <link rel="alternate" type="application/rss+xml" href="/openings.rss"></head><body><h1>{FeedPageMarker}</h1></body></html>
                """),
            (FeedBoardHost, "/openings.rss") => ServedResponse.Ok($"""
                <rss version="2.0"><channel><title>Mirefeed</title>
                  <item><guid>b1</guid><link>http://{request.Headers["Host"]}/jobs/b1</link><title>{Titles[FeedBoardHost][0]}</title><description>Remote, B2B 130 PLN/h, requires Python.</description></item>
                  <item><guid>b2</guid><link>http://{request.Headers["Host"]}/jobs/b2</link><title>{Titles[FeedBoardHost][1]}</title><description>Remote, B2B 140 PLN/h, requires Go.</description></item>
                </channel></rss>
                """),
            (HtmlBoardHost, "/offers") => ServedResponse.Ok(HtmlListingPage()),
            (HtmlBoardHost, "/offers/c1" or "/offers/c2") => ServedResponse.Ok($"""
                <html><body><h1>Offer</h1><div id="full-description">{PageOnlyText(request.Path.Split('/')[^1])}</div></body></html>
                """),
            _ => new ServedResponse(404),
        };

        public static string HtmlListingPage() => $"""
            <html><head><title>{HtmlPageMarker}</title></head><body><h1>{HtmlPageMarker}</h1><ul>
            <li class="offer"><a class="go" href="/offers/c1">Open</a><h3>{Titles[HtmlBoardHost][0]}</h3><p class="lead">Short teaser.</p></li>
            <li class="offer"><a class="go" href="/offers/c2">Open</a><h3>{Titles[HtmlBoardHost][1]}</h3><p class="lead">Another teaser.</p></li>
            </ul></body></html>
            """;

        private static JsonObject Opening(ServedRequest request, string id, string title) => new()
        {
            ["ref"] = id,
            ["link"] = $"http://{request.Headers["Host"]}/careers/{id}",
            ["name"] = title,
            ["summary"] = "Remote, B2B 150 PLN/h, requires C#.",
        };

        public string ApiPlanAnswer() => Answer(new JsonObject
        {
            ["method"] = "JsonApi",
            ["listingUrlTemplate"] = $"http://{ApiBoardHost}:{port}/api/openings.json?page={{page}}",
            ["paging"] = Paging(),
            ["items"] = new JsonObject { ["itemsPath"] = "$.openings", ["idPath"] = "$.ref", ["urlPath"] = "$.link", ["titlePath"] = "$.name", ["contentPath"] = "$.summary" },
            ["searchOptions"] = new JsonArray(),
            ["detail"] = null,
            ["listing"] = null,
        });

        public string FeedPlanAnswer() => Answer(new JsonObject
        {
            ["method"] = "Feed",
            ["listingUrlTemplate"] = $"http://{FeedBoardHost}:{port}/openings.rss",
            ["paging"] = Paging(),
            ["items"] = null,
            ["searchOptions"] = new JsonArray(),
            ["detail"] = null,
            ["listing"] = null,
        });

        public string HtmlPlanAnswer() => Answer(new JsonObject
        {
            ["method"] = "HtmlListing",
            ["listingUrlTemplate"] = $"http://{HtmlBoardHost}:{port}/offers",
            ["paging"] = Paging(),
            ["items"] = null,
            ["searchOptions"] = new JsonArray(),
            ["detail"] = new JsonObject
            {
                ["urlPath"] = "$.url",
                ["urlTemplate"] = null,
                ["content"] = new JsonObject { ["kind"] = "CssSelector", ["value"] = "#full-description" },
            },
            ["listing"] = new JsonObject
            {
                ["itemSelector"] = "li.offer",
                ["linkSelector"] = "a.go",
                ["titleSelector"] = "h3",
                ["contentSelector"] = "p.lead",
                ["nextPageSelector"] = null,
            },
        });

        // One listing page per read keeps the test read to one request per read (the API's fetcher paces in real time).
        private static JsonObject Paging() => new() { ["start"] = 1, ["step"] = 1, ["maxPages"] = 1 };

        private static string Answer(JsonObject plan) =>
            new JsonObject { ["outcome"] = "plan", ["open_url"] = null, ["open_kind"] = null, ["plan"] = WithNoEmbeddedJson(plan) }.ToJsonString();

        private static JsonObject WithNoEmbeddedJson(JsonObject plan)
        {
            plan["embeddedJsonSelector"] = null;
            return plan;
        }
    }

    /// <summary>A fake source-filter model that reads every sentence as one criterion: remote only.</summary>
    private static ScriptedChatClient FilterModel() =>
        new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("""
            {"criteria":[{"kind":"WorkMode","description":"Remote only","salary":null,"board_field":null}],"unusable":[]}
            """));

    /// <summary>A fake extraction model: every offer has pay, a B2B contract and required skills, at the payload's own URL.</summary>
    private static ScriptedChatClient ExtractionModel() =>
        new ScriptedChatClient().Respond(user => ScriptedAnswer.Reply(new JsonObject
        {
            ["title"] = "Synthetic Engineer",
            ["company"] = "Fictional Company",
            ["seniority"] = "senior",
            ["contractTypes"] = new JsonArray("B2B"),
            ["salaryRanges"] = new JsonArray(new JsonObject { ["contractType"] = "B2B", ["min"] = 120, ["max"] = 150, ["currency"] = "PLN", ["period"] = "hour" }),
            ["workMode"] = "remote",
            ["locations"] = new JsonArray(),
            ["requiredSkills"] = new JsonArray("C#"),
            ["niceToHaveSkills"] = new JsonArray(),
            ["postedDate"] = null,
            ["url"] = PayloadUrl().Match(user).Groups["url"].Value,
        }.ToJsonString()));

    /// <summary>Answers "meets" for every criterion, so no offer is dropped; no HTTP call.</summary>
    private sealed class MeetsEveryCriterionJudge : ICriteriaJudge
    {
        public Task<CriteriaJudgment> JudgeAsync(string offerText, SourceCriteria criteria, CancellationToken cancellationToken) =>
            Task.FromResult(new CriteriaJudgment(
                [.. criteria.Criteria.Select(c => new CriterionVerdict(c.Id, CriterionVerdictStatus.Answered, CriterionAnswer.Meets, new CriterionProbabilities(1, 0, 0)))],
                0m,
                null));
    }

    /// <summary>The real worker host over the shipped appsettings.json, scheduled at 06:00 UTC on a fake clock.</summary>
    private IHost BuildWorker(string database, ScheduleClock clock, Action<IServiceCollection> replace)
    {
        var contentRoot = Directory.CreateDirectory(Path.Combine(_root, "content")).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), Path.Combine(contentRoot, "appsettings.json"));
        var builder = WorkerHost.CreateBuilder(["--contentRoot", contentRoot, "--environment", "Production"]);
        builder.Configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(new Dictionary<string, string?>
        {
            ["ConnectionStrings:JobRadar"] = database,
            [TelemetryTestSettings.LlmEmbeddingModel] = "synthetic/embed-pinned",
            [PrivateDataGuard.EnabledSetting] = "true",
            ["Pipeline:TimeZone"] = "UTC",
            ["Pipeline:RunAt"] = "06:00:00",
        }));
        builder.Services.AddSingleton<IEnvironmentVariableReader>(FixedEnvironmentVariables.Staging());
        builder.Services.AddSingleton<TimeProvider>(clock);
        replace(builder.Services);
        builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new ScriptedEmbeddingGenerator());
        builder.Logging.ClearProviders();
        return builder.Build();
    }

    private static WebApplicationFactory<ApiProgram> CreateApi(string database, FakeGoogle google, Action<IServiceCollection> services) =>
        new WebApplicationFactory<ApiProgram>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:JobRadar", database);
            var settings = PrivateDataTestSettings.Open();
            settings["ConnectionStrings:JobRadar"] = database;
            settings[CostApprovals.RailwayEnvironmentSetting] = SourceFilterAllowanceSeeds.Environment;
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(TelemetryTestSettings.Isolated(settings)));
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.ConfigureTestServices(collection =>
            {
                google.AttachTo(collection);
                services(collection);
            });
        });

    private static List<KeyValuePair<string, string>> BoardFields(string token, string name, string address, string? pending = null)
    {
        List<KeyValuePair<string, string>> fields =
        [
            new("__RequestVerificationToken", token), new("Name", name), new("Website", OfferSource.BoardKind), new("Filter", Filter),
            new("Enabled", "true"), new("Address", address),
        ];
        if (pending is not null)
        {
            fields.Add(new("PendingSetup", pending));
        }

        return fields;
    }

    private static async Task<string> EditorTokenAsync(TestBrowser browser)
    {
        using var response = await browser.GetAsync("/sources");
        var field = AntiforgeryField().Match(EditorForm(await response.Content.ReadAsStringAsync()));
        Assert.True(field.Success, "No antiforgery field in the editor form.");
        return WebUtility.HtmlDecode(field.Groups["value"].Value);
    }

    private static string EditorForm(string page) =>
        Assert.Single(Forms().Matches(page), m => m.Groups["action"].Value == "/sources").Groups["body"].Value;

    private static string Hidden(string form, string name)
    {
        var field = Regex.Match(form, $"<input type=\"hidden\" name=\"{name}\" value=\"(?<value>[^\"]*)\"");
        Assert.True(field.Success, $"No hidden {name} field in the form.");
        return WebUtility.HtmlDecode(field.Groups["value"].Value);
    }

    private static string SourceRow(string page, string name) =>
        Assert.Single(SourceRows().Matches(page), m => m.Value.Contains($">{name}</h3>", StringComparison.Ordinal)).Value;

    private static string PayloadString(string payload, string property)
    {
        using var document = JsonDocument.Parse(payload);
        return Assert.IsType<string>(document.RootElement.GetProperty(property).GetString());
    }

    private static async Task<IReadOnlyList<OfferSource>> SourcesAsync(string database)
    {
        await using var context = PostgresContainerFixture.NewContext(database);
        return await new OfferSourceStore(context).ListAsync(CancellationToken.None);
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "JobRadar.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("JobRadar.slnx not found above the test output directory");
    }

    [GeneratedRegex("<form[^>]*action=\"(?<action>[^\"]+)\"[^>]*>(?<body>.*?)</form>", RegexOptions.Singleline)]
    private static partial Regex Forms();

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<value>[^\"]+)\"")]
    private static partial Regex AntiforgeryField();

    [GeneratedRegex("<li class=\"source[ \"].*?</li>\\s*(?=<li class=\"source|</ul>\\s*</section>)", RegexOptions.Singleline)]
    private static partial Regex SourceRows();

    [GeneratedRegex("<span class=\"mark-name\">(?<name>[^<]+)</span><span class=\"mark-state\">(?:<svg.*?</svg>)?(?<state>[^<]+)</span>")]
    private static partial Regex FieldMarkPattern();

    [GeneratedRegex("\"url\":\"(?<url>[^\"]+)\"")]
    private static partial Regex PayloadUrl();

    /// <summary>A fake clock one minute before the 06:00 UTC run; <see cref="Ready"/> completes when the scheduler waits for it.</summary>
    private sealed class ScheduleClock : FakeTimeProvider
    {
        public ScheduleClock() : base(new DateTimeOffset(2027, 6, 1, 5, 59, 0, TimeSpan.Zero)) { }

        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == TimeSpan.FromMinutes(1) && period == Timeout.InfiniteTimeSpan)
            {
                Ready.TrySetResult();
            }

            return timer;
        }
    }
}
