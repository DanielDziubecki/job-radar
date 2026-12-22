using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using JobRadar.Api.Tests.Support;
using JobRadar.Core.Market;
using JobRadar.Worker.MarketEval;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JobRadar.Worker.Tests.MarketEval;

/// <summary>
/// The worker's <c>eval-market</c> command (#131) over the 3 synthetic questions of docs/MARKET_EVAL.md and a fake
/// <see cref="IMarketQuestionService"/>: scores, thresholds, refusals and the content-free report. No database. It
/// writes its score lines to the process-wide console, so the class runs in the non-parallel console collection.
/// </summary>
[Collection(ConsoleCaptureGroup.Name)]
public sealed class EvalMarketCommandTests : IDisposable
{
    // The 3 made-up questions of docs/MARKET_EVAL.md; the set file is written to a temp path at run time, never committed.
    private const string SourcesQuestion = "Which synthetic offers mention C# and AI together in Warsaw?";
    private const string AggregateQuestion = "How many synthetic offers mention C#?";
    private const string NotEnoughDataQuestion = "What is the median hourly rate of synthetic Rust offers in Krakow?";
    private const string ExpectedUrlOne = "https://offers.example.test/synthetic-offer-1";
    private const string ExpectedUrlTwo = "https://offers.example.test/synthetic-offer-2";
    private const string UnexpectedUrl = "https://offers.example.test/unexpected-offer";

    // Exactly one line per question plus one overall line, each with its full scores (review: no dropped or
    // duplicated lines, no missing metrics).
    private static readonly string[] PerfectRunLines =
    [
        "question id=q-sources kind=sources recall=1 precision=1 citation_share=1",
        "question id=q-aggregate kind=aggregate numeric_match=1 citation_share=1",
        "question id=q-not-enough-data kind=not_enough_data not_enough_data_accuracy=1",
        "overall recall=1 precision=1 numeric_match=1 not_enough_data_accuracy=1 citation_share=1 passed=true",
    ];

