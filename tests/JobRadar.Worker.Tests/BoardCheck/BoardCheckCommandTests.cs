using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Database;
using JobRadar.Core.Ingestion;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace JobRadar.Worker.Tests.BoardCheck;

/// <summary>
/// The worker's <c>board-check</c> command (#416) over a fake <see cref="IBoardSetupService"/> and made-up data files on
/// example.test hosts. It redirects the process-wide console, so the class runs in the non-parallel console collection.
/// </summary>
[Collection(ConsoleCaptureGroup.Name)]
public sealed class BoardCheckCommandTests(PostgresContainerFixture postgres) : IClassFixture<PostgresContainerFixture>, IDisposable
{
    private const string A = "https://a.example.test/jobs";
    private const string B = "https://b.example.test/jobs";
    private const string C = "https://c.example.test/jobs";
    private const string D = "https://d.example.test/jobs";

    private readonly string _root = Directory.CreateTempSubdirectory("board-check-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task EveryAddressGetsOneRowInFileOrderWithItsOutcomeCountsAndOkAndTheRunExitsZero()
    {
        var file = DataFile(
            Entry(A, ["plan:JsonApi"]),
            Entry(B, ["blocked"]),
            Entry(C, ["plan:HtmlListing"], warnings: ["robots_disallows_listing"]));
        var fake = new FakeBoardSetup()
            .On(A, Plan(ReadMethod.JsonApi, firstPage: 12, OfferPagesStatus.Working, calls: 4, usd: 0.0123m))
            .On(B, BoardSetupOutcome.Refuse("blocked") with { Calls = 1, SpentUsd = 0.001m })
            .On(C, Plan(ReadMethod.HtmlListing, firstPage: 7, OfferPagesStatus.NotWorking, calls: 3, usd: 0.002m, warnings: ["robots_disallows_listing"]));

        var run = await RunAsync(fake, "--file", file);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("address\toutcome\twarnings\tfirst_page_offers\toffer_text\tcalls\tusd\tresult", run.Lines[0]);
        Assert.Equal($"{A}\tplan:JsonApi\t-\t12\tyes\t4\t0.0123\tok", run.Lines[1]);
        Assert.Equal($"{B}\tblocked\t-\t-\t-\t1\t0.0010\tok", run.Lines[2]);
        Assert.Equal($"{C}\tplan:HtmlListing\trobots_disallows_listing\t7\tno\t3\t0.0020\tok", run.Lines[3]);
        Assert.StartsWith("total\tboards=3\tcalls=8\tusd=0.0153\tmismatches=0\tnot_reached=0", run.Lines[4], StringComparison.Ordinal);
        Assert.Equal(5, run.Lines.Count);
        Assert.Equal([A, B, C], fake.Addresses);
    }

    [Fact]
    public async Task AnOutcomeOutsideTheAcceptedOnesIsMarkedMismatchAndTheRunExitsOne()
    {
        var file = DataFile(Entry(A, ["plan:JsonApi"]), Entry(B, ["blocked"]), Entry(C, ["plan:HtmlListing"]));
        var fake = new FakeBoardSetup()
            .On(A, Plan(ReadMethod.JsonApi, 12, OfferPagesStatus.Working, 4, 0.01m))
            .On(B, BoardSetupOutcome.Refuse("sign_in_required") with { Calls = 1, SpentUsd = 0.001m })
            .On(C, Plan(ReadMethod.HtmlListing, 3, OfferPagesStatus.NotUsed, 2, 0.01m));

        var run = await RunAsync(fake, "--file", file);

        Assert.Equal(1, run.ExitCode);
        Assert.EndsWith("\tok", run.Lines[1], StringComparison.Ordinal);
        Assert.StartsWith($"{B}\tsign_in_required\t", run.Lines[2], StringComparison.Ordinal);
        Assert.EndsWith("\tMISMATCH", run.Lines[2], StringComparison.Ordinal);
        Assert.EndsWith("\tok", run.Lines[3], StringComparison.Ordinal);
        Assert.Equal([A, B, C], fake.Addresses);
    }

    [Fact]
    public async Task GivenWarningsMustEqualTheRowsWarningsWhileLeftOutWarningsAreNotComparedAndPlanAcceptsAnyMethod()
    {
        var file = DataFile(Entry(A, ["plan:Feed"], warnings: []), Entry(B, ["plan"]));
        var fake = new FakeBoardSetup()
            .On(A, Plan(ReadMethod.Feed, 5, OfferPagesStatus.NotUsed, 2, 0.01m, warnings: ["robots_disallows_detail"]))
            .On(B, Plan(ReadMethod.JsonApi, 5, OfferPagesStatus.NotUsed, 2, 0.01m, warnings: ["robots_disallows_listing"]));

        var run = await RunAsync(fake, "--file", file);

        Assert.Equal(1, run.ExitCode);
        Assert.Equal($"{A}\tplan:Feed\trobots_disallows_detail\t5\t-\t2\t0.0100\tMISMATCH", run.Lines[1]);
        Assert.Equal($"{B}\tplan:JsonApi\trobots_disallows_listing\t5\t-\t2\t0.0100\tok", run.Lines[2]);
    }

    [Fact]
    public async Task OnceTheRunCapIsReachedNoFurtherBoardIsSetUpAndTheRestAreNamedAsNotReached()
    {
        var file = DataFile(Entry(A, ["plan"]), Entry(B, ["plan"]), Entry(C, ["plan"]), Entry(D, ["plan"]));
        var fake = new FakeBoardSetup { Default = Plan(ReadMethod.JsonApi, 5, OfferPagesStatus.Working, 2, 0.03m) };

        var run = await RunAsync(fake, "--file", file, "--max-usd", "0.05");

        Assert.Equal(1, run.ExitCode);
        Assert.Equal([A, B], fake.Addresses);
        Assert.EndsWith("\tok", run.Lines[1], StringComparison.Ordinal);
        Assert.EndsWith("\tok", run.Lines[2], StringComparison.Ordinal);
        Assert.Equal(["not_reached\t" + C, "not_reached\t" + D], run.Lines.Where(l => l.StartsWith("not_reached\t", StringComparison.Ordinal)));
        Assert.DoesNotContain(run.Lines, l => l.StartsWith(C + "\t", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithoutMaxUsdTheDefaultCapOfOneUsdApplies()
    {
        var file = DataFile(Entry(A, ["plan"]), Entry(B, ["plan"]), Entry(C, ["plan"]), Entry(D, ["plan"]));
        var fake = new FakeBoardSetup { Default = Plan(ReadMethod.JsonApi, 5, OfferPagesStatus.Working, 2, 0.4m) };

        var run = await RunAsync(fake, "--file", file);

        Assert.Equal(1, run.ExitCode);
        Assert.Equal([A, B, C], fake.Addresses);
        Assert.Equal(["not_reached\t" + D], run.Lines.Where(l => l.StartsWith("not_reached\t", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ASetupThatThrowsGivesAnErrorRowWithTheTypeOnlyAndTheOtherBoardsAreStillChecked()
    {
        const string secretMessage = "exception-message-must-not-print";
        var file = DataFile(Entry(A, ["plan"]), Entry(B, ["plan"]), Entry(C, ["plan"]));
        var fake = new FakeBoardSetup { Default = Plan(ReadMethod.JsonApi, 5, OfferPagesStatus.Working, 2, 0.01m) }
            .Throws(B, new InvalidOperationException(secretMessage));

        var run = await RunAsync(fake, "--file", file);

        Assert.Equal(1, run.ExitCode);
        Assert.Equal($"{B}\terror:InvalidOperationException\t-\t-\t-\t-\t-\tMISMATCH", run.Lines[2]);
        Assert.EndsWith("\tok", run.Lines[3], StringComparison.Ordinal);
        Assert.Equal([A, B, C], fake.Addresses);
        Assert.DoesNotContain(secretMessage, run.StandardOutput + run.StandardError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("missing", null, "file_missing")]
    [InlineData("raw", "{ not json [", "file_invalid")]
    [InlineData("raw", """[{"address":"/jobs","accept":["plan"]}]""", "address_invalid")]
    [InlineData("raw", """[{"address":"ftp://a.example.test/jobs","accept":["plan"]}]""", "address_invalid")]
    [InlineData("raw", """[{"address":"https://a.example.test/jobs","accept":[]}]""", "accept_invalid")]
    [InlineData("max-usd", "abc", "max_usd_invalid")]
    [InlineData("max-usd", "0", "max_usd_invalid")]
    [InlineData("max-usd", "-1", "max_usd_invalid")]
    public async Task ABadDataFileOrMaxUsdIsRefusedWithOneFixedReasonAndExitTwoBeforeAnyBoardIsSetUp(string kind, string? value, string reason)
    {
        var fake = new FakeBoardSetup { Default = Plan(ReadMethod.JsonApi, 5, OfferPagesStatus.Working, 2, 0.01m) };
        string[] args = kind switch
        {
            "missing" => ["--file", Path.Combine(_root, "absent.json")],
            "raw" => ["--file", RawFile(value!)],
            _ => ["--file", DataFile(Entry(A, ["plan"])), "--max-usd", value!],
        };

        var run = await RunAsync(fake, args);

        Assert.Equal(2, run.ExitCode);
        Assert.Equal(["refused=" + reason], run.Lines);
        Assert.Empty(fake.Addresses);
        if (value is not null)
        {
            Assert.DoesNotContain(value, run.StandardOutput + run.StandardError, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task WithoutFileTheDefaultPathIsBoardCheckBoardsJsonUnderTheBaseDirectory()
    {
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "BoardCheck", "boards.json"), Path.Combine(AppContext.BaseDirectory, Worker.BoardCheck.BoardCheckCommand.DefaultFile));
        var fake = new FakeBoardSetup { Default = BoardSetupOutcome.Refuse("blocked") };

        var run = await RunAsync(fake);

        // The worker's BoardCheck/boards.json (#417) is copied to this output too; the fake answers every one of its boards.
        Assert.Equal(18, fake.Addresses.Count);
        Assert.Equal("address\toutcome\twarnings\tfirst_page_offers\toffer_text\tcalls\tusd\tresult", run.Lines[0]);
        Assert.Equal(1, run.ExitCode);
    }

    [Fact]
    public async Task TheOutputHoldsNeitherTheApiKeyNorAnySampleTitleUrlOrFieldData()
    {
        var key = SyntheticLlmKey.Create("board-check");
        var canary = "CANARY-" + Guid.NewGuid().ToString("N");
        using var llm = AmbientLlmEnvironment.WithKey(key);
        var file = DataFile(Entry(A, ["plan"]));
        var read = new BoardTestReadResult(
            BoardTestReadStatus.Read,
            VerifiedPlan(ReadMethod.HtmlListing),
            [new BoardTestSample(canary + " title", $"https://a.example.test/{canary}")],
            [],
            [],
            [],
            0m)
        {
            FieldChecks = [BoardFieldCheck.NotChecked(true, canary, canary)],
            OfferPages = OfferPagesStatus.Working,
            FirstPageOffers = 1,
        };
        var fake = new FakeBoardSetup().On(A, new BoardSetupOutcome(null, [], read) { Calls = 1, SpentUsd = 0.001m });

        var run = await RunAsync(fake, "--file", file);

        Assert.Equal(0, run.ExitCode);
        var all = run.StandardOutput + run.StandardError;
        Assert.DoesNotContain(key, all, StringComparison.Ordinal);
        Assert.DoesNotContain(canary, all, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ABlankStepModelStopsTheRunWithOneLineNamingEachMissingSettingBeforeAnyBoardIsSetUp(bool boardSetupBlank, bool extractionBlank)
    {
        var file = DataFile(Entry(A, ["plan"]), Entry(B, ["plan"]));
        var fake = new FakeBoardSetup { Default = Plan(ReadMethod.JsonApi, 5, OfferPagesStatus.Working, 2, 0.01m) };

        var run = await RunAsync(fake, ["--file", file], builder =>
        {
            if (boardSetupBlank)
            {
                builder.Configuration["Llm:Steps:BoardSetup:Model"] = "";
            }

            if (extractionBlank)
            {
                builder.Configuration["Llm:Steps:Extraction:Model"] = " ";
            }
        });

        var expected = new List<string>();
        if (boardSetupBlank)
        {
            expected.Add("refused=model_not_configured\tsetting=" + LlmOptions.StepModelSetting(LlmSteps.BoardSetup));
        }

        if (extractionBlank)
        {
            expected.Add("refused=model_not_configured\tsetting=" + LlmOptions.StepModelSetting(LlmSteps.Extraction));
        }

        Assert.Equal(2, run.ExitCode);
        Assert.Equal(expected, run.Lines);
        Assert.Empty(fake.Addresses);
    }

    [Fact]
    public async Task ABlankBoardSetupModelNamesTheSettingWithNamesOnlyAndThatSettingIsLlmStepsBoardSetupModel()
    {
        Assert.Equal("Llm:Steps:BoardSetup:Model", LlmOptions.StepModelSetting(LlmSteps.BoardSetup));
        var key = SyntheticLlmKey.Create("board-check-model");
        var canary = "CANARY-" + Guid.NewGuid().ToString("N");
        using var llm = AmbientLlmEnvironment.WithKey(key);
        var file = DataFile(Entry(A, ["plan"]));
        var fake = new FakeBoardSetup { Default = Plan(ReadMethod.JsonApi, 5, OfferPagesStatus.Working, 2, 0.01m) };

        var run = await RunAsync(fake, ["--file", file], builder =>
        {
            builder.Configuration["Llm:Steps:BoardSetup:Model"] = "";
            builder.Configuration["Llm:Steps:Extraction:Model"] = canary;
        });

        Assert.Equal(2, run.ExitCode);
        Assert.Equal(["refused=model_not_configured\tsetting=Llm:Steps:BoardSetup:Model"], run.Lines);
        Assert.Empty(fake.Addresses);
        var all = run.StandardOutput + run.StandardError;
        Assert.DoesNotContain(key, all, StringComparison.Ordinal);
        Assert.DoesNotContain(canary, all, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMissingDataFileIsStillRefusedAsFileMissingWhenTheBoardSetupModelIsBlank()
    {
        var fake = new FakeBoardSetup { Default = Plan(ReadMethod.JsonApi, 5, OfferPagesStatus.Working, 2, 0.01m) };

        var run = await RunAsync(fake, ["--file", Path.Combine(_root, "absent.json")], builder =>
            builder.Configuration["Llm:Steps:BoardSetup:Model"] = "");

        Assert.Equal(2, run.ExitCode);
        Assert.Equal(["refused=file_missing"], run.Lines);
        Assert.Empty(fake.Addresses);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunWritesNoOfferSourceRowAndItsHostHasNoDatabaseServices()
    {
        var db = await postgres.CreateMigratedDatabaseAsync();
        var file = DataFile(Entry(A, ["plan"]), Entry(B, ["blocked"]));
        var fake = new FakeBoardSetup()
            .On(A, Plan(ReadMethod.JsonApi, 5, OfferPagesStatus.Working, 2, 0.01m))
            .On(B, BoardSetupOutcome.Refuse("blocked"));
        IServiceCollection? services = null;

        var run = await RunAsync(fake, ["--file", file], builder =>
        {
            builder.Configuration["ConnectionStrings:JobRadar"] = db;
            services = builder.Services;
        });

        Assert.Equal(0, run.ExitCode);
        Assert.NotNull(services);
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(OfferDbContext) || d.ServiceType == typeof(IDbConnectionFactory));
        await using var context = PostgresContainerFixture.NewContext(db);
        Assert.Equal(0, await context.OfferSources.CountAsync());
    }

    // ---- arrangement ---------------------------------------------------------------------------------------------------

    private sealed record Run(int ExitCode, string StandardOutput, string StandardError)
    {
        public List<string> Lines => StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToList();
    }

    private static Task<Run> RunAsync(FakeBoardSetup fake, params string[] args) => RunAsync(fake, args, null);

    private static async Task<Run> RunAsync(FakeBoardSetup fake, string[] args, Action<Microsoft.Extensions.Hosting.HostApplicationBuilder>? more)
    {
        using var console = new CapturedConsole();
        var exitCode = await WorkerHost.RunAsync(["board-check", .. args], builder =>
        {
            // Made-up models, so the run gets past the model check; a test's own settings in `more` win.
            builder.Configuration["Llm:Steps:BoardSetup:Model"] = "example/board-setup-model";
            builder.Configuration["Llm:Steps:Extraction:Model"] = "example/extraction-model";
            more?.Invoke(builder);
            builder.Services.AddSingleton<IBoardSetupService>(fake);
        });
        return new Run(exitCode, console.StandardOutput, console.StandardError);
    }

    private static JsonObject Entry(string address, string[] accept, string[]? warnings = null)
    {
        var entry = new JsonObject
        {
            ["address"] = address,
            ["accept"] = new JsonArray(accept.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()),
        };
        if (warnings is not null)
        {
            entry["warnings"] = new JsonArray(warnings.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray());
        }

        return entry;
    }

    private string DataFile(params JsonObject[] entries) => RawFile(new JsonArray(entries).ToJsonString());

    private string RawFile(string content)
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, content);
        return path;
    }

    private static ReadPlan VerifiedPlan(ReadMethod method) => method switch
    {
        ReadMethod.HtmlListing => new ReadPlan(method, "a.example.test", "https://a.example.test/offers?p={page}", new ReadPaging(1, 1, 5), null, [], null,
            new ListingSelectors("li.offer", "a", "h2", "p", null)),
        ReadMethod.Feed => new ReadPlan(method, "a.example.test", "https://a.example.test/feed.xml", new ReadPaging(1, 1, 1), null, [], null),
        _ => new ReadPlan(method, "a.example.test", "https://a.example.test/api?page={page}", new ReadPaging(1, 1, 5),
            new ItemLocators("$.items", "$.id", "$.url", "$.title", "$.content"), [], null),
    };

    private static BoardSetupOutcome Plan(
        ReadMethod method, int firstPage, OfferPagesStatus offerPages, int calls, decimal usd, string[]? warnings = null) =>
        new(null, (warnings ?? []).Select(w => new BoardSetupWarning(w)).ToList(), new BoardTestReadResult(
            BoardTestReadStatus.Read,
            VerifiedPlan(method),
            [new BoardTestSample("Platform Engineer", "https://a.example.test/jobs/1")],
            [],
            [],
            [],
            0m)
        {
            OfferPages = offerPages,
            FirstPageOffers = firstPage,
        })
        {
            Calls = calls,
            SpentUsd = usd,
        };

    /// <summary>Answers by address; records every address it was asked to set up, in order.</summary>
    private sealed class FakeBoardSetup : IBoardSetupService
    {
        private readonly Dictionary<string, Func<BoardSetupOutcome>> _answers = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<string> _addresses = new();

        public BoardSetupOutcome? Default { get; init; }

        public IReadOnlyList<string> Addresses => [.. _addresses];

        public FakeBoardSetup On(string address, BoardSetupOutcome outcome)
        {
            _answers[address] = () => outcome;
            return this;
        }

        public FakeBoardSetup Throws(string address, Exception exception)
        {
            _answers[address] = () => throw exception;
            return this;
        }

        public Task<BoardSetupOutcome> SetUpAsync(Uri address, SourceCriteria criteria, CancellationToken cancellationToken)
        {
            Assert.Empty(criteria.Criteria);
            _addresses.Enqueue(address.AbsoluteUri);
            return Task.FromResult(_answers.TryGetValue(address.AbsoluteUri, out var answer) ? answer()
                : Default ?? throw new InvalidOperationException("No answer for this address."));
        }
    }
}