    private readonly string _root = Directory.CreateTempSubdirectory("jobradar-eval-market-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // ---- AC1: a perfect run passes every threshold ----------------------------------------------------------------

    [Fact]
    public async Task PerfectAnswersExitZeroPrintOneLinePerQuestionAndWriteAnAllOnesReport()
    {
        var setPath = NewSet(SyntheticSetJson());
        var reportPath = OutFile();
        var fake = new FakeMarketQuestionService(PerfectAnswer);

        var run = await RunAsync(setPath, reportPath, fake);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(3, fake.Calls);
        Assert.Equal(PerfectRunLines, run.Lines);

        using var report = JsonDocument.Parse(File.ReadAllText(reportPath));
        var root = report.RootElement;
        var questions = root.GetProperty("questions").EnumerateArray().ToList();
        Assert.Equal(3, questions.Count);
        Assert.Equal(["q-sources", "q-aggregate", "q-not-enough-data"], questions.Select(q => q.GetProperty("id").GetString()));
        Assert.Equal(["sources", "aggregate", "not_enough_data"], questions.Select(q => q.GetProperty("kind").GetString()));
        AssertScores(Question(report, "q-sources"), ("recall", 1d), ("precision", 1d), ("citation_share", 1d));
        AssertScores(Question(report, "q-aggregate"), ("numeric_match", 1d), ("citation_share", 1d));
        AssertScores(Question(report, "q-not-enough-data"), ("not_enough_data_accuracy", 1d));
        var overall = root.GetProperty("overall");
        Assert.Equal(1d, overall.GetProperty("recall").GetDouble());
        Assert.Equal(1d, overall.GetProperty("precision").GetDouble());
        Assert.Equal(1d, overall.GetProperty("numeric_match").GetDouble());
        Assert.Equal(1d, overall.GetProperty("not_enough_data_accuracy").GetDouble());
        Assert.Equal(1d, overall.GetProperty("citation_share").GetDouble());
        Assert.True(overall.GetProperty("passed").GetBoolean());
        AssertContentFree(run, reportPath);
    }

    // ---- AC2: a wrong citation lowers precision ---------------------------------------------------------------------

    [Fact]
    public async Task AWrongCitationHalvesPrecisionAndExitsTwoOnThePrecisionThresholdAlone()
    {
        var setPath = NewSet(SyntheticSetJson());
        var reportPath = OutFile();
        var fake = new FakeMarketQuestionService(question => question == SourcesQuestion
            ? new MarketAnswer(
                MarketAnswerStatus.Answered,
                "Two synthetic offers match the question.",
                [new MarketCitation(ExpectedUrlOne, "Synthetic offer one"), new MarketCitation(UnexpectedUrl, "Unexpected synthetic offer")],
                [])
            : PerfectAnswer(question));

        // MinRecall lowered so the exit code proves precision alone can fail the run (spec critique).
        var run = await RunAsync(setPath, reportPath, fake, new Dictionary<string, string?> { ["MarketEval:Thresholds:MinRecall"] = "0.5" });

        Assert.Equal(2, run.ExitCode);
        using var report = JsonDocument.Parse(File.ReadAllText(reportPath));
        var sources = Question(report, "q-sources");
        Assert.Equal(0.5d, sources.GetProperty("scores").GetProperty("recall").GetDouble());
        Assert.Equal(0.5d, sources.GetProperty("scores").GetProperty("precision").GetDouble());
        var overall = report.RootElement.GetProperty("overall");
        Assert.Equal(0.5d, overall.GetProperty("precision").GetDouble());
        Assert.False(overall.GetProperty("passed").GetBoolean());
        AssertContentFree(run, reportPath, "Unexpected synthetic offer");
    }

    // ---- AC3: a missing citation lowers recall -----------------------------------------------------------------------

    [Fact]
    public async Task AMissingCitationHalvesRecallAndExitsTwo()
    {
        var setPath = NewSet(SyntheticSetJson());
        var reportPath = OutFile();
        var fake = new FakeMarketQuestionService(question => question == SourcesQuestion
            ? new MarketAnswer(
                MarketAnswerStatus.Answered,
                "One synthetic offer matches the question.",
                [new MarketCitation(ExpectedUrlOne, "Synthetic offer one")],
                [])
            : PerfectAnswer(question));

        var run = await RunAsync(setPath, reportPath, fake);

        Assert.Equal(2, run.ExitCode);
        using var report = JsonDocument.Parse(File.ReadAllText(reportPath));
        var sources = Question(report, "q-sources");
        Assert.Equal(0.5d, sources.GetProperty("scores").GetProperty("recall").GetDouble());
        Assert.Equal(1d, sources.GetProperty("scores").GetProperty("precision").GetDouble());
        Assert.False(report.RootElement.GetProperty("overall").GetProperty("passed").GetBoolean());
        AssertContentFree(run, reportPath, "One synthetic offer matches the question.");
    }

    // ---- AC4: a number outside the tolerance fails --------------------------------------------------------------------

    [Fact]
    public async Task ANumberOutsideTheToleranceScoresZeroOnNumericMatchAndExitsTwo()
    {
        var setPath = NewSet(SyntheticSetJson());
        var reportPath = OutFile();
        var fake = new FakeMarketQuestionService(question => question == AggregateQuestion
            ? new MarketAnswer(
                MarketAnswerStatus.Answered,
                "Three synthetic offers mention C#.",
                [],
                [new MarketSqlResult("Synthetic count", ["offer_count"], [["3"]])])
            : PerfectAnswer(question));

        var run = await RunAsync(setPath, reportPath, fake);

        Assert.Equal(2, run.ExitCode);
        using var report = JsonDocument.Parse(File.ReadAllText(reportPath));
        var aggregate = Question(report, "q-aggregate");
        Assert.Equal(0d, aggregate.GetProperty("scores").GetProperty("numeric_match").GetDouble());
        Assert.Equal(0d, report.RootElement.GetProperty("overall").GetProperty("numeric_match").GetDouble());
        AssertContentFree(run, reportPath, "Three synthetic offers mention C#.");
    }

    // ---- AC5: NotEnoughData on both sides ------------------------------------------------------------------------------

    [Fact]
    public async Task ACitedAnswerToANotEnoughDataQuestionScoresZeroOnAccuracyAndExitsTwo()
    {
        var setPath = NewSet(SyntheticSetJson());
        var reportPath = OutFile();
        var fake = new FakeMarketQuestionService(question => question == NotEnoughDataQuestion
            ? new MarketAnswer(
                MarketAnswerStatus.Answered,
                "A synthetic answer that should not exist.",
                [new MarketCitation(ExpectedUrlOne, "Synthetic offer one")],
                [])
            : PerfectAnswer(question));

        var run = await RunAsync(setPath, reportPath, fake);

        Assert.Equal(2, run.ExitCode);
        using var report = JsonDocument.Parse(File.ReadAllText(reportPath));
        var ned = Question(report, "q-not-enough-data");
        Assert.Equal(0d, ned.GetProperty("scores").GetProperty("not_enough_data_accuracy").GetDouble());
        Assert.Equal(0d, report.RootElement.GetProperty("overall").GetProperty("not_enough_data_accuracy").GetDouble());
        AssertContentFree(run, reportPath, "A synthetic answer that should not exist.");
    }

    [Fact]
    public async Task ANotEnoughDataAnswerToASourcesQuestionScoresZeroOnRecallAndPrecisionAndExitsTwo()
    {
        var setPath = NewSet(SyntheticSetJson());
        var reportPath = OutFile();
        var fake = new FakeMarketQuestionService(question => question == SourcesQuestion
            ? new MarketAnswer(MarketAnswerStatus.NotEnoughData, "The synthetic archive holds too little.", [], [])
            : PerfectAnswer(question));

        var run = await RunAsync(setPath, reportPath, fake);

        Assert.Equal(2, run.ExitCode);
        using var report = JsonDocument.Parse(File.ReadAllText(reportPath));
        var sources = Question(report, "q-sources");
        Assert.Equal(0d, sources.GetProperty("scores").GetProperty("recall").GetDouble());
        Assert.Equal(0d, sources.GetProperty("scores").GetProperty("precision").GetDouble());
        AssertContentFree(run, reportPath, "The synthetic archive holds too little.");
    }

    // ---- AC6 (rewritten by Daniel's /answer): citation share is per answer ----------------------------------------------

    [Fact]
    public async Task AnUncitedAnswerLowersCitationShareAndExitsTwoOnTheCitationShareThresholdAlone()
    {
        var setPath = NewSet(SyntheticSetJson());
        var reportPath = OutFile();
        // The not-enough-data question gets an answered but uncited answer: an uncited answer counts as uncited.
        var fake = new FakeMarketQuestionService(question => question == NotEnoughDataQuestion
            ? new MarketAnswer(MarketAnswerStatus.Answered, "An uncited synthetic answer.", [], [])
            : PerfectAnswer(question));

        // MinNotEnoughDataAccuracy lowered so the exit code proves citation share alone can fail the run.
        var run = await RunAsync(setPath, reportPath, fake, new Dictionary<string, string?> { ["MarketEval:Thresholds:MinNotEnoughDataAccuracy"] = "0" });

        Assert.Equal(2, run.ExitCode);
        using var report = JsonDocument.Parse(File.ReadAllText(reportPath));
        var ned = Question(report, "q-not-enough-data");
        Assert.Equal(0d, ned.GetProperty("scores").GetProperty("citation_share").GetDouble());
        var overall = report.RootElement.GetProperty("overall");
        Assert.Equal(2d / 3d, overall.GetProperty("citation_share").GetDouble(), 6);
        Assert.Equal(1d, overall.GetProperty("recall").GetDouble());
        Assert.Equal(1d, overall.GetProperty("precision").GetDouble());
        Assert.Equal(1d, overall.GetProperty("numeric_match").GetDouble());
        Assert.False(overall.GetProperty("passed").GetBoolean());
        AssertContentFree(run, reportPath, "An uncited synthetic answer.");
    }

    // ---- AC9: the report and stdout stay content-free on every run -----------------------------------------------------

    [Fact]
    public async Task NeitherStdoutNorTheReportHoldsQuestionTextUrlsOrAnswerText()
    {
        var setPath = NewSet(SyntheticSetJson());
        var reportPath = OutFile();
        var fake = new FakeMarketQuestionService(PerfectAnswer);

        var run = await RunAsync(setPath, reportPath, fake);

        Assert.Equal(0, run.ExitCode);
        // The same assertions run inside every AC1–AC6 test above, including the wrong-citation run where the
        // fake cites UnexpectedUrl; this test keeps the perfect-run case explicit for AC9.
        AssertContentFree(run, reportPath);
    }

    // ---- a throwing service: the question scores 0 and the run goes on ---------------------------------------------------

    [Fact]
    public async Task AThrowingQuestionScoresZeroRecordsTheExceptionTypeAndTheRunGoesOn()
    {
        var setPath = NewSet(SyntheticSetJson());
        var reportPath = OutFile();
        var fake = new FakeMarketQuestionService(question => question == AggregateQuestion
            ? throw new InvalidOperationException("a synthetic failure with private content")
            : PerfectAnswer(question));

        var run = await RunAsync(setPath, reportPath, fake);

        Assert.Equal(2, run.ExitCode);
        Assert.Equal(3, fake.Calls);
        using var report = JsonDocument.Parse(File.ReadAllText(reportPath));
        Assert.Equal(3, report.RootElement.GetProperty("questions").GetArrayLength());
        var aggregate = Question(report, "q-aggregate");
        Assert.Equal(0d, aggregate.GetProperty("scores").GetProperty("numeric_match").GetDouble());
        Assert.Equal("InvalidOperationException", aggregate.GetProperty("error").GetString());
        Assert.DoesNotContain("a synthetic failure with private content", File.ReadAllText(reportPath), StringComparison.Ordinal);
        Assert.All(run.Logs, entry => Assert.DoesNotContain("a synthetic failure with private content", string.Join('\n', entry.AllText()), StringComparison.Ordinal));
    }

    // ---- the report must never overwrite the private set file (review blocker) -------------------------------------------
    // Any existing destination is refused before the service is called; these are the aliases of the set file itself.

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReportPathThatResolvesToTheSetFileExitsOneWithoutOverwritingTheSet(bool indirectPath)
    {
        var setPath = NewSet(SyntheticSetJson());
        var originalBytes = File.ReadAllBytes(setPath);
        var reportPath = indirectPath ? Path.Combine(_root, ".", Path.GetFileName(setPath)) : setPath;
        var fake = new FakeMarketQuestionService(PerfectAnswer);

        var run = await RunAsync(setPath, reportPath, fake);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains(run.Logs, entry => entry.Message.Contains("report_path_exists", StringComparison.Ordinal));
        Assert.Equal(0, fake.Calls);
        Assert.Equal(originalBytes, File.ReadAllBytes(setPath));
    }

    [Fact]
    public async Task AReportPathThatIsASymbolicLinkToTheSetFileExitsOneWithoutOverwritingTheSet()
    {
        var setPath = NewSet(SyntheticSetJson());
        var originalBytes = File.ReadAllBytes(setPath);
        var reportPath = Path.Combine(_root, "report-symlink.json");
        File.CreateSymbolicLink(reportPath, setPath);
        var fake = new FakeMarketQuestionService(PerfectAnswer);

        var run = await RunAsync(setPath, reportPath, fake);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains(run.Logs, entry => entry.Message.Contains("report_path_exists", StringComparison.Ordinal));
        Assert.Equal(0, fake.Calls);
        Assert.Equal(originalBytes, File.ReadAllBytes(setPath));
        Assert.All(run.Logs, entry => Assert.DoesNotContain(setPath, string.Join('\n', entry.AllText()), StringComparison.Ordinal));
    }

    [Fact]
    public async Task AReportPathThatIsAHardLinkToTheSetFileExitsOneWithoutOverwritingTheSet()
    {
        var setPath = NewSet(SyntheticSetJson());
        var originalBytes = File.ReadAllBytes(setPath);
        var reportPath = Path.Combine(_root, "report-hardlink.json");
        CreateHardLink(setPath, reportPath);
        var fake = new FakeMarketQuestionService(PerfectAnswer);

        var run = await RunAsync(setPath, reportPath, fake);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains(run.Logs, entry => entry.Message.Contains("report_path_exists", StringComparison.Ordinal));
        Assert.Equal(0, fake.Calls);
        Assert.Equal(originalBytes, File.ReadAllBytes(setPath));
        Assert.All(run.Logs, entry => Assert.DoesNotContain(setPath, string.Join('\n', entry.AllText()), StringComparison.Ordinal));
    }

    // ---- the report write itself must never overwrite any file (review blocker) ------------------------------------

    [Fact]
    public async Task AnExistingReportDestinationExitsOneBeforeAnyServiceCallAndKeepsItsBytes()
    {
        var setPath = NewSet(SyntheticSetJson());
        var reportPath = OutFile();
        byte[] sentinel = "Synthetic answer-key bytes that must survive the run"u8.ToArray();
        File.WriteAllBytes(reportPath, sentinel);
        var fake = new FakeMarketQuestionService(PerfectAnswer);

        var run = await RunAsync(setPath, reportPath, fake);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains(run.Logs, entry => entry.Message.Contains("report_path_exists", StringComparison.Ordinal));
        Assert.Equal(0, fake.Calls);
        Assert.Equal(sentinel, File.ReadAllBytes(reportPath));
    }

    [Fact]
    public async Task AReportDestinationThatAppearsWhileScoringIsRefusedAndItsBytesStayUnchanged()
    {
        var setPath = NewSet(SyntheticSetJson());
        var reportPath = OutFile();
        byte[] sentinel = "Synthetic answer-key bytes that must survive the run"u8.ToArray();
        // The destination appears after the pre-run check, while the first question is being answered.
        var fake = new FakeMarketQuestionService(question =>
        {
            if (!File.Exists(reportPath))
            {
                File.WriteAllBytes(reportPath, sentinel);
            }

            return PerfectAnswer(question);
        });

        var run = await RunAsync(setPath, reportPath, fake);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains(run.Logs, entry => entry.Message.Contains("report_path_exists", StringComparison.Ordinal));
        Assert.Equal(sentinel, File.ReadAllBytes(reportPath));
    }

    [Fact]
    public async Task AReportPathThatIsADanglingSymbolicLinkExitsOneWithoutCreatingItsTarget()
    {
        var setPath = NewSet(SyntheticSetJson());
        var reportPath = Path.Combine(_root, "report-dangling-symlink.json");
        var targetPath = Path.Combine(_root, "no-such-target.json");
        File.CreateSymbolicLink(reportPath, targetPath);
        var fake = new FakeMarketQuestionService(PerfectAnswer);

        var run = await RunAsync(setPath, reportPath, fake);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains(run.Logs, entry => entry.Message.Contains("report_path_exists", StringComparison.Ordinal));
        Assert.Equal(0, fake.Calls);
        Assert.False(File.Exists(targetPath));
        Assert.NotNull(new FileInfo(reportPath).LinkTarget);
    }

    /// <summary>A hard link to <paramref name="target"/>: .NET has no cross-platform API, and CI and the worker run on Linux.</summary>
    private static void CreateHardLink(string target, string link)
    {
        var process = Process.Start(new ProcessStartInfo("ln", [target, link]) { RedirectStandardError = true })
            ?? throw new InvalidOperationException("ln did not start");
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException("ln failed: " + error);
        }
    }

    // ---- AC8: every expected source must be a usable URL (review minor) ----------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task ASourcesQuestionWithANullOrBlankExpectedSourceExitsOneWithReasonNoReportAndNoServiceCall(string? badSource)
    {
        var set = new JsonObject
        {
            ["questions"] = new JsonArray
            {
                new JsonObject
                {
                    ["id"] = "q-sources",
                    ["question"] = SourcesQuestion,
                    ["kind"] = "sources",
                    ["expected_sources"] = new JsonArray(ExpectedUrlOne, badSource is null ? null : JsonValue.Create(badSource)),
                },
            },
        };
        var setPath = NewSet(set.ToJsonString());
        var reportPath = OutFile();
        var fake = new FakeMarketQuestionService(PerfectAnswer);

        var run = await RunAsync(setPath, reportPath, fake);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains(run.Logs, entry => entry.Message.Contains("invalid_expected_source", StringComparison.Ordinal));
        Assert.False(File.Exists(reportPath));
        Assert.Equal(0, fake.Calls);
    }

    // ---- AC7: a blank or missing set path cannot run ---------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ABlankSetPathExitsOneWithReasonNoReportAndNoServiceCall(string? setPath)
    {
        var reportPath = OutFile();
        var fake = new FakeMarketQuestionService(PerfectAnswer);

        var run = await RunAsync(setPath, reportPath, fake);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains(run.Logs, entry => entry.Message.Contains("set_path_not_configured", StringComparison.Ordinal));
        Assert.False(File.Exists(reportPath));
        Assert.Equal(0, fake.Calls);
    }

    [Fact]
    public async Task AMissingSetFileExitsOneWithReasonNoReportAndNoServiceCall()
    {
        var reportPath = OutFile();
        var fake = new FakeMarketQuestionService(PerfectAnswer);

        var run = await RunAsync(Path.Combine(_root, "no-such-set.json"), reportPath, fake);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains(run.Logs, entry => entry.Message.Contains("set_file_not_found", StringComparison.Ordinal));
        Assert.False(File.Exists(reportPath));
        Assert.Equal(0, fake.Calls);
    }

    // ---- AC8: an invalid set file cannot run ------------------------------------------------------------------------

    [Fact]
    public async Task ASetFileThatIsNotValidJsonExitsOneWithReasonNoReportAndNoServiceCall()
    {
        var setPath = NewSet("{ this is not valid JSON");
        var reportPath = OutFile();
        var fake = new FakeMarketQuestionService(PerfectAnswer);

        var run = await RunAsync(setPath, reportPath, fake);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains(run.Logs, entry => entry.Message.Contains("invalid_json", StringComparison.Ordinal));
        Assert.False(File.Exists(reportPath));
        Assert.Equal(0, fake.Calls);
    }

    [Fact]
    public async Task ASourcesQuestionWithoutExpectedSourcesExitsOneWithReasonNoReportAndNoServiceCall()
    {
        var set = new JsonObject
        {
            ["questions"] = new JsonArray
            {
                new JsonObject
                {
                    ["id"] = "q-sources",
                    ["question"] = SourcesQuestion,
                    ["kind"] = "sources",
                },
            },
        };
        var setPath = NewSet(set.ToJsonString());
        var reportPath = OutFile();
        var fake = new FakeMarketQuestionService(PerfectAnswer);

        var run = await RunAsync(setPath, reportPath, fake);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains(run.Logs, entry => entry.Message.Contains("missing_expected_sources", StringComparison.Ordinal));
        Assert.False(File.Exists(reportPath));
        Assert.Equal(0, fake.Calls);
    }

    [Fact]
    public async Task AnAggregateExpectedNumberWithoutAValueExitsOneWithReasonNoReportAndNoServiceCall()
    {
        var set = new JsonObject
        {
            ["questions"] = new JsonArray
            {
                new JsonObject
                {
                    ["id"] = "q-aggregate",
                    ["question"] = AggregateQuestion,
                    ["kind"] = "aggregate",
                    ["expected_number"] = new JsonObject { ["tolerance"] = 1 },
                },
            },
        };
        var setPath = NewSet(set.ToJsonString());
        var reportPath = OutFile();
        var fake = new FakeMarketQuestionService(PerfectAnswer);

        var run = await RunAsync(setPath, reportPath, fake);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains(run.Logs, entry => entry.Message.Contains("missing_expected_number_value", StringComparison.Ordinal));
        Assert.False(File.Exists(reportPath));
        Assert.Equal(0, fake.Calls);
    }

    // ---- arrangement -------------------------------------------------------------------------------------------------

    // ---- #130 AC9: the eval-market host asks the real workflow ----------------------------------------------------

    [Fact]
    public async Task TheEvalMarketHostAsksEveryQuestionThroughTheRealWorkflowsModelSteps()
    {
        // An invalid classification stops the real workflow at its first step (NotEnoughData), before any database call.
        var classify = new ScriptedChatClient().Respond(_ => ScriptedAnswer.Reply("{}"));
        var reportPath = OutFile();
        var settings = TelemetryTestSettings.Isolated(new Dictionary<string, string?>
        {
            ["ConnectionStrings:JobRadar"] = "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused",
            ["MarketEval:SetPath"] = NewSet(SyntheticSetJson()),
            ["MarketEval:ReportPath"] = reportPath,
        });
        using var console = new CapturedConsole();

        var exitCode = await WorkerHost.RunAsync(["eval-market"], builder =>
        {
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Logging.ClearProviders();
            builder.Services.AddKeyedSingleton<Microsoft.Extensions.AI.IChatClient>(JobRadar.Core.Llm.LlmSteps.MarketClassify, classify);
        });

        Assert.Equal(EvalMarketCommand.BelowThreshold, exitCode);
        Assert.Equal(3, classify.Calls.Count);
        using var report = JsonDocument.Parse(File.ReadAllText(reportPath));
        Assert.All(report.RootElement.GetProperty("questions").EnumerateArray(), q => Assert.False(q.TryGetProperty("error", out _), "a question failed instead of reaching the workflow"));
    }

    // ---- #133 AC1, AC3: without the fake, the real MarketQuestionService answers ------------------------------------

    [Fact]
    public async Task WithoutAKeyTheRealServiceFailsEveryQuestionWithLlmNotConfiguredAndTheRunStaysContentFree()
    {
        using var environment = AmbientLlmEnvironment.WithoutKey();
        var reportPath = OutFile();
        var logs = new CollectingLoggerProvider();
        var settings = TelemetryTestSettings.Isolated(new Dictionary<string, string?>
        {
            // No server listens here: the classify step fails on the missing key before any database call.
            ["ConnectionStrings:JobRadar"] = "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused",
            ["MarketEval:SetPath"] = NewSet(SyntheticSetJson()),
            ["MarketEval:ReportPath"] = reportPath,
        });
        using var console = new CapturedConsole();

        var exitCode = await WorkerHost.RunAsync(["eval-market"], builder =>
        {
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Logging.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Information);
        });
        var run = new EvalRun(exitCode, console.StandardOutput, console.StandardError, logs.Entries);

        Assert.Equal(EvalMarketCommand.BelowThreshold, run.ExitCode);
        using var report = JsonDocument.Parse(File.ReadAllText(reportPath));
        var questions = report.RootElement.GetProperty("questions").EnumerateArray().ToList();
        Assert.Equal(3, questions.Count);
        Assert.All(questions, q => Assert.Equal("LlmNotConfiguredException", q.GetProperty("error").GetString()));
        Assert.All(questions, q => Assert.All(q.GetProperty("scores").EnumerateObject(), s => Assert.Equal(0d, s.Value.GetDouble())));
        AssertContentFree(run, reportPath, "LLM access is not configured", "Llm:ApiKey");
        AssertLogsHoldNoQuestionText(run, "LLM access is not configured", "Llm:ApiKey");
    }

    // ---- #133 AC4: the real registration without a connection string cannot run -----------------------------------

    [Fact]
    public async Task WithoutAConnectionStringTheRealRegistrationExitsOneWithTheExceptionTypeOnly()
    {
        using var environment = AmbientLlmEnvironment.WithoutKey();
        var reportPath = OutFile();
        var logs = new CollectingLoggerProvider();
        var settings = TelemetryTestSettings.Isolated(new Dictionary<string, string?>
        {
            ["ConnectionStrings:JobRadar"] = null,
            ["MarketEval:SetPath"] = NewSet(SyntheticSetJson()),
            ["MarketEval:ReportPath"] = reportPath,
        });
        using var console = new CapturedConsole();

        var exitCode = await WorkerHost.RunAsync(["eval-market"], builder =>
        {
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Logging.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Information);
        });
        var run = new EvalRun(exitCode, console.StandardOutput, console.StandardError, logs.Entries);

        Assert.Equal(EvalMarketCommand.Failed, run.ExitCode);
        Assert.False(File.Exists(reportPath));
        Assert.Equal(string.Empty, run.StandardOutput);
        Assert.Contains(run.Logs, entry => entry.Message.Contains("(InvalidOperationException)", StringComparison.Ordinal));
        AssertLogsHoldNoQuestionText(run, "ConnectionStrings");
    }

    /// <summary>No captured log entry (message, state or exception) holds question text or the given extra text.</summary>
    private static void AssertLogsHoldNoQuestionText(EvalRun run, params string[] extraText)
    {
        foreach (var text in new[] { SourcesQuestion, AggregateQuestion, NotEnoughDataQuestion }.Concat(extraText))
        {
            Assert.All(run.Logs, entry => Assert.DoesNotContain(text, string.Join('\n', entry.AllText()), StringComparison.Ordinal));
        }
    }

    private sealed record EvalRun(int ExitCode, string StandardOutput, string StandardError, IReadOnlyCollection<CapturedLogEntry> Logs)
    {
        public IReadOnlyList<string> Lines => StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToList();
    }

    private static async Task<EvalRun> RunAsync(string? setPath, string reportPath, FakeMarketQuestionService fake, Dictionary<string, string?>? overrides = null)
    {
        using var console = new CapturedConsole();
        var logs = new CollectingLoggerProvider();
        var settings = new Dictionary<string, string?>
        {
            ["MarketEval:SetPath"] = setPath,
            ["MarketEval:ReportPath"] = reportPath,
        };
        if (overrides is not null)
        {
            foreach (var (key, value) in overrides)
            {
                settings[key] = value;
            }
        }

        var exitCode = await WorkerHost.RunAsync(["eval-market"], builder =>
        {
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Services.AddSingleton<IMarketQuestionService>(fake);
            builder.Logging.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Information);
        });
        return new EvalRun(exitCode, console.StandardOutput, console.StandardError, logs.Entries);
    }

    private static JsonElement Question(JsonDocument report, string id) =>
        report.RootElement.GetProperty("questions").EnumerateArray().Single(q => q.GetProperty("id").GetString() == id);

    /// <summary>The question's scores are exactly the expected metrics and values: no missing or extra metric.</summary>
    private static void AssertScores(JsonElement question, params (string Name, double Value)[] expected)
    {
        var scores = question.GetProperty("scores");
        Assert.Equal(
            expected.Select(e => e.Name).OrderBy(n => n, StringComparer.Ordinal),
            scores.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
        foreach (var (name, value) in expected)
        {
            Assert.Equal(value, scores.GetProperty(name).GetDouble());
        }
    }

    /// <summary>
    /// AC9 on every run: neither stdout nor the report holds any question text, expected or cited URL (including the
    /// unexpected one), or answer, citation or SQL text. The common list covers the set and the perfect answers;
    /// each scenario adds its own distinct answer and citation text.
    /// </summary>
    private static void AssertContentFree(EvalRun run, string reportPath, params string[] scenarioText)
    {
        var reportText = File.ReadAllText(reportPath);
        string[] common =
        [
            SourcesQuestion, AggregateQuestion, NotEnoughDataQuestion,
            ExpectedUrlOne, ExpectedUrlTwo, UnexpectedUrl,
            "Two synthetic offers match the question.", "Two synthetic offers mention C#.", "The synthetic archive holds no Rust offers.",
            "Synthetic offer one", "Synthetic offer two", "Synthetic count", "offer_count",
        ];
        foreach (var text in common.Concat(scenarioText))
        {
            Assert.DoesNotContain(text, run.StandardOutput, StringComparison.Ordinal);
            Assert.DoesNotContain(text, reportText, StringComparison.Ordinal);
        }
    }

    /// <summary>The 3 synthetic questions of docs/MARKET_EVAL.md, as the set file the command reads.</summary>
    private static string SyntheticSetJson() => new JsonObject
    {
        ["questions"] = new JsonArray
        {
            new JsonObject
            {
                ["id"] = "q-sources",
                ["question"] = SourcesQuestion,
                ["kind"] = "sources",
                ["expected_sources"] = new JsonArray(ExpectedUrlOne, ExpectedUrlTwo),
            },
            new JsonObject
            {
                ["id"] = "q-aggregate",
                ["question"] = AggregateQuestion,
                ["kind"] = "aggregate",
                ["expected_number"] = new JsonObject { ["value"] = 2, ["tolerance"] = 0 },
            },
            new JsonObject
            {
                ["id"] = "q-not-enough-data",
                ["question"] = NotEnoughDataQuestion,
                ["kind"] = "not_enough_data",
            },
        },
    }.ToJsonString();

    /// <summary>The fake's perfect answers: both expected URLs cited, the exact count from SQL, and NotEnoughData.</summary>
    private static MarketAnswer PerfectAnswer(string question) => question switch
    {
        SourcesQuestion => new MarketAnswer(
            MarketAnswerStatus.Answered,
            "Two synthetic offers match the question.",
            [new MarketCitation(ExpectedUrlOne, "Synthetic offer one"), new MarketCitation(ExpectedUrlTwo, "Synthetic offer two")],
            []),
        AggregateQuestion => new MarketAnswer(
            MarketAnswerStatus.Answered,
            "Two synthetic offers mention C#.",
            [],
            [new MarketSqlResult("Synthetic count", ["offer_count"], [["2"]])]),
        _ => new MarketAnswer(MarketAnswerStatus.NotEnoughData, "The synthetic archive holds no Rust offers.", [], []),
    };

    private string NewSet(string json)
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, json);
        return path;
    }

    private string OutFile() => Path.Combine(_root, Guid.NewGuid().ToString("N") + ".json");

    /// <summary>A fake question service that answers from a script and counts every call.</summary>
    private sealed class FakeMarketQuestionService(Func<string, MarketAnswer> respond) : IMarketQuestionService
    {
        public int Calls { get; private set; }

        public Task<MarketAnswer> AskAsync(string question, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(respond(question));
        }
    }
}

/// <summary>The pure scorer's rules (docs/MARKET_EVAL.md): URL matching, tolerance, citation share and null metrics.</summary>
public sealed class MarketEvalScorerTests
{
    private const string UrlOne = "https://offers.example.test/synthetic-offer-1";
    private const string UrlTwo = "https://offers.example.test/synthetic-offer-2";
    private const string UrlThree = "https://offers.example.test/synthetic-offer-3";

    [Fact]
    public void AWrongAndAMissingUrlHalveBothRecallAndPrecision()
    {
        var question = SourcesQuestion("q-1", UrlOne, UrlTwo);
        var answer = AnsweredWithCitations(UrlOne, UrlThree);

        var scores = MarketEvalScorer.ScoreQuestion(question, answer);

        Assert.Equal(0.5d, scores.Recall);
        Assert.Equal(0.5d, scores.Precision);
    }

    [Fact]
    public void RepeatedCitationsOfTheSameOfferCountOnce()
    {
        var question = SourcesQuestion("q-1", UrlOne);
        var answer = AnsweredWithCitations(UrlOne, UrlOne);

        var scores = MarketEvalScorer.ScoreQuestion(question, answer);

        Assert.Equal(1d, scores.Recall);
        Assert.Equal(1d, scores.Precision);
    }

    [Fact]
    public void ATrailingSlashAndSurroundingWhitespaceStillMatchTheExpectedUrl()
    {
        var question = SourcesQuestion("q-1", UrlOne);
        var answer = AnsweredWithCitations("  " + UrlOne + "/  ");

        var scores = MarketEvalScorer.ScoreQuestion(question, answer);

        Assert.Equal(1d, scores.Recall);
        Assert.Equal(1d, scores.Precision);
    }

    [Fact]
    public void ANumberJustInsideTheToleranceMatches()
    {
        var question = AggregateQuestion("q-1", value: 100, tolerance: 0.5);
        var answer = AnsweredWithSqlNumber("100.5");

        var scores = MarketEvalScorer.ScoreQuestion(question, answer);

        Assert.Equal(1d, scores.NumericMatch);
    }

    [Fact]
    public void ANumberJustOutsideTheToleranceDoesNotMatch()
    {
        var question = AggregateQuestion("q-1", value: 100, tolerance: 0.5);
        var answer = AnsweredWithSqlNumber("100.6");

        var scores = MarketEvalScorer.ScoreQuestion(question, answer);

        Assert.Equal(0d, scores.NumericMatch);
    }

    [Fact]
    public void OneUncitedAnswerLowersTheOverallCitationShare()
    {
        var results = new[]
        {
            Result("q-1", SourcesQuestion("q-1", UrlOne), AnsweredWithCitations(UrlOne)),
            Result("q-2", SourcesQuestion("q-2", UrlTwo), AnsweredWithCitations(UrlTwo)),
            Result("q-3", SourcesQuestion("q-3", UrlThree), new MarketAnswer(MarketAnswerStatus.Answered, "An uncited synthetic answer.", [], [])),
        };

        var overall = MarketEvalScorer.Overall(results);

        Assert.Equal(2d / 3d, overall.CitationShare ?? 0d, 6);
    }

    [Fact]
    public void AMetricWithNoApplicableQuestionIsNull()
    {
        var question = new MarketEvalQuestion("q-1", "A synthetic not-enough-data question.", MarketEvalQuestionKind.NotEnoughData, [], null);
        var results = new[] { Result("q-1", question, new MarketAnswer(MarketAnswerStatus.NotEnoughData, "Too little synthetic data.", [], [])) };

        var overall = MarketEvalScorer.Overall(results);

        Assert.Null(overall.Recall);
        Assert.Null(overall.Precision);
        Assert.Null(overall.NumericMatch);
        Assert.Null(overall.CitationShare);
        Assert.Equal(1d, overall.NotEnoughDataAccuracy);
        Assert.True(MarketEvalScorer.Passes(overall, new MarketEvalThresholds()));
    }

    [Fact]
    public void AQuestionWhoseServiceThrewScoresZeroOnItsMetrics()
    {
        var question = SourcesQuestion("q-1", UrlOne, UrlTwo);

        var scores = MarketEvalScorer.ScoreQuestion(question, answer: null);

        Assert.Equal(0d, scores.Recall);
        Assert.Equal(0d, scores.Precision);
        Assert.Null(scores.CitationShare);
    }

    private static MarketEvalQuestion SourcesQuestion(string id, params string[] expectedSources) =>
        new(id, "A synthetic sources question.", MarketEvalQuestionKind.Sources, expectedSources, null);

    private static MarketEvalQuestion AggregateQuestion(string id, double value, double tolerance) =>
        new(id, "A synthetic aggregate question.", MarketEvalQuestionKind.Aggregate, [], new MarketEvalExpectedNumber(value, tolerance));

    private static MarketAnswer AnsweredWithCitations(params string[] urls) =>
        new(MarketAnswerStatus.Answered, "A synthetic cited answer.", urls.Select(url => new MarketCitation(url, "A synthetic offer")).ToList(), []);

    private static MarketAnswer AnsweredWithSqlNumber(string cell) =>
        new(MarketAnswerStatus.Answered, "A synthetic numeric answer.", [], [new MarketSqlResult("A synthetic count", ["n"], [[cell]])]);

    private static MarketEvalQuestionResult Result(string id, MarketEvalQuestion question, MarketAnswer answer) =>
        new(id, question.Kind, MarketEvalScorer.ScoreQuestion(question, answer), null);
}
